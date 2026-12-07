# KR CI and distrib

The KR fork keeps the upstream CI shape and only replaces the publishing target.
Signing and deployment to `goatcorp/dalamud-distrib` are removed; the `kr` branch
publishes itself to `pulip/dalamud-distrib` instead.

## What the workflow does

| Job | Trigger | Result |
|---|---|---|
| `build` (Debug, Release) | any push / PR / manual | native + managed build, `Dalamud.Test`, hashlist, artifact |
| `build` → Attest | `pulip` push, Release | build provenance for the Release artifact |
| `check_api_compat` | pull request | compares the PR build with the previous KR package (falls back to upstream staging) |
| `deploy_kr` | push or manual run on `refs/heads/kr` | prunes `bin/Release`, regenerates the hashlist, writes `kr/latest.7z` and `kr/version` to `pulip/dalamud-distrib` |

The build job imports goatcorp's release tags (`git fetch --tags`) before
building. Forks do not carry those tags, and `Dalamud.csproj` derives
`AssemblyVersion` from `git describe --tags`; without the fetch the version
becomes a bare commit hash and the launcher cannot order releases.

`master` never deploys. That leaves `master` free for upstream syncs without a
goatcorp merge overwriting the KR package.

The build is unsigned, like the CN forks: Dalamud does not require Authenticode,
and the hashlist is still generated.

The distrib package is not the raw `bin/Release`: `deploy_kr` removes `*.pdb`
(78 MB) and `*.xml` (43 MB), keeps only `runtimes/win-x64`, regenerates
`hashes.json`, and packs the remaining 60 files into a 7z archive with
`-md=32m` (kept under SharpCompress's default 64 MiB LZMA2 dictionary limit).
That takes the download from 49.8 MB (raw zip) to about 13.5 MB. The CI artifact still
contains the PDBs for crash analysis (90-day retention).

## Other workflows

The other upstream workflows (`backup`, `generate-changelog`, `rollup`,
`tag-build`, `update-submodules`) are now gated to `goatcorp/Dalamud`. On a fork
they would either fail for missing secrets or, in the case of
`update-submodules`, repoint `lib/FFXIVClientStructs` away from the KR branch on
a 6-hour schedule. Version tags come from the tag fetch in `main.yml` instead.

## One-time setup

1. Enable Actions in the fork (`Settings → Actions → Allow all actions`).
2. Create `pulip/dalamud-distrib` (public, `main` branch) with a `README.md`
   and an empty `.nojekyll`. `tools/init-kr-distrib.ps1` seeds the layout,
   wires the remote and pushes the first commit:

   ```powershell
   .\tools\init-kr-distrib.ps1 -Path C:\dev\dalamud-distrib `
       -Remote git@github.com:pulip/dalamud-distrib.git
   ```

3. Generate a deploy key and install it:

   ```sh
   ssh-keygen -t ed25519 -f dalamud-kr-deploy -N ""
   ```

   - Public key → `pulip/dalamud-distrib → Settings → Deploy keys`, **Allow write access**.
   - Private key → `Pulip/Dalamud → Settings → Secrets and variables → Actions`,
     name `DEPLOY_SSH`.

   The deploy job pushes directly to `main`, so do not require pull requests on
   the distrib repository (or allow the deploy key to bypass the rule).

4. Optional but recommended: `pulip/dalamud-distrib → Settings → Pages`,
   deploy from branch `main`, folder `/`. The package is then available at
   `https://pulip.github.io/dalamud-distrib/kr/`.
5. Commit the KR tests (`Dalamud.Test/Game/Korean*Tests.cs`) so `dotnet test`
   actually covers the KR language and layout work.

The first successful run creates `kr/latest.7z` and `kr/version`; no manual
bootstrap commit is needed. A legacy `kr/latest.zip` is deleted by the deploy.

## Version file

`deploy_kr` remembers existing fields and updates these:

```json
{
  "AssemblyVersion": "15.0.4.2-4-g4855e8ed9",
  "SupportedGameVer": "2026.11.25.0000.0000",
  "RuntimeVersion": "10.0.1",
  "RuntimeRequired": true,
  "Package": "latest.7z",
  "Hash": "815652132501D6BC0E04790EBF110BFA",
  "GitSha": "4855e8ed94fe6f2153daa063714768cd084e3b5c",
  "Revision": "7710"
}
```

`Hash` is the MD5 of the package named by `Package` (the 7z), not of
`hashes.json`. The updater verifies it before extracting.

`SupportedGameVer` and `RuntimeVersion` are the `KR_GAME_VER` / `RUNTIME_VERSION`
values at the top of the `deploy_kr` job. Bump `KR_GAME_VER` for every KR client
patch so launchers and plugins can tell which client the build targets. The
updater itself decides freshness from `AssemblyVersion`.

## Upstream sync

`.github/workflows/sync-upstream.yml` runs daily (and on demand) to merge
`goatcorp/master` into `master` on a `sync/upstream-master` branch and open or
update a PR. A manual run can target `kr` (choice input); a merge conflict
aborts the run instead of force-pushing a broken branch.

Add a `SYNC_TOKEN` repository secret (classic PAT with `repo`; add `workflow`
only if the PAT must edit workflow files). Without it the job falls back to
`GITHUB_TOKEN`, but pushes/PRs made with that token do not trigger `main.yml`,
so the sync PR will not get a build.

## Consuming the package

The launcher/updater should read:

- version: `https://pulip.github.io/dalamud-distrib/kr/version`
- package: `https://pulip.github.io/dalamud-distrib/kr/latest.7z`

Without Pages, the same files are reachable via
`https://raw.githubusercontent.com/pulip/dalamud-distrib/main/kr/...`.

`DalamudUpdater-KR` checks `kr/version` on startup (Pages, then raw GitHub) and
downloads the named package only when the remote version is newer than the local
`addon/Hooks/<version>`. The package's MD5 (`Hash`) is verified before extract,
the files are staged and moved into place, and any failure (offline, missing
package, hash mismatch) leaves the local build selected. 7z is extracted with
SharpCompress 0.50.12 (also fixes the `WriteToDirectory` path traversal advisory
GHSA-6c8g-7p36-r338); version files without `Package` fall back to `latest.7z`,
then `latest.zip` (pre-7z distrib). Set `"AutoUpdate": false` in
`DalamudUpdaterConfig.json` to disable the check.

## Caveats

- The package is unsigned. Windows Smart App Control and some antivirus products
  may warn; the CN forks ship the same way.
- PDBs are not in the distrib. Crash stack traces keep method names but lose
  file/line information; download the CI artifact if you need symbols.
- Signature/resolver validation against the game binary cannot run on hosted
  runners. Only language/layout unit tests run in CI.
- The sync workflow targets `master` on a schedule. Merging upstream into `kr`
  is manual (or a deliberate `workflow_dispatch`) because KR patches touch the
  same files.
