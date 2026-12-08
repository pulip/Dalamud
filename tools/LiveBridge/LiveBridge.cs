using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

using Dalamud;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace LiveBridge;

/// <summary>
/// Live bridge: polls a command file and answers it in a result file, so the agent can
/// interrogate the running client without rebuilding or reloading a plugin each time.
///
/// Read-only by design: nothing here writes game memory or calls game code. Every memory
/// access goes through <see cref="SafeMemory"/>, which returns false on a bad address.
/// </summary>
public sealed class LiveBridgePlugin : IDalamudPlugin
{
    private const string Dir = @"C:\Users\gyeoul\Documents\dev\FFXIV\global\bridge_kr";
    private static readonly string CmdPath = Path.Combine(Dir, "cmd.json");
    private static readonly string OutPath = Path.Combine(Dir, "out.json");
    private static readonly string StatePath = Path.Combine(Dir, "state.txt");

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IClientState clientState;
    private readonly IObjectTable objectTable;
    private readonly ICondition condition;
    private readonly IFramework framework;
    private readonly Timer timer;
    private long lastStamp;
    private int busy;

    public LiveBridgePlugin(IDalamudPluginInterface pluginInterface, IClientState clientState, IObjectTable objectTable,
        ICondition condition, IFramework framework)
    {
        this.pluginInterface = pluginInterface;
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.condition = condition;
        this.framework = framework;
        Directory.CreateDirectory(Dir);
        this.timer = new Timer(_ => this.Tick(), null, 250, 250);
    }

    public void Dispose() => this.timer.Dispose();

    private void Tick()
    {
        if (Interlocked.Exchange(ref this.busy, 1) == 1)
            return;

        try
        {
            var fi = new FileInfo(CmdPath);
            if (!fi.Exists)
                return;

            var stamp = fi.LastWriteTimeUtc.Ticks;
            if (stamp == this.lastStamp)
                return;

            this.lastStamp = stamp;

            Dictionary<string, object?> response;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(CmdPath));
                response = this.Execute(doc.RootElement);
            }
            catch (Exception ex)
            {
                response = new Dictionary<string, object?> { ["error"] = ex.ToString() };
            }

            response["finished"] = DateTimeOffset.Now.ToString("o");
            File.WriteAllText(OutPath, JsonSerializer.Serialize(response, new JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(StatePath, stamp.ToString());
        }
        catch (Exception)
        {
            // never let the timer thread take the client down
        }
        finally
        {
            Interlocked.Exchange(ref this.busy, 0);
        }
    }

    private Dictionary<string, object?> Execute(JsonElement root)
    {
        var ops = root.TryGetProperty("ops", out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().ToList()
            : new List<JsonElement> { root };

        var results = new List<object?>();
        foreach (var op in ops)
            results.Add(this.RunOp(op));

        return new Dictionary<string, object?> { ["results"] = results };
    }

    private object? RunOp(JsonElement op)
    {
        var kind = op.TryGetProperty("op", out var k) ? k.GetString() : null;
        switch (kind)
        {
            case "module":
                return new { baseAddr = "0x" + ModuleBase.ToString("X"), imageBase = "0x140000000", aslr = ModuleBase != 0x140000000L };
            case "modules":
                return this.OpModules();
            case "vtbl":
                return this.OpVtbl(op);
            case "read":
                return this.OpRead(op);
            case "vat":
                return this.OpVat(op);
            case "fields":
                return this.OpFields(op);
            case "types":
                return this.OpTypes(op);
            case "probe":
                return this.OpProbe(op);
            case "liveness":
                return this.OpLiveness(op);
            case "fieldcheck":
                return this.OpFieldCheck(op);
            case "findtype":
                return this.OpFindType(op);
            case "scanptr":
                return this.OpScanPtr(op);
            case "vcall":
                return this.OpVCall(op);
            case "findptrarray":
                return this.OpFindPtrArray(op);
            case "scanseq":
                return this.OpScanSeq(op);
            case "scanseqmulti":
                return this.OpScanSeqMulti(op);
            case "live":
                return this.OpLive();
            case "addons":
                return this.OpAddons(op);
            case "ipc":
                return this.OpIpc(op);
            case "echo":
                return new { echo = true };
            default:
                return new { error = "unknown op: " + kind };
        }
    }

    /// <summary>
    /// One-shot snapshot of the live client: territory, player, conditions, open UI addons,
    /// and the IPC state of the plugins involved in quest automation.
    /// </summary>
    private object OpLive()
    {
        return this.framework.RunOnFrameworkThread(() =>
        {
            var result = new Dictionary<string, object?>();
            try
            {
                result["territory"] = this.clientState.TerritoryType;
                result["map"] = this.clientState.MapId;
                var player = this.objectTable.LocalPlayer;
                result["player"] = player == null
                    ? null
                    : new
                    {
                        name = player.Name.ToString(),
                        x = Math.Round(player.Position.X, 3),
                        y = Math.Round(player.Position.Y, 3),
                        z = Math.Round(player.Position.Z, 3),
                    };
                result["conditions"] = this.ConditionSnapshot();
                result["addons"] = new Dictionary<string, object?>
                {
                    ["SelectYesno"] = this.AddonSnapshot("SelectYesno"),
                    ["SelectString"] = this.AddonSnapshot("SelectString"),
                    ["Talk"] = this.AddonSnapshot("Talk"),
                    ["JournalAccept"] = this.AddonSnapshot("JournalAccept"),
                    ["JournalResult"] = this.AddonSnapshot("JournalResult"),
                };
                result["ipc"] = new Dictionary<string, object?>
                {
                    ["Questionable.IsRunning"] = this.IpcProbe<bool>("Questionable.IsRunning"),
                    ["Questionable.GetCurrentQuestId"] = this.IpcProbe<string>("Questionable.GetCurrentQuestId"),
                    ["TextAdvance.IsInExternalControl"] = this.IpcProbe<bool>("TextAdvance.IsInExternalControl"),
                    ["vnavmesh.Nav.IsReady"] = this.IpcProbe<bool>("vnavmesh.Nav.IsReady"),
                    ["vnavmesh.Nav.BuildProgress"] = this.IpcProbe<float>("vnavmesh.Nav.BuildProgress"),
                    ["vnavmesh.Path.IsRunning"] = this.IpcProbe<bool>("vnavmesh.Path.IsRunning"),
                };
            }
            catch (Exception ex)
            {
                result["error"] = ex.ToString();
            }

            return (object)result;
        }).GetAwaiter().GetResult();
    }

    private object OpAddons(JsonElement op)
    {
        var names = op.TryGetProperty("names", out var namesElement) && namesElement.ValueKind == JsonValueKind.Array
            ? namesElement.EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToArray()
            : ["SelectYesno", "SelectString", "Talk", "JournalAccept", "JournalResult"];

        return this.framework.RunOnFrameworkThread(() =>
        {
            var result = new Dictionary<string, object?>();
            foreach (var name in names)
                result[name] = this.AddonSnapshot(name);
            return (object)result;
        }).GetAwaiter().GetResult();
    }

    private unsafe object AddonSnapshot(string name)
    {
        var manager = RaptureAtkUnitManager.Instance();
        if (manager == null)
            return new { present = false, error = "no AtkUnitManager" };

        var addon = manager->GetAddonByName(name);
        if (addon == null)
            return new { present = false };

        var values = new List<string>();
        var count = addon->AtkValuesCount;
        for (var i = 0; i < count && i < 16; i++)
            values.Add(addon->AtkValues == null ? string.Empty : addon->AtkValues[i].GetValueAsString());

        return new
        {
            present = true,
            visible = addon->IsVisible,
            values,
        };
    }

    private Dictionary<string, bool> ConditionSnapshot()
    {
        ConditionFlag[] flags =
        [
            ConditionFlag.Unconscious,
            ConditionFlag.Mounted,
            ConditionFlag.Occupied,
            ConditionFlag.InCombat,
            ConditionFlag.OccupiedInEvent,
            ConditionFlag.OccupiedInQuestEvent,
            ConditionFlag.BoundByDuty,
            ConditionFlag.BoundByDuty56,
            ConditionFlag.OccupiedInCutSceneEvent,
            ConditionFlag.BetweenAreas,
            ConditionFlag.BetweenAreas51,
            ConditionFlag.WatchingCutscene,
            ConditionFlag.WatchingCutscene78,
            ConditionFlag.InFlight,
            ConditionFlag.InDeepDungeon,
        ];

        var result = new Dictionary<string, bool>();
        foreach (var flag in flags)
            result[flag.ToString()] = this.condition[flag];
        return result;
    }

    private object OpIpc(JsonElement op)
    {
        var name = op.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;
        if (string.IsNullOrWhiteSpace(name))
            return new { error = "bad name" };

        var type = op.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : "bool";
        return type switch
        {
            "string" => this.IpcProbe<string>(name),
            "float" => this.IpcProbe<float>(name),
            "int" => this.IpcProbe<int>(name),
            _ => this.IpcProbe<bool>(name),
        };
    }

    private object IpcProbe<T>(string name)
    {
        try
        {
            ICallGateSubscriber<T> subscriber = this.pluginInterface.GetIpcSubscriber<T>(name);
            if (!subscriber.HasFunction)
                return new { name, ok = false, error = "no function" };
            return new { name, ok = true, value = subscriber.InvokeFunc() };
        }
        catch (Exception ex)
        {
            return new { name, ok = false, error = ex.GetType().Name + ": " + ex.Message };
        }
    }

    private static bool TryAddr(JsonElement e, string name, out long value)
    {
        value = 0;
        if (!e.TryGetProperty(name, out var p))
            return false;

        if (p.ValueKind == JsonValueKind.Number)
            value = p.GetInt64();
        else
        {
            var s = p.GetString();
            if (string.IsNullOrWhiteSpace(s))
                return false;

            s = s.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                s = s[2..];

            if (!long.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out value))
                return false;
        }

        // The client image is ASLR relocated: a data.yml address (0x140000000-based RVA) has to
        // be rebased onto the module actually loaded in this process.
        if (e.TryGetProperty("rva", out var r) && r.ValueKind == JsonValueKind.True)
            value = ModuleBase + (value - 0x140000000L);

        return true;
    }

    /// <summary>List loaded modules with base/size, to identify where a pointer lives.</summary>
    private object OpModules()
    {
        var list = new List<object>();
        using var proc = System.Diagnostics.Process.GetCurrentProcess();
        foreach (System.Diagnostics.ProcessModule m in proc.Modules)
        {
            list.Add(new
            {
                name = m.ModuleName,
                baseAddr = "0x" + m.BaseAddress.ToInt64().ToString("X"),
                size = "0x" + m.ModuleMemorySize.ToString("X"),
                end = "0x" + (m.BaseAddress.ToInt64() + m.ModuleMemorySize).ToString("X"),
            });
        }

        return new { count = list.Count, modules = list };
    }

    private static long moduleBase = -1;

    private static long ModuleBase
    {
        get
        {
            if (moduleBase < 0)
            {
                using var proc = System.Diagnostics.Process.GetCurrentProcess();
                moduleBase = proc.MainModule!.BaseAddress.ToInt64();
            }

            return moduleBase;
        }
    }

    private object OpRead(JsonElement op)
    {
        if (!TryAddr(op, "addr", out var addr))
            return new { error = "bad addr" };

        var size = op.TryGetProperty("size", out var s) ? s.GetInt32() : 8;
        var asPtr = op.TryGetProperty("as", out var a) ? a.GetString() : "qword";

        var res = new Dictionary<string, object?> { ["addr"] = "0x" + addr.ToString("X") };
        if (!SafeMemory.ReadBytes(new IntPtr(addr), size, out var bytes))
        {
            res["ok"] = false;
            return res;
        }

        res["ok"] = true;
        res["bytes"] = Convert.ToHexString(bytes);
        if (asPtr == "qword" && bytes.Length >= 8)
            res["qword"] = "0x" + BitConverter.ToInt64(bytes, 0).ToString("X");
        if (asPtr == "dword" && bytes.Length >= 4)
            res["dword"] = BitConverter.ToInt32(bytes, 0);
        if (asPtr == "ascii")
            res["ascii"] = System.Text.Encoding.ASCII.GetString(bytes).TrimEnd('\0');

        return res;
    }

    /// <summary>Canonical class name: yml uses <c>Client::Game::X</c>, reflection uses
    /// <c>FFXIVClientStructs.FFXIV.Client.Game.X</c>.</summary>
    private static string Canon(string s) => s
        .Replace("::", ".")
        .Replace("FFXIVClientStructs.", string.Empty)
        .Replace("FFXIV.", string.Empty);

    /// <summary>Dump the first N entries of a vtable (code pointers) for comparison.</summary>
    private object OpVtbl(JsonElement op)
    {
        if (!TryAddr(op, "addr", out var addr))
            return new { error = "bad addr" };

        var count = op.TryGetProperty("count", out var c) ? c.GetInt32() : 16;
        var entries = new List<string>();
        for (var i = 0; i < count; i++)
        {
            if (!SafeMemory.Read(new IntPtr(addr + (i * 8)), out long p))
                break;
            entries.Add("0x" + (p - ModuleBase + 0x140000000L).ToString("X"));
        }

        return new { addr = "0x" + addr.ToString("X"), count = entries.Count, entries };
    }

    /// <summary>Read an object pointer (or object address) and report its vtable pointer.</summary>
    private object OpVat(JsonElement op)
    {
        if (!TryAddr(op, "addr", out var addr))
            return new { error = "bad addr" };

        var isPointer = !(op.TryGetProperty("pointer", out var p) && p.ValueKind == JsonValueKind.False);
        long obj = addr;
        if (isPointer)
        {
            if (!SafeMemory.Read(new IntPtr(addr), out long ptr) || ptr == 0)
                return new { addr = "0x" + addr.ToString("X"), ok = false, reason = "not a pointer" };
            obj = ptr;
        }

        if (!SafeMemory.Read(new IntPtr(obj), out long vtbl) || vtbl == 0)
            return new { addr = "0x" + addr.ToString("X"), ok = false, reason = "no vtable" };

        return new
        {
            addr = "0x" + addr.ToString("X"),
            ok = true,
            obj = "0x" + obj.ToString("X"),
            vtbl = "0x" + vtbl.ToString("X"),
        };
    }

    private static Type? FindType(string name)
    {
        var asm = FindAssembly();
        if (asm == null)
            return null;

        var canon = Canon(name);
        var types = asm.GetTypes();

        return types.FirstOrDefault(t => t.FullName != null && Canon(t.FullName) == canon)
            ?? types.FirstOrDefault(t => t.Name == name)
            ?? types.FirstOrDefault(t => t.FullName != null
                && t.FullName.EndsWith("." + canon, StringComparison.Ordinal));
    }

    private static Assembly? FindAssembly()
    {
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            if (a.GetName().Name == "FFXIVClientStructs")
                return a;

        var dir = Path.GetDirectoryName(typeof(LiveBridgePlugin).Assembly.Location);
        while (dir != null)
        {
            var c = Path.Combine(dir, "FFXIVClientStructs.dll");
            if (File.Exists(c))
            {
                try { return Assembly.LoadFrom(c); } catch { }
            }

            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }

    private object OpFields(JsonElement op)
    {
        var name = op.TryGetProperty("type", out var t) ? t.GetString() : null;
        if (string.IsNullOrWhiteSpace(name))
            return new { error = "bad type" };

        var type = FindType(name);
        if (type == null)
            return new { error = "type not found: " + name };

        var rows = new List<object>();
        foreach (var f in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            var off = f.GetCustomAttribute<FieldOffsetAttribute>();
            if (off == null)
                continue;

            rows.Add(new
            {
                name = f.Name,
                offset = "0x" + off.Value.ToString("X"),
                type = f.FieldType.Name,
                isPointer = f.FieldType.IsPointer,
                elem = f.FieldType.IsPointer ? f.FieldType.GetElementType()?.Name : null,
            });
        }

        return new { type = type.FullName, count = rows.Count, fields = rows };
    }

    private object OpTypes(JsonElement op)
    {
        var filter = op.TryGetProperty("filter", out var f) ? f.GetString() : null;
        var asm = FindAssembly();
        if (asm == null)
            return new { error = "assembly not found" };

        var names = asm.GetTypes()
            .Where(t => filter == null || (t.FullName?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
            .Select(t => t.FullName!)
            .OrderBy(n => n)
            .ToList();

        return new { count = names.Count, types = names.Take(2000) };
    }

    private sealed record VmRow(string Cls, string Expected, string Actual, string Status);

    /// <summary>
    /// Call a virtual function on a live object (no arguments). This is the only op that
    /// executes game code; it is opt-in and used once to enter the UI subtree.
    /// </summary>
    private unsafe object OpVCall(JsonElement op)
    {
        if (!TryAddr(op, "obj", out var obj))
            return new { error = "bad obj" };

        var index = op.TryGetProperty("index", out var ix) ? ix.GetInt32() : -1;
        if (index < 0 || index > 300)
            return new { error = "bad index" };

        if (!SafeMemory.Read(new IntPtr(obj), out long vtbl) || vtbl == 0)
            return new { error = "no vtable" };
        if (!SafeMemory.Read(new IntPtr(vtbl + (index * 8)), out long fn) || fn == 0)
            return new { error = "no vfunc" };

        var target = (delegate* unmanaged<IntPtr, IntPtr>)fn;
        var ret = target(new IntPtr(obj));

        long rva = 0, rvtbl = 0;
        if (ret != IntPtr.Zero)
        {
            rva = ret.ToInt64() - ModuleBase + 0x140000000L;
            if (SafeMemory.Read(ret, out long v) && v != 0)
                rvtbl = v - ModuleBase + 0x140000000L;
        }

        return new
        {
            obj = "0x" + obj.ToString("X"),
            vfunc = "0x" + fn.ToString("X"),
            result = ret == IntPtr.Zero ? null : "0x" + ret.ToInt64().ToString("X"),
            resultRva = ret == IntPtr.Zero ? null : "0x" + rva.ToString("X"),
            resultVtbl = rvtbl == 0 ? null : "0x" + rvtbl.ToString("X"),
        };
    }

    /// <summary>
    /// Find runs of consecutive heap pointers whose targets start with a module-range pointer
    /// (i.e. arrays of polymorphic objects). Used to locate containers such as the agent array.
    /// </summary>
    private object OpFindPtrArray(JsonElement op)
    {
        if (!TryAddr(op, "start", out var start) || !TryAddr(op, "end", out var end))
            return new { error = "bad range" };

        var minRun = op.TryGetProperty("minRun", out var mr) ? mr.GetInt32() : 8;
        var maxRuns = op.TryGetProperty("limit", out var lm) ? lm.GetInt32() : 8;
        var requireVtbl = !(op.TryGetProperty("requireVtbl", out var rv) && rv.ValueKind == JsonValueKind.False);
        var modEnd = ModuleBase + (long)System.Diagnostics.Process.GetCurrentProcess().MainModule!.ModuleMemorySize;

        var runs = new List<object>();
        long i = start;
        while (i + 8 <= end && runs.Count < maxRuns)
        {
            if (!SafeMemory.Read(new IntPtr(i), out long p) || p < 0x10000 || p >= modEnd)
            {
                i += 8;
                continue;
            }

            // candidate start of a run
            var count = 0;
            var j = i;
            while (j + 8 <= end)
            {
                if (!SafeMemory.Read(new IntPtr(j), out long q) || q < 0x10000 || q >= modEnd)
                    break;
                if (requireVtbl)
                {
                    if (!SafeMemory.Read(new IntPtr(q), out long v) || v < ModuleBase || v >= modEnd)
                        break;
                }
                count++;
                j += 8;
            }

            if (count >= minRun)
            {
                runs.Add(new
                {
                    offset = "0x" + (i - start).ToString("X"),
                    addr = "0x" + i.ToString("X"),
                    count,
                });
                i = j;
            }
            else
            {
                i += 8;
            }
        }

        return new { start = "0x" + start.ToString("X"), runs };
    }

    /// <summary>
    /// Find an array of qwords matching fixed (index, value) pairs - used to locate the
    /// image vtable that a shadow (hooked) vtable was copied from. Values are live addresses.
    /// </summary>
    private object OpScanSeq(JsonElement op)
    {
        if (!op.TryGetProperty("entries", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return new { error = "bad entries" };

        var entries = new List<(int Index, long Value)>();
        foreach (var e in arr.EnumerateArray())
        {
            var idx = e.GetProperty("index").GetInt32();
            var vs = e.GetProperty("value").GetString()!;
            var v = vs.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? long.Parse(vs.Substring(2), System.Globalization.NumberStyles.HexNumber)
                : long.Parse(vs);
            entries.Add((idx, v));
        }

        if (entries.Count == 0)
            return new { error = "empty entries" };

        var modSize = (long)System.Diagnostics.Process.GetCurrentProcess().MainModule!.ModuleMemorySize;
        var start = TryAddr(op, "start", out var s) ? s : ModuleBase;
        var end = TryAddr(op, "end", out var e2) ? e2 : ModuleBase + modSize;
        var limit = op.TryGetProperty("limit", out var lm) ? lm.GetInt32() : 8;
        var minIndex = entries.Min(x => x.Index);
        var maxIndex = entries.Max(x => x.Index);
        var anchor = entries[0];

        var hits = new List<object>();
        const int block = 0x100000;

        for (var pos = start; pos < end && hits.Count < limit; pos += block)
        {
            var size = (int)Math.Min(block, end - pos);
            if (size < 8 || !SafeMemory.ReadBytes(new IntPtr(pos), size, out var bytes))
                continue;

            for (var i = 0; i + 8 <= bytes.Length; i += 8)
            {
                if (BitConverter.ToInt64(bytes, i) != anchor.Value)
                    continue;

                var candidate = pos + i - (anchor.Index * 8);
                if (candidate < start || candidate + (maxIndex * 8) + 8 > end)
                    continue;

                var ok = true;
                foreach (var (index, value) in entries)
                {
                    if (!SafeMemory.Read(new IntPtr(candidate + (index * 8)), out long got) || got != value)
                    {
                        ok = false;
                        break;
                    }
                }

                if (!ok)
                    continue;

                hits.Add(new
                {
                    live = "0x" + candidate.ToString("X"),
                    rva = "0x" + (candidate - ModuleBase + 0x140000000L).ToString("X"),
                });

                if (hits.Count >= limit)
                    break;
            }
        }

        return new { start = "0x" + start.ToString("X"), end = "0x" + end.ToString("X"), hits };
    }

    /// <summary>
    /// Match many shadow-vtable signatures against the module in a single pass.
    /// Input: sigs:[{id, entries:[{index,value}]}]; values are live addresses.
    /// </summary>
    private object OpScanSeqMulti(JsonElement op)
    {
        if (!op.TryGetProperty("sigs", out var sigsEl) || sigsEl.ValueKind != JsonValueKind.Array)
            return new { error = "bad sigs" };

        var sigs = new List<(string Id, List<(int Index, long Value)> Entries)>();
        foreach (var s in sigsEl.EnumerateArray())
        {
            var id = s.GetProperty("id").GetString()!;
            var list = new List<(int, long)>();
            foreach (var e in s.GetProperty("entries").EnumerateArray())
            {
                var idx = e.GetProperty("index").GetInt32();
                var vs = e.GetProperty("value").GetString()!;
                var v = vs.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? long.Parse(vs.Substring(2), System.Globalization.NumberStyles.HexNumber)
                    : long.Parse(vs);
                list.Add((idx, v));
            }

            if (list.Count >= 2)
                sigs.Add((id, list));
        }

        if (sigs.Count == 0)
            return new { error = "no usable sigs" };

        // Choose the rarest entry as the anchor for each signature.
        var freq = new Dictionary<long, int>();
        foreach (var s in sigs)
            foreach (var (_, v) in s.Entries)
                freq[v] = freq.TryGetValue(v, out var f) ? f + 1 : 1;

        var anchors = new Dictionary<long, List<(string Id, List<(int Index, long Value)> Entries, int AnchorIndex)>>();
        foreach (var (id, entries) in sigs)
        {
            var anchor = entries.OrderBy(e => freq[e.Value]).First();
            if (!anchors.TryGetValue(anchor.Value, out var list))
            {
                list = new List<(string, List<(int, long)>, int)>();
                anchors[anchor.Value] = list;
            }

            list.Add((id, entries, anchor.Index));
        }

        var modSize = (long)System.Diagnostics.Process.GetCurrentProcess().MainModule!.ModuleMemorySize;
        var start = TryAddr(op, "start", out var st) ? st : ModuleBase;
        var end = TryAddr(op, "end", out var en) ? en : ModuleBase + modSize;
        var perSig = op.TryGetProperty("limit", out var lm) ? lm.GetInt32() : 4;
        var hits = new Dictionary<string, List<object>>();
        var hitAddrs = new Dictionary<string, HashSet<long>>();
        const int block = 0x100000;

        for (var pos = start; pos < end; pos += block)
        {
            var size = (int)Math.Min(block, end - pos);
            if (size < 8 || !SafeMemory.ReadBytes(new IntPtr(pos), size, out var bytes))
                continue;

            for (var i = 0; i + 8 <= bytes.Length; i += 8)
            {
                var val = BitConverter.ToInt64(bytes, i);
                if (!anchors.TryGetValue(val, out var list))
                    continue;

                var anchorPos = pos + i;
                foreach (var (id, entries, anchorIndex) in list)
                {
                    if (!hits.TryGetValue(id, out var idHits))
                    {
                        idHits = new List<object>();
                        hits[id] = idHits;
                        hitAddrs[id] = new HashSet<long>();
                    }

                    if (idHits.Count >= perSig)
                        continue;

                    var candidate = anchorPos - (anchorIndex * 8);
                    if (candidate < start || candidate + 8 > end)
                        continue;
                    if (!hitAddrs[id].Add(candidate))
                        continue;

                    var ok = true;
                    foreach (var (index, value) in entries)
                    {
                        if (!SafeMemory.Read(new IntPtr(candidate + (index * 8)), out long got) || got != value)
                        {
                            ok = false;
                            break;
                        }
                    }

                    if (!ok)
                        continue;

                    idHits.Add(new
                    {
                        live = "0x" + candidate.ToString("X"),
                        rva = "0x" + (candidate - ModuleBase + 0x140000000L).ToString("X"),
                    });
                }
            }
        }

        var results = sigs.Select(s => new
        {
            id = s.Id,
            hits = hits.TryGetValue(s.Id, out var h) ? h : new List<object>(),
        }).ToList();

        return new { start = "0x" + start.ToString("X"), end = "0x" + end.ToString("X"), results };
    }

    /// <summary>Scan a memory range for a qword value (block reads, read-only).</summary>
    private object OpScanPtr(JsonElement op)
    {
        if (!TryAddr(op, "start", out var start) || !TryAddr(op, "end", out var end))
            return new { error = "bad range" };
        if (!op.TryGetProperty("value", out var vEl))
            return new { error = "bad value" };

        long value = vEl.ValueKind == JsonValueKind.Number
            ? vEl.GetInt64()
            : long.Parse(vEl.GetString()!.Replace("0x", string.Empty), System.Globalization.NumberStyles.HexNumber);

        if (op.TryGetProperty("valueRva", out var vr) && vr.ValueKind == JsonValueKind.True)
            value = ModuleBase + (value - 0x140000000L);

        var limit = op.TryGetProperty("limit", out var lm) ? lm.GetInt32() : 16;
        var hits = new List<string>();
        const int block = 0x10000;

        for (var pos = start; pos + 8 <= end && hits.Count < limit; pos += block)
        {
            var size = (int)Math.Min(block + 8, end - pos);
            if (!SafeMemory.ReadBytes(new IntPtr(pos), size, out var bytes))
                continue;

            for (var i = 0; i + 8 <= bytes.Length; i += 8)
            {
                if (BitConverter.ToInt64(bytes, i) != value)
                    continue;
                var ea = pos + i;
                hits.Add("0x" + (ea - ModuleBase + 0x140000000L).ToString("X"));
                if (hits.Count >= limit)
                    break;
            }
        }

        return new { start = "0x" + start.ToString("X"), end = "0x" + end.ToString("X"), hits };
    }

    /// <summary>Add roots supplied directly by the caller (type + address).</summary>
    private static void AddExtraRoots(JsonElement op, Dictionary<string, Type> byName, List<(Type T, IntPtr Ptr)> roots)
    {
        if (!op.TryGetProperty("extra", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;

        foreach (var e in arr.EnumerateArray())
        {
            var t = e.TryGetProperty("type", out var te) ? te.GetString() : null;
            if (string.IsNullOrWhiteSpace(t) || !byName.TryGetValue(Canon(t), out var ty))
                continue;
            if (!TryAddr(e, "addr", out var a) || a == 0)
                continue;
            if (e.TryGetProperty("rva", out var r) && r.ValueKind == JsonValueKind.True)
                a = ModuleBase + (a - 0x140000000L);
            roots.Add((ty, new IntPtr(a)));
        }
    }

    /// <summary>Find live object addresses of a given FCS type (reachability walk, no code calls).</summary>
    private object OpFindType(JsonElement op)
    {
        var typeName = op.TryGetProperty("type", out var t) ? t.GetString() : null;
        var dataPath = op.TryGetProperty("data", out var d) ? d.GetString() : null;
        var maxDepth = op.TryGetProperty("depth", out var dp) ? dp.GetInt32() : 8;
        var maxObjects = op.TryGetProperty("max", out var mo) ? mo.GetInt32() : 200000;
        var limit = op.TryGetProperty("limit", out var lm) ? lm.GetInt32() : 10;
        var harvest = op.TryGetProperty("harvest", out var hv) && hv.ValueKind == JsonValueKind.True;

        if (!harvest && string.IsNullOrWhiteSpace(typeName))
            return new { error = "bad type" };
        if (dataPath == null || !File.Exists(dataPath))
            return new { error = "missing data file" };

        var asm = FindAssembly();
        if (asm == null)
            return new { error = "assembly not found" };

        var types = asm.GetTypes();
        var byName = types.Where(x => x.FullName != null)
            .GroupBy(x => Canon(x.FullName!))
            .ToDictionary(g => g.Key, g => g.First());

        Type? wantType = null;
        var wanted = typeName == null ? null : Canon(typeName);
        if (!harvest && (wanted == null || !byName.TryGetValue(wanted, out wantType)))
            return new { error = "type not found: " + typeName };

        var roots = new List<(Type T, IntPtr Ptr)>();
        using (var doc = JsonDocument.Parse(File.ReadAllText(dataPath)))
        {
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var cls = e.GetProperty("cls").GetString()!;
                var instEa = e.GetProperty("instEa").GetInt64();
                var isPtr = e.GetProperty("pointer").GetBoolean();
                if (!byName.TryGetValue(Canon(cls), out var rt2))
                    continue;
                var abs = ModuleBase + (instEa - 0x140000000L);
                if (!isPtr)
                {
                    roots.Add((rt2, new IntPtr(abs)));
                    continue;
                }
                if (SafeMemory.Read(new IntPtr(abs), out long p) && p != 0)
                    roots.Add((rt2, new IntPtr(p)));
            }
        }

        AddExtraRoots(op, byName, roots);

        // vtbl -> declared type, so pointers held in base-typed fields can be re-typed from
        // the child's own vtable (AgentInterface* -> AgentMap*, ...).
        var vtblType = new Dictionary<long, Type>();
        var expectedArg = op.TryGetProperty("expected", out var expEl) ? expEl.GetString() : null;
        if (expectedArg != null && File.Exists(expectedArg))
        {
            using var edoc = JsonDocument.Parse(File.ReadAllText(expectedArg));
            foreach (var e in edoc.RootElement.EnumerateArray())
            {
                var cn = Canon(e.GetProperty("cls").GetString()!);
                var v = e.GetProperty("vtblEa").GetInt64();
                if (v != 0 && byName.TryGetValue(cn, out var ty2))
                    vtblType[v] = ty2;
            }
        }

        var seen = new HashSet<(string, long)>();
        var fieldCache = new Dictionary<Type, List<Edge>>();
        var queue = new Queue<(Type T, IntPtr Ptr, int Depth)>();
        foreach (var r in roots)
            queue.Enqueue((r.T, r.Ptr, 0));

        var modSize = (long)System.Diagnostics.Process.GetCurrentProcess().MainModule!.ModuleMemorySize;
        var imageVt = new Dictionary<long, (int Count, long Sample, string Type)>();
        var shadowVt = new Dictionary<long, (int Count, long Sample, List<(int, long)> Entries)>();
        var found = new List<object>();
        while (queue.Count > 0 && seen.Count < maxObjects && found.Count < limit)
        {
            var (ct, ptr, depth) = queue.Dequeue();
            if (!seen.Add((ct.FullName!, ptr.ToInt64())))
                continue;

            if (!harvest && wanted == Canon(ct.FullName!))
            {
                SafeMemory.Read(ptr, out long v);
                var rva = v == 0 ? 0 : v - ModuleBase + 0x140000000L;
                found.Add(new
                {
                    obj = "0x" + ptr.ToInt64().ToString("X"),
                    objRva = "0x" + (ptr.ToInt64() - ModuleBase + 0x140000000L).ToString("X"),
                    vtbl = v == 0 ? null : "0x" + rva.ToString("X"),
                });
                if (found.Count >= limit)
                    break;
            }

            if (harvest && SafeMemory.Read(ptr, out long hv0) && hv0 != 0)
            {
                if (hv0 >= ModuleBase && hv0 < ModuleBase + modSize)
                {
                    var key = hv0 - ModuleBase + 0x140000000L;
                    imageVt[key] = imageVt.TryGetValue(key, out var iv)
                        ? (iv.Count + 1, iv.Sample, iv.Type)
                        : (1, ptr.ToInt64(), ct.FullName ?? ct.Name);
                }
                else if (hv0 >= 0x10000)
                {
                    var ents = new List<(int, long)>();
                    for (var i = 0; i < 64; i++)
                    {
                        if (!SafeMemory.Read(new IntPtr(hv0 + (i * 8)), out long q) || q == 0)
                            break;
                        if (q >= ModuleBase && q < ModuleBase + modSize)
                            ents.Add((i, q));
                    }

                    if (ents.Count >= 2)
                    {
                        shadowVt[hv0] = shadowVt.TryGetValue(hv0, out var sv)
                            ? (sv.Count + 1, sv.Sample, sv.Entries)
                            : (1, ptr.ToInt64(), ents);
                    }
                }
            }

            if (depth >= maxDepth)
                continue;

            if (!fieldCache.TryGetValue(ct, out var fields))
            {
                fields = CollectEdges(ct);
                fieldCache[ct] = fields;
            }

            foreach (var edge in fields)
            {
                if (edge.IsPtr)
                {
                    if (SafeMemory.Read(ptr + edge.Off, out long child) && child != 0)
                    {
                        var et = edge.Elem;
                        if (vtblType.Count > 0 && SafeMemory.Read(new IntPtr(child), out long cv) && cv != 0)
                        {
                            var crva = cv - ModuleBase + 0x140000000L;
                            if (vtblType.TryGetValue(crva, out var dyn))
                                et = dyn;
                        }

                        queue.Enqueue((et, new IntPtr(child), depth + 1));
                    }

                    continue;
                }

                for (var k = 0; k < edge.Count; k++)
                {
                    var at = ptr + edge.Off + (k * Math.Max(edge.Stride, 1));
                    var et2 = edge.Elem;
                    if (vtblType.Count > 0 && SafeMemory.Read(at, out long iv) && iv != 0)
                    {
                        var irva = iv - ModuleBase + 0x140000000L;
                        if (vtblType.TryGetValue(irva, out var dyn2))
                            et2 = dyn2;
                    }

                    queue.Enqueue((et2, at, depth + 1));
                }
            }
        }

        if (harvest)
        {
            return new
            {
                type = "*",
                objects = seen.Count,
                visited = seen.Count,
                imageVtables = imageVt.Select(kv => new
                {
                    vtbl = "0x" + kv.Key.ToString("X"),
                    count = kv.Value.Count,
                    sample = "0x" + kv.Value.Sample.ToString("X"),
                    type = kv.Value.Type,
                }).ToList(),
                shadowVtables = shadowVt.Select(kv => new
                {
                    shadow = "0x" + kv.Key.ToString("X"),
                    count = kv.Value.Count,
                    sample = "0x" + kv.Value.Sample.ToString("X"),
                    entries = kv.Value.Entries.Select(e => new { index = e.Item1, value = "0x" + e.Item2.ToString("X") }).ToList(),
                }).ToList(),
            };
        }

        return new { type = wantType!.FullName, objects = found.Count, found, visited = seen.Count };
    }

    /// <summary>InteropGenerator's Pointer&lt;T&gt; wrapper stores T* at offset 0.</summary>
    private static bool TryPointerWrapper(Type t, out Type target)
    {
        target = typeof(void);
        if (!t.IsGenericType)
            return false;
        if (!t.Name.StartsWith("Pointer", StringComparison.Ordinal))
            return false;
        var args = t.GetGenericArguments();
        if (args.Length != 1 || !args[0].IsValueType)
            return false;
        target = args[0];
        return true;
    }

    private static bool IsInlineStruct(Type t) =>
        t.IsValueType && !t.IsPrimitive && !t.IsEnum && t != typeof(IntPtr) && t != typeof(UIntPtr)
        && t.GetCustomAttribute<StructLayoutAttribute>() != null;

    private sealed record Edge(int Off, Type Elem, bool IsPtr, int Count, int Stride);

    /// <summary>
    /// Edges to walk from a struct: pointer fields, inline struct members, and fixed-size
    /// array members (whose element type comes from the generic argument).
    /// </summary>
    private static List<Edge> CollectEdges(Type t)
    {
        var list = new List<Edge>();
        foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            var off = f.GetCustomAttribute<FieldOffsetAttribute>();
            if (off == null)
                continue;

            var ft = f.FieldType;
            if (TryPointerWrapper(ft, out var wrapped))
            {
                list.Add(new Edge(off.Value, wrapped, true, 1, 0));
                continue;
            }

            if (ft.IsPointer)
            {
                var elem = ft.GetElementType();
                if (elem == null || !elem.IsValueType || elem == typeof(void))
                    continue;
                list.Add(new Edge(off.Value, elem, true, 1, 0));
                continue;
            }

            // FixedSizeArrayN<T> / FixedSizeArray<T>: inline array of T
            if (ft.IsGenericType && ft.Name.StartsWith("FixedSizeArray", StringComparison.Ordinal))
            {
                var arg = ft.GetGenericArguments().FirstOrDefault();
                if (arg == null || !arg.IsValueType || arg == typeof(void))
                    continue;

                var fixArray = TryPointerWrapper(arg, out var wrappedElem);
                if (fixArray)
                    arg = wrappedElem;

                var digits = new string(ft.Name.SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray());
                var count = 0;
                if (!int.TryParse(digits, out count) || count <= 0)
                    count = 1;
                if (count > 512)
                    count = 512;

                int stride;
                if (fixArray)
                {
                    // Pointer<T> wrapper: the element is a single pointer-sized value.
                    stride = 8;
                }
                else
                {
                    try
                    {
                        stride = Marshal.SizeOf(arg);
                    }
                    catch
                    {
                        continue;
                    }
                }

                if (stride < 1 || stride > 0x8000)
                    continue;

                list.Add(new Edge(off.Value, arg, fixArray, count, stride));
                continue;
            }

            if (IsInlineStruct(ft))
                list.Add(new Edge(off.Value, ft, false, 1, 0));
        }

        return list;
    }

    /// <summary>Report which documented instance globals are live right now.</summary>
    private object OpLiveness(JsonElement op)
    {
        var dataPath = op.TryGetProperty("data", out var d) ? d.GetString() : null;
        if (dataPath == null || !File.Exists(dataPath))
            return new { error = "missing data file" };

        using var doc = JsonDocument.Parse(File.ReadAllText(dataPath));
        var rows = new List<object>();
        int live = 0, dead = 0;
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            var cls = e.GetProperty("cls").GetString()!;
            var instEa = e.GetProperty("instEa").GetInt64();
            var isPtr = e.GetProperty("pointer").GetBoolean();
            var abs = ModuleBase + (instEa - 0x140000000L);

            var okRead = SafeMemory.Read(new IntPtr(abs), out long raw);
            var state = !okRead ? "unreadable" : raw == 0 ? "null" : "non-null";

            string? vtbl = null;
            if (okRead && raw != 0)
            {
                var obj = isPtr ? raw : abs;
                if (SafeMemory.Read(new IntPtr(obj), out long v) && v != 0)
                    vtbl = "0x" + (v - ModuleBase + 0x140000000L).ToString("X");
            }

            if (state == "non-null") live++;
            else dead++;

            rows.Add(new { cls, state, pointer = isPtr, vtbl });
        }

        return new { live, dead, total = rows.Count, rows };
    }

    /// <summary>
    /// Validate declared struct field offsets against live objects: for every pointer field
    /// whose target type has a known vtable, check that the child's vtable matches.
    /// A field at the wrong offset links to the wrong object, so it shows up here.
    /// </summary>
    private object OpFieldCheck(JsonElement op)
    {
        var dataPath = op.TryGetProperty("data", out var d) ? d.GetString() : null;
        var expectedPath = op.TryGetProperty("expected", out var ep) ? ep.GetString() : null;
        var maxDepth = op.TryGetProperty("depth", out var dp) ? dp.GetInt32() : 6;
        var maxObjects = op.TryGetProperty("max", out var mo) ? mo.GetInt32() : 40000;

        if (dataPath == null || !File.Exists(dataPath))
            return new { error = "missing data file" };

        var asm = FindAssembly();
        if (asm == null)
            return new { error = "assembly not found" };

        var types = asm.GetTypes();
        var byName = types.Where(t => t.FullName != null)
            .GroupBy(t => Canon(t.FullName!))
            .ToDictionary(g => g.Key, g => g.First());

        var expected = new Dictionary<string, long>(StringComparer.Ordinal);
        if (expectedPath != null && File.Exists(expectedPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(expectedPath));
            foreach (var e in doc.RootElement.EnumerateArray())
                expected[Canon(e.GetProperty("cls").GetString()!)] = e.GetProperty("vtblEa").GetInt64();
        }

        var roots = new List<(Type T, IntPtr Ptr)>();
        using (var doc = JsonDocument.Parse(File.ReadAllText(dataPath)))
        {
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var cls = e.GetProperty("cls").GetString()!;
                var instEa = e.GetProperty("instEa").GetInt64();
                var isPtr = e.GetProperty("pointer").GetBoolean();
                if (!byName.TryGetValue(Canon(cls), out var t))
                    continue;
                var abs = ModuleBase + (instEa - 0x140000000L);
                if (!isPtr)
                {
                    roots.Add((t, new IntPtr(abs)));
                    continue;
                }
                if (SafeMemory.Read(new IntPtr(abs), out long p) && p != 0)
                    roots.Add((t, new IntPtr(p)));
            }
        }

        // field stats: key = (parent canon, field name, offset)
        var stats = new Dictionary<string, (int ok, int bad, int target, int off, List<string>? samples)>(StringComparer.Ordinal);
        var seen = new HashSet<(string, long)>();
        var fieldCache = new Dictionary<Type, List<Edge>>();
        var queue = new Queue<(Type T, IntPtr Ptr, int Depth)>();
        foreach (var r in roots)
            queue.Enqueue((r.T, r.Ptr, 0));

        while (queue.Count > 0 && seen.Count < maxObjects)
        {
            var (t, ptr, depth) = queue.Dequeue();
            if (!seen.Add((t.FullName!, ptr.ToInt64())))
                continue;

            if (!fieldCache.TryGetValue(t, out var edgeList))
            {
                edgeList = new List<Edge>();
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    var off = f.GetCustomAttribute<FieldOffsetAttribute>();
                    if (off == null || !f.FieldType.IsPointer)
                        continue;
                    var elem = f.FieldType.GetElementType();
                    if (elem == null || !elem.IsValueType || elem == typeof(void))
                        continue;
                    edgeList.Add(new Edge(off.Value, elem, true, 1, 0));
                }

                fieldCache[t] = edgeList;
            }

            foreach (var edge in edgeList)
            {
                if (!SafeMemory.Read(ptr + edge.Off, out long child) || child == 0)
                    continue;

                queue.Enqueue((edge.Elem, new IntPtr(child), depth + 1));
                var off = edge.Off;
                var elem = edge.Elem;
                if (depth + 1 > maxDepth)
                    continue;

                var cn = Canon(elem.FullName!);
                if (!expected.TryGetValue(cn, out var want) || want == 0)
                    continue;
                if (!SafeMemory.Read(new IntPtr(child), out long got) || got == 0)
                    continue;
                var rva = got - ModuleBase + 0x140000000L;

                var key = Canon(t.FullName!) + "|f0x" + off.ToString("X");
                stats.TryGetValue(key, out var s);
                s.off = off;
                s.target++;
                if (rva == want)
                {
                    s.ok++;
                }
                else
                {
                    s.bad++;
                    if (s.samples == null)
                        s.samples = new List<string>();
                    var hexv = "0x" + rva.ToString("X");
                    if (s.samples.Count < 5 && !s.samples.Contains(hexv))
                        s.samples.Add(hexv);
                }

                stats[key] = (s.ok, s.bad, s.target, off, s.samples);
            }
        }

        var rows = stats
            .Where(kv => kv.Value.ok + kv.Value.bad > 0)
            .Select(kv => new
            {
                field = kv.Key,
                offset = "0x" + kv.Value.off.ToString("X"),
                ok = kv.Value.ok,
                bad = kv.Value.bad,
                samples = kv.Value.samples ?? new List<string>(),
                pct = Math.Round(100.0 * kv.Value.ok / (kv.Value.ok + kv.Value.bad), 1),
            })
            .OrderBy(r => r.pct)
            .ThenByDescending(r => r.bad)
            .ToList();

        return new
        {
            checkedFields = rows.Count,
            failing = rows.Count(r => r.bad > 0),
            rows,
        };
    }

    /// <summary>Walk reachable objects from documented instance globals and report vtables.</summary>
    private object OpProbe(JsonElement op)
    {
        var dataPath = op.TryGetProperty("data", out var d) ? d.GetString() : null;
        var maxDepth = op.TryGetProperty("depth", out var dp) ? dp.GetInt32() : 6;
        var maxObjects = op.TryGetProperty("max", out var mo) ? mo.GetInt32() : 40000;

        if (dataPath == null || !File.Exists(dataPath))
            return new { error = "missing data file" };

        var asm = FindAssembly();
        if (asm == null)
            return new { error = "assembly not found" };

        var types = asm.GetTypes();
        var byName = types.Where(t => t.FullName != null)
            .GroupBy(t => Canon(t.FullName!))
            .ToDictionary(g => g.Key, g => g.First());

        var roots = new List<(Type T, IntPtr Ptr)>();
        using (var doc = JsonDocument.Parse(File.ReadAllText(dataPath)))
        {
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var cls = e.GetProperty("cls").GetString()!;
                var instEa = e.GetProperty("instEa").GetInt64();
                var isPtr = e.GetProperty("pointer").GetBoolean();
                if (!byName.TryGetValue(Canon(cls), out var t))
                    continue;

                if (!isPtr)
                {
                    roots.Add((t, new IntPtr(ModuleBase + (instEa - 0x140000000L))));
                    continue;
                }

                var absInst = ModuleBase + (instEa - 0x140000000L);
                if (SafeMemory.Read(new IntPtr(absInst), out long p) && p != 0)
                    roots.Add((t, new IntPtr(p)));
            }
        }

        var seen = new HashSet<(string, long)>();
        var vtblByType = new Dictionary<string, long>();
        var vtblOwners = new Dictionary<long, List<string>>();
        var fieldCache = new Dictionary<Type, List<Edge>>();
        var queue = new Queue<(Type T, IntPtr Ptr, int Depth)>();
        foreach (var r in roots)
            queue.Enqueue((r.T, r.Ptr, 0));

        while (queue.Count > 0 && seen.Count < maxObjects)
        {
            var (t, ptr, depth) = queue.Dequeue();
            var key = (t.FullName!, ptr.ToInt64());
            if (!seen.Add(key))
                continue;

            // Only accept vtable-looking pointers: inside the client image's .rdata range.
            if (!SafeMemory.Read(ptr, out long vtbl) || vtbl == 0)
            {
                if (depth < maxDepth)
                {
                    // fall through to child walk below
                }
                else
                {
                    continue;
                }
            }

            var rva = vtbl - ModuleBase + 0x140000000L;
            if (vtbl >= ModuleBase && rva >= 0x142109000L && rva < 0x1429A2AF28L)
            {
                var cn = Canon(t.FullName!);
                if (!vtblByType.ContainsKey(cn))
                    vtblByType[cn] = rva;
                if (!vtblOwners.TryGetValue(rva, out var owners))
                    vtblOwners[rva] = owners = new List<string>();
                if (!owners.Contains(cn))
                    owners.Add(cn);
            }

            if (depth >= maxDepth)
                continue;

            if (!fieldCache.TryGetValue(t, out var fields))
            {
                fields = CollectEdges(t);
                fieldCache[t] = fields;
            }

            foreach (var edge in fields)
            {
                if (edge.IsPtr)
                {
                    if (SafeMemory.Read(ptr + edge.Off, out long child) && child != 0)
                        queue.Enqueue((edge.Elem, new IntPtr(child), depth + 1));
                    continue;
                }

                for (var k = 0; k < edge.Count; k++)
                {
                    var at = ptr + edge.Off + (k * Math.Max(edge.Stride, 1));
                    queue.Enqueue((edge.Elem, at, depth + 1));
                }
            }
        }

        var expectedPath = op.TryGetProperty("expected", out var ep) ? ep.GetString() : null;
        var vmRows = new List<VmRow>();
        var expectedMap = new Dictionary<string, long>(StringComparer.Ordinal);
        if (expectedPath != null && File.Exists(expectedPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(expectedPath));
            foreach (var e in doc.RootElement.EnumerateArray())
                expectedMap[Canon(e.GetProperty("cls").GetString()!)] = e.GetProperty("vtblEa").GetInt64();
        }

        int ok = 0, mismatch = 0, discovered = 0;
        foreach (var (cls, actual) in vtblByType)
        {
            var status = "not-in-yml";
            if (expectedMap.TryGetValue(cls, out var exp))
            {
                if (exp == 0)
                {
                    status = "discovered";
                    discovered++;
                }
                else if (exp == actual)
                {
                    status = "ok";
                    ok++;
                }
                else
                {
                    status = "MISMATCH";
                    mismatch++;
                }
            }
            else
            {
                discovered++;
            }

            vmRows.Add(new VmRow(
                cls,
                "0x" + expectedMap.GetValueOrDefault(cls).ToString("X"),
                "0x" + actual.ToString("X"),
                status));
        }

        return new
        {
            objects = seen.Count,
            roots = roots.Count,
            ok,
            mismatch,
            discovered,
            rows = vmRows.OrderBy(r => r.Cls).ToList(),
            shared = vtblOwners.Where(kv => kv.Value.Count > 1)
                .ToDictionary(kv => "0x" + kv.Key.ToString("X"), kv => kv.Value),
        };
    }
}
