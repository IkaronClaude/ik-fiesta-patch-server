# ik-fiesta-patch-server

Client-patch tooling for **Fiesta Online** private servers:

- a **packer** (`fiesta-patch`) that diffs your client into incremental patch
  zips and **publishes** them to a server;
- a small **server** that serves the patches, accepts **authenticated uploads**,
  and hosts the **full client** for new players;
- **player clients** in four flavours — a `.bat`, a C# library, a native C DLL,
  and an example WinForms GUI — each doing **update / light-repair / full-repair**.

It's **content-agnostic** — it diffs whatever files you point it at, so it works
on any client file tree (a `fiesta build` output, or raw client files), not just
[ik-fiesta-collab](https://github.com/IkaronClaude/ik-fiesta-collab) projects.

## Layout

```
src/Fiesta.PatchPacker/        the `fiesta-patch` CLI (.NET, no deps) — seed/pack/publish/snapshot/upload
src/Fiesta.PatchServer/        the HTTP server: serves patches + full client, authenticated upload (PUT)
src/Fiesta.PatchClient/        C# client library (update / light / full repair) — the C# DLL
src/Fiesta.PatchClient.Native/ NativeAOT wrapper → native C DLL + fiesta_patch.h
src/Fiesta.PatchClient.Gui/    example WinForms patcher (FiestaPatcher.exe)
client/                        zero-dependency player scripts: patch.bat, repair.bat, full-repair.bat, patcher.config
Dockerfile / Dockerfile.windows  server images (Linux / Windows containers)
```

## How it works

- **Full client vs patches.** Players start from the **full client** (hosted at
  the server's `/download`, or your own CDN) and then **patch** it to current.
  The patch system itself only ever ships the files you *change*.
- **You always hand `pack` the full client.** The first publish against an empty
  server **seeds**: it records the full client as the **v0 baseline**, uploads it
  once to `/download`, and the index sits at **patch 0** (no patches yet).
- **Each later publish** diffs the full client against the server baseline and
  produces:
  - `patch-v<N>.zip` — files changed since the previous version (the incremental);
  - `patch-master.zip` — the **cumulative touched files** (everything changed
    since v0, at current content): a one-shot catch-up over an *existing* client.
    **Not** the whole client.
- Incrementals are pruned once their cumulative size exceeds the master; clients
  too far behind take the master instead.

## Packer CLI (`fiesta-patch`)

```bash
dotnet build -c Release          # produces `fiesta-patch`
```

**Publish (recommended — stateless, server-baseline).** Hand it the full client;
it diffs against the *live* server and pushes only what changed. No local state,
so a build agent with a fresh checkout is always correct. First run seeds:

```bash
# every publish (and the first = seed):
fiesta-patch pack --client /full-client \
  --server https://patches.example.com --api-key "$PATCH_API_KEY" \
  [--base-url https://patches.example.com/] [--overrides /overrides] [--no-full-client]
```

- First publish (empty server): seeds the v0 baseline + uploads the full client
  to `/download` (skip with `--no-full-client` if you host it externally and set
  `FULL_CLIENT_URL` on the server).
- Later publishes: fetch the baseline (`patch-manifest.json` — **hashes only, no
  file download**) + index, diff, upload only the new/changed zips + index, and
  advance the baseline. `/download` is not touched again.

**Local / offline flow.** Keep a local baseline and write artifacts to a dir (to
inspect, or to serve directly):

```bash
fiesta-patch seed   --client /stock-client --manifest patch-state.json [--include .shn,.txt]
fiesta-patch pack   --client /new-client --out /patch-output --manifest patch-state.json [--base-url …] [--overrides …]
fiesta-patch upload --out /patch-output --server https://patches.example.com --api-key "$PATCH_API_KEY"   # push later
```

**Reconstruct a client offline** (CI checks / build a full client to host):

```bash
fiesta-patch snapshot --base /stock-client --patches /patch-output --out /patched-client
```

## Server (`Fiesta.PatchServer`)

Serves the patches + full client, and accepts authenticated uploads. Config is
three env vars:

| Env | Meaning |
|-----|---------|
| `PATCH_DIR` | Data dir (default `/patches`, `C:\patches` on Windows). Holds everything (below). |
| `PATCH_API_KEY` | Enables uploads — `PUT` requires a matching `X-Api-Key`. **Unset → uploads refused (503); serve-only.** |
| `FULL_CLIENT_URL` | Optional. If set, `GET /download` 302-redirects here when no full-client zip is hosted locally (host the multi-GB client on a CDN instead). |

```bash
docker run -p 80:80 -e PATCH_API_KEY=change-me -v /srv/patches:/patches ik-fiesta-patch-server
#                                Windows: -f Dockerfile.windows, -v C:\srv\patches:C:\patches
```

### Data & backups

Everything the server persists lives under the **single `PATCH_DIR` bind mount**:
`patch-index.json`, `patch-manifest.json` (the baseline), `patches/*.zip`, and
`full-client.zip` (`/download`). It's a host bind mount, so it survives
`down`/`up`/recreate — to back up, copy that one directory. **Don't** use a named
volume (`docker compose down -v` would wipe it). It's also largely regenerable:
re-publishing from your client source rebuilds the index, patches, master and
baseline, so the backup is convenience rather than critical — as long as you keep
your client source.

## Patch protocol (the client/server contract)

Plain HTTP — `GET` to consume, `PUT` (with `X-Api-Key`) to publish. Any client
can implement this.

| Method | Path | Auth | Purpose |
|--------|------|------|---------|
| `GET`  | `/patch-index.json` | none | the patch index (schema below) |
| `GET`  | `/patches/<file>.zip` | none | a patch zip (incremental or master) |
| `GET`  | `/download` | none | the full client (hosted zip as `fiesta-client.zip`, else 302 → `FULL_CLIENT_URL`) |
| `GET`  | `/patch-manifest.json` | none | publishing baseline (`{path: sha256}`); only the publisher needs it |
| `GET`  | `/healthz` | none | liveness |
| `PUT`  | `/patch-index.json` | `X-Api-Key` | publish the index |
| `PUT`  | `/patches/<file>.zip` | `X-Api-Key` | publish a patch zip |
| `PUT`  | `/download` | `X-Api-Key` | publish the full client |
| `PUT`  | `/patch-manifest.json` | `X-Api-Key` | advance the baseline |

**`patch-index.json`**

```jsonc
{
  "latestVersion": 7,                 // highest version available (0 right after a seed)
  "minIncrementalVersion": 5,         // below (this-1), a client takes the master
  "masterPatch": {                    // cumulative touched files; null at patch 0
    "version": 7,
    "url": "patches/patch-master.zip",// relative to the base URL, or absolute http(s)
    "sha256": "<lowercase hex>",      // verified before applying
    "fileCount": 42,
    "sizeBytes": 123456
  },
  "patches": [                        // incrementals, ascending by version
    { "version": 6, "url": "patches/patch-v6.zip", "sha256": "…", "fileCount": 3, "sizeBytes": 2048 },
    { "version": 7, "url": "patches/patch-v7.zip", "sha256": "…", "fileCount": 1, "sizeBytes": 512 }
  ]
}
```

**Client algorithm.** Read the local version (default 0); fetch the index.
- **update**: if `master` exists and `local < minIncrementalVersion - 1`, apply
  the master; else apply each `patches[]` entry with `version > local`, ascending
  (download → SHA-256 verify → extract over the client → record version).
- **light repair**: re-apply the master + any incrementals newer than it, over
  the current client (fixes a half-applied patch; touched files only).
- **full repair**: download `/download`, extract, then do a light repair.

## Player clients

One shared core, four ways to ship it:

- **`.bat` (zero dependencies)** — `patch.bat` (update) + `repair.bat` (light) +
  `full-repair.bat` (full) + `patcher.config` (`PatchUrl=https://patches.example.com`).
  Players drop them in the client folder and double-click. Pure PowerShell.
- **C# library — `Fiesta.PatchClient.dll`** — `await new PatchClient().UpdateAsync(
  new PatchClientOptions { BaseUrl = …, ClientDir = …, Repair = RepairMode.None|Light|Full }, progress)`.
  Reports progress via `IProgress<PatchProgress>`. For a custom .NET launcher.
- **Native C DLL — `fiesta_patch.dll` + `fiesta_patch.h`** — same logic via
  NativeAOT, C-ABI, for C/C++/Delphi launchers:
  ```c
  #include "fiesta_patch.h"
  /* mode: 0 = update, 1 = light repair, 2 = full repair */
  int rc = fiesta_patch_update("https://patches.example.com", "C:/Game", 0, my_cb, user);
  /* rc: 0 up-to-date, 1 updated, <0 error */
  ```
  Build: `dotnet publish src/Fiesta.PatchClient.Native -r win-x64 -c Release` (or
  `linux-x64`). NativeAOT needs the platform C toolchain — on Windows the MSVC
  build tools with the VS *Installer* dir on `PATH` (so the linker's `vswhere`
  resolves; CI runners have this).
- **Example GUI — `FiestaPatcher.exe`** (`Fiesta.PatchClient.Gui`) — a small
  WinForms patcher with Update / Repair / Repair(Full) on the C# library. A
  reference UI to fork. Reads `patcher.config` beside the exe and patches its own folder.

**Self-update.** A patch may contain the patcher's own exe. Windows can't overwrite
a running exe, so the library renames the running one aside to `<exe>.old`, writes
the new one, and reports `SelfUpdated` (native return `2`); the GUI then relaunches
and deletes the `.old` on next start. (The `.bat` patcher isn't itself running, so
it just overwrites the exe normally.)

## License

[Apache License 2.0](LICENSE).
