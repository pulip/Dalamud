# KR client verification (2026-12-09)

What is confirmed, and how, for the KR client `2026.11.25.0000.0000`.

## 1. Signatures

Eight signature fixes, each verified as a single hit in both the global and the KR executable
and resolving to the documented address. `FFXIVClientStructs.ResolverTester` against the KR
client reports **0 mismatches** (2658/2661 resolved; the three unresolved are Havok entries the
tester skips).

| member | change |
|---|---|
| `ContentsFinderQueueInfo.QueueRoulette` | body -> call-site (KR prologue is 1 byte shorter) |
| `CharaSelectCharacterEntry.IsInDifferentRegion` | call-site -> body |
| `RaptureTextModule.SetGlobalTempEntity1` | immediate masked (`sub esi, 0x15` vs `0x14`) |
| `TofuHelper.HandleTofuConfirmationPacket` | registers masked (`51`/`D2` vs `59`/`DB`) |
| `RaptureShellModule.ExecuteMacro` | register masked (`5C` vs `7C`) |
| `AtkResNode.IsVisible` | call-site -> body |
| `AtkComponentDropDownList.StaticVirtualTable` | direct-LEA + `[22]` (KR LEA at `+1505`) |
| `FashionCheckManager.Instance` | `MemberFunction` -> `StaticAddress [1, 3]` |

## 2. Struct layout (-0x10 contraction)

Measured live from the running client by scanning `RaptureAtkModule` for known vtable pointers:

| field | upstream | KR | delta |
|---|---|---|---|
| `AgentModule` | `+0x12438` | `+0x12428` | -0x10 |
| `RaptureAtkUnitManager` | `+0x13460` | `+0x13450` | -0x10 |
| `RaptureAtkColorDataManager` | `+0x1D190` | `+0x1D180` | -0x10 |

These match the offsets already applied on branch `kr7.58`, so the shift is confirmed rather
than assumed. `RaptureAtkUnitManager.Instance()` additionally validates the candidate by vtable
pointer and retries at `-0x10` before falling back.

## 3. Vtables

`ida/data_kr.yml` carries 3,186 vtables. Verification performed:

- 85 classes matched a live object's vtable exactly (vtable read from the object in the running
  client).
- 21 disagreements were all explained: 18 observed vtables belong to a derived class that is
  already in the yml (`ISoundData` -> `SoundData`, `Task` -> `RootTask`,
  `IMemorySpace` -> `DefaultSpace`, `AtkCollisionNode` -> `AtkResNode`, the two lobby callback
  interfaces -> `AgentLobby`, ...), and 3 are unmapped vtables recorded as leads.
- 5 vtables were added from live objects; 3 more from a global-vs-KR cross-match where the
  global vtable's mapped entries scored 1.000 inside the KR run.

Known gap: 109 vtbls are still unresolved. They are absent, not wrong - the queue is in
`global/manual_vtbl_queue.txt` of the working notes.

## 4. Tooling

`tools/LiveBridge` is a read-only Dalamud dev plugin that answers commands from a JSON file:
`module`, `modules`, `read` (with `rva`), `vat`, `vtbl`, `fields`, `types`, `probe`, `findtype`
(including `harvest: true`), `liveness`, `fieldcheck`, `scanptr`, `findptrarray`, `scanseq`,
`scanseqmulti`, and one opt-in `vcall` (executes a single vtable entry). Every memory access
goes through `SafeMemory`, and data.yml addresses are rebased onto the live module base (ASLR).

### Live agent harvest (2026-12-09)

`AgentModule + 0x20` holds 509 `Pointer<AgentInterface>` entries. The KR client gives each
agent a **shadow vtable** (a heap copy with some entries replaced by thunks); the untouched
entries are still module function pointers. `scanseqmulti` uses those entries as a signature
and finds the original image vtable in one module scan. All 509 agents resolved to exactly one
vtable; 457 were already in the yml, 36 were added, 16 `AgentId.Unk*` entries have no FCS
class and stay unnamed.

The same harvest over the documented instance roots recorded 369 image vtables with their FCS
type. Candidates for classes that had no vtable were scored against the global binary
(`global/2026.11.25.0000.0000/ffxiv_dx11.exe`) using `vt_map_final4.json`; 24 scored > 0 and
were added. One `GameObject` candidate was rejected because it was actually `Character`'s
vtable (duplicate).

Re-running the verification next patch:

1. Build the plugin, point Dalamud's dev-plugin path at `LiveBridge.dll` (the path must be the
   DLL, not a folder; this KR Dalamud uses `DalamudUpdater-KR/.../net48/data` as its data dir).
2. Write `{"ops":[{"op":"probe","data":"vtbl_probe_data.json","expected":"vtbl_expected.json"}]}`
   to `cmd.json` and read `out.json`.
3. Any `MISMATCH` row means the yml vtable is wrong; a `discovered` row is a new vtable.
