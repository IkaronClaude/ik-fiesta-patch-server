# ik-fiesta-patch-server

Client-patch tooling for **Fiesta Online** private servers:

- a **packer** (`fiesta-patch`) that turns a directory of client files into
  incremental patch zips + a manifest, and **uploads** them to a server;
- a small **server** that hosts the patches over HTTP **and accepts
  authenticated uploads**, so you can build/pack on a workstation or build agent
  and publish to the live server;
- **player-side clients** in several flavours — a `.bat`, a C# library, a native
  C DLL, and an example GUI patcher.

It's **content-agnostic** — it diffs whatever files you point it at, so it works
on any client file tree (a `fiesta build` output, or raw client files), not just
[ik-fiesta-collab](https://github.com/IkaronClaude/ik-fiesta-collab) projects.

## Layout

```
src/Fiesta.PatchPacker/        the `fiesta-patch` CLI (.NET, no deps) — seed/pack/snapshot/upload
src/Fiesta.PatchServer/        the HTTP server: serves patches + authenticated upload (PUT)
src/Fiesta.PatchClient/        C# client library (fetch/verify/apply) — the C# DLL
src/Fiesta.PatchClient.Native/ NativeAOT wrapper → native C DLL + fiesta_patch.h
src/Fiesta.PatchClient.Gui/    example WinForms patcher (FiestaPatcher.exe)
client/                        zero-dependency player patcher: patch.bat, repair.bat, patcher.config
Dockerfile / Dockerfile.windows  server images (Linux / Windows containers)
```

## How patching works

1. **seed** once — record hashes of what players currently have (the stock client).
2. **build/produce** your updated client files (e.g. `fiesta build`).
3. **pack** — diff the updated files against the manifest → write an incremental
   `patch-v<N>.zip` (changed files only), refresh `patch-master.zip` (everything),
   update `patch-index.json`, and advance the manifest.
4. **upload** — push the output to a running server (authenticated), or serve the
   directory directly.
5. The **player client** reads `patch-index.json` and pulls either the
   incrementals it's missing or the full master, verifying SHA-256 before applying.

Incrementals are kept only while their cumulative size stays under the master
zip; older ones are pruned and those clients fall back to the master.

## Packer CLI (`fiesta-patch`)

```bash
dotnet build -c Release          # produces `fiesta-patch`
```

**Publish (recommended — stateless, server-baseline).** Diffs your client against
what's *live on the server* and uploads only what changed. It needs no local
baseline, so a build agent with a fresh checkout produces the right incremental
every time:

```bash
fiesta-patch pack --client /new-client \
  --server https://patches.example.com --api-key "$PATCH_API_KEY" \
  [--base-url https://patches.example.com/] [--overrides /overrides]
```

It GETs the server's baseline (`patch-manifest.json` — **hashes only, no file
download**) + current index, diffs `--client` against them, then uploads only the
new/changed zips + index and advances the server baseline.

**Local / offline flow.** Keep a local baseline and write artifacts to a
directory — to inspect them, or serve the directory directly without uploads:

```bash
# baseline = what players have now (run once)
fiesta-patch seed --client /stock-client --manifest patch-state.json [--include .shn,.txt]
# diff + write patches to /patch-output
fiesta-patch pack --client /new-client --out /patch-output --manifest patch-state.json [--base-url …] [--overrides …]
# (optional) push that output to a server later:
fiesta-patch upload --out /patch-output --server https://patches.example.com --api-key "$PATCH_API_KEY"
```

**Reconstruct a client offline** (CI verification / seeding a fresh full download):

```bash
fiesta-patch snapshot --base /stock-client --patches /patch-output --out /patched-client
```

`pack` writes `patches/patch-v<N>.zip` (changed files), refreshes
`patch-master.zip` (everything) and `patch-index.json`; `--overrides` win over
`--client`. Both publish and `upload` diff by SHA-256 and push **only the changed
zips**, index last (so a client polling mid-upload never sees a dangling
reference).

## Server (`Fiesta.PatchServer`)

Serves the patches **and** accepts authenticated uploads. Configuration is two
env vars:

| Env | Meaning |
|-----|---------|
| `PATCH_DIR` | Data dir (default `/patches`, or `C:\patches` on Windows). Holds `patch-index.json` + `patches/`. |
| `PATCH_API_KEY` | Enables uploads. Set it → `PUT` requires a matching `X-Api-Key`. **Unset → uploads refused (503); serve-only.** |

```bash
# serve + allow uploads (mount your data dir; it persists the patches)
docker run -p 80:80 -e PATCH_API_KEY=change-me -v /srv/patches:/patches ik-fiesta-patch-server
#                              Windows: -f Dockerfile.windows, -v C:\srv\patches:C:\patches
```

For a **serve-only** deployment, just don't set `PATCH_API_KEY` (or front the
`pack` output with any static file server — nginx, S3, a CDN — uploads are only
needed if you want to push remotely).

## Patch protocol (the client/server contract)

The server is plain HTTP; any client implements these. There's no dynamic API —
serving is just static `GET`s, and upload is `PUT` with a header.

**Endpoints**

| Method | Path | Auth | Purpose |
|--------|------|------|---------|
| `GET`  | `/patch-index.json` | none | the patch index (schema below) |
| `GET`  | `/patches/<file>.zip` | none | a patch zip |
| `GET`  | `/patch-manifest.json` | none | publishing baseline (`{path: sha256}` of the live client); only the publisher needs it, read-open since it reveals no more than the public master |
| `PUT`  | `/patch-index.json` | `X-Api-Key` | publish the index |
| `PUT`  | `/patches/<file>.zip` | `X-Api-Key` | publish a patch zip |
| `PUT`  | `/patch-manifest.json` | `X-Api-Key` | advance the baseline |
| `GET`  | `/healthz` | none | liveness |

**`patch-index.json`**

```jsonc
{
  "latestVersion": 7,                 // highest version available
  "minIncrementalVersion": 5,         // below (this-1), a client must take the master
  "masterPatch": {                    // full snapshot; may be null
    "version": 7,
    "url": "patches/patch-master.zip",// relative to the base URL, or absolute http(s)
    "sha256": "<lowercase hex>",      // verified before applying
    "fileCount": 1234,
    "sizeBytes": 456789
  },
  "patches": [                        // incrementals, ascending by version
    { "version": 6, "url": "patches/patch-v6.zip", "sha256": "…", "fileCount": 3, "sizeBytes": 2048 },
    { "version": 7, "url": "patches/patch-v7.zip", "sha256": "…", "fileCount": 1, "sizeBytes": 512 }
  ]
}
```

**Client algorithm** (what `patch.bat` / the libraries do): read the local
version (default 0); fetch the index; if `master` exists and
`local < minIncrementalVersion - 1`, download + verify + extract the master and
set version = master's; else apply each `patches[]` entry with `version > local`
in order (download → SHA-256 verify → extract → record version). A zip is
applied by extracting it over the client dir (overwrite). Repair = treat local
version as `-1` to force the master.

## Player clients

Pick whichever fits how you ship your launcher:

- **`.bat` (zero dependencies)** — `client/patch.bat` + `patcher.config`
  (`PatchUrl=https://patches.example.com`). Players drop both in the client
  folder and double-click; `repair.bat` forces a full re-download. Pure
  PowerShell, nothing to install.
- **C# library — `Fiesta.PatchClient.dll`** — reference it and call
  `new PatchClient().UpdateAsync(new PatchClientOptions { BaseUrl = …, ClientDir = … }, progress)`.
  Reports progress via `IProgress<PatchProgress>`; returns up-to-date / updated /
  failed. Use this from a custom .NET launcher.
- **Native C DLL — `fiesta_patch.dll` + `fiesta_patch.h`** — the same logic
  compiled with NativeAOT to a C-ABI library, for C/C++/Delphi launchers:
  ```c
  #include "fiesta_patch.h"
  int rc = fiesta_patch_update("https://patches.example.com", "C:/Game", /*repair*/0, my_cb, user);
  // rc: 0 up-to-date, 1 updated, <0 error
  ```
  Build it: `dotnet publish src/Fiesta.PatchClient.Native -r win-x64 -c Release`
  (or `linux-x64`). NativeAOT needs the platform C toolchain — on Windows the
  MSVC build tools, with the VS *Installer* dir on `PATH` so the linker's
  `vswhere` resolves (CI runners have this already).
- **Example GUI — `FiestaPatcher.exe`** (`Fiesta.PatchClient.Gui`) — a small
  WinForms patcher (progress bar + Update/Repair) built on the C# library. A
  reference UI to fork, not a finished product. Reads `patcher.config` beside the
  exe and patches its own folder.

## License

[Apache License 2.0](LICENSE).
