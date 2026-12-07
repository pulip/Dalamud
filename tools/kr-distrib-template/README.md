# dalamud-distrib (KR)

Static update channel for the Korean Dalamud build from
[`pulip/Dalamud`](https://github.com/pulip/Dalamud) branch `kr`.

CI writes only the `kr/` directory:

| File | Contents |
|---|---|
| `kr/version` | assembly version, supported KR game version, runtime, package name, MD5, git sha |
| `kr/latest.7z` | pruned `bin/Release` archive from the `kr` branch (~13 MB) |

Consumers:

- version: `https://pulip.github.io/dalamud-distrib/kr/version`
- package: `https://pulip.github.io/dalamud-distrib/kr/latest.7z`

(Without GitHub Pages, use
`https://raw.githubusercontent.com/pulip/dalamud-distrib/main/kr/...`.)

PDBs and XML docs are removed before packing; `hashes.json` is regenerated from
the remaining files. The launcher (`DalamudUpdater-KR`) downloads the package
named in `version.Package`, verifies `Hash`, extracts it with SharpCompress to
`addon/Hooks/<AssemblyVersion>` and falls back to its local build when the
network or the package is unavailable.

Do not edit `kr/` by hand; the next `deploy_kr` run overwrites it.
