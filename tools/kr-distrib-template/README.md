# dalamud-distrib (KR)

Static update channel for the Korean Dalamud build from
[`pulip/Dalamud`](https://github.com/pulip/Dalamud) branch `kr`.

CI writes only the `kr/` directory:

| File | Contents |
|---|---|
| `kr/version` | assembly version, supported KR game version, runtime, MD5, git sha |
| `kr/latest.zip` | `bin/Release` archive from the `kr` branch |

Consumers:

- version: `https://pulip.github.io/dalamud-distrib/kr/version`
- package: `https://pulip.github.io/dalamud-distrib/kr/latest.zip`

(Without GitHub Pages, use
`https://raw.githubusercontent.com/pulip/dalamud-distrib/main/kr/...`.)

The launcher (`DalamudUpdater-KR`) downloads `latest.zip`, verifies `Hash`,
extracts it to `addon/Hooks/<AssemblyVersion>` and falls back to its local
build when the network or the package is unavailable.

Do not edit `kr/` by hand; the next `deploy_kr` run overwrites it.
