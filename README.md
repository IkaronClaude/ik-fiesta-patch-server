# ik-fiesta-patch-server

Client-patch tooling for **Fiesta Online** private servers: a **packer** that turns
a directory of client files into incremental patch zips + a manifest, and a tiny
**server** that hosts them over HTTP. Plus the player-side **patcher** scripts.

It's **content-agnostic** — it diffs whatever files you point it at, so it works
on any client file tree (a `fiesta build` output, or raw client files), not just
[ik-fiesta-collab](https://github.com/IkaronClaude/ik-fiesta-collab) projects. (The packer was
split out of ik-fiesta-collab; `fiesta build` output is byte-equivalent to import input, so
there was never anything tool-specific about it.)

## Layout

```
src/Fiesta.PatchPacker/   the `fiesta-patch` CLI (.NET, no deps) — seed + pack
server/serve-patches.ps1  tiny HTTP file server (used by the Windows image)
client/                   player-side patcher: patch.bat, repair.bat, patcher.config
Dockerfile                Linux server image (nginx)
Dockerfile.windows        Windows server image (Server Core + serve-patches.ps1)
```

## How patching works

1. **seed** once: record hashes of what players currently have (the stock client).
2. **build/produce** your updated client files (e.g. `fiesta build`).
3. **pack**: diff the updated files against the manifest → write an incremental
   `patch-v<N>.zip` (changed files only), refresh `patch-master.zip` (everything),
   update `patch-index.json`, and advance the manifest.
4. **serve** the output dir; the player patcher reads `patch-index.json` and pulls
   either the incrementals it's missing or the master patch.

The index keeps incrementals only while their cumulative size stays under the
master zip; older ones are pruned and those clients fall back to the master.

## Packer CLI

```bash
dotnet build -c Release          # produces `fiesta-patch`

# 1. baseline = what players have now
fiesta-patch seed --client /stock-client --manifest patch-state.json [--include .shn,.txt]

# 2. after producing new client files:
fiesta-patch pack --client /new-client --out /patch-output \
  --manifest patch-state.json [--base-url https://patches.example.com/] [--overrides /overrides]
```

`pack` writes `/patch-output/patches/patch-v<N>.zip`, `patch-master.zip`, and
`patch-index.json`. `--overrides` files win over `--client` on matching paths.

## Server

Serve the `pack` output dir with any static file server, or use the images:

```bash
# Linux (nginx)
docker run -p 80:80 -v /patch-output:/usr/share/nginx/html:ro ik-fiesta-patch-server
# Windows (Server Core)
docker run -p 80:80 -v C:\patch-output:C:\patches ik-fiesta-patch-server  # -f Dockerfile.windows
```

## License

[Apache License 2.0](LICENSE).
