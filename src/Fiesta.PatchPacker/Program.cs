using Fiesta.PatchPacker;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Usage();
    return args.Length == 0 ? 1 : 0;
}

string command = args[0];

// Minimal --key value option parsing.
var opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
for (int i = 1; i < args.Length; i++)
{
    if (!args[i].StartsWith("--")) continue;
    var key = args[i];
    var val = (i + 1 < args.Length && !args[i + 1].StartsWith("--")) ? args[++i] : "";
    opts[key] = val;
}

string Req(string name) => opts.TryGetValue(name, out var v) && v.Length > 0
    ? v : throw new ArgException($"missing required option {name}");
string? Opt(string name) => opts.TryGetValue(name, out var v) && v.Length > 0 ? v : null;
bool Flag(string name) => opts.ContainsKey(name);

try
{
    switch (command)
    {
        case "pack":
        {
            var client = Req("--client");
            var server = Opt("--server");
            if (server is not null)
            {
                // Publish mode: diff against the live server's baseline + upload.
                return await PackCommand.PublishAsync(
                    client, server, Req("--api-key"), Opt("--overrides"), Opt("--base-url"),
                    uploadFullClient: !Flag("--no-full-client"));
            }
            var outDir   = Req("--out");
            var manifest = Opt("--manifest") ?? Path.Combine(outDir, ".patch-manifest.json");
            var (msg, ver) = await PackCommand.ExecuteAsync(
                client, outDir, manifest, Opt("--overrides"), Opt("--base-url"));
            Console.WriteLine(msg);
            return msg.Contains("does not exist") || msg.Contains("No files found") ? 1 : 0;
        }
        case "seed":
        {
            var client   = Req("--client");
            var manifest = Req("--manifest");
            string[]? include = Opt("--include")?
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(e => e.StartsWith('.') ? e : "." + e).ToArray();
            var n = await PackCommand.SeedBaselineAsync(client, manifest, include);
            Console.WriteLine($"Seeded baseline: {n} files -> {manifest}");
            return 0;
        }
        case "snapshot":
        {
            var basePath = Req("--base");
            var patches  = Req("--patches");
            var outDir   = Req("--out");
            var r = await SnapshotCommand.ExecuteAsync(basePath, patches, outDir);
            Console.WriteLine(
                $"Snapshot: {r.SourceFiles} base files + {r.AppliedPatches} patches " +
                $"({r.PatchedFiles} file updates), latest v{r.LatestVersion}, " +
                $"{r.MissingPatches} missing -> {outDir}");
            return r.MissingPatches > 0 ? 1 : 0;
        }
        case "upload":
        {
            var outDir = Req("--out");
            var server = Req("--server");
            var apiKey = Req("--api-key");
            return await UploadCommand.ExecuteAsync(outDir, server, apiKey);
        }
        default:
            Console.Error.WriteLine($"fiesta-patch: unknown command '{command}'");
            Usage();
            return 2;
    }
}
catch (ArgException ex)
{
    Console.Error.WriteLine($"fiesta-patch: {ex.Message}  (try --help)");
    return 2;
}

static void Usage() => Console.WriteLine(
@"fiesta-patch — incremental client-patch packer for Fiesta Online.

Diffs a directory of current client files against a baseline manifest and emits
incremental patch zips + a master zip + patch-index.json, ready to serve. It is
content-agnostic: it works on any client file tree (a `fiesta build` output, or
raw client files), not just ik-fiesta-collab projects.

USAGE
  fiesta-patch seed --client <dir> --manifest <file> [--include .shn,.txt]
  fiesta-patch pack --client <dir> --out <dir> [--manifest <file>]
                    [--overrides <dir>] [--base-url <url>]
  fiesta-patch pack --client <dir> --server <url> --api-key <key>   # publish
                    [--overrides <dir>] [--base-url <url>]
  fiesta-patch snapshot --base <dir> --patches <dir> --out <dir>
  fiesta-patch upload --out <dir> --server <url> --api-key <key>

COMMANDS
  seed   Establish the baseline (version 0) = what players currently have (the
         stock client). Run once before the first pack. --include restricts to
         given extensions (default: all files).

  pack   Diff --client against the baseline; write changed files to
         <out>/patches/patch-v<N>.zip, refresh <out>/patches/patch-master.zip
         and <out>/patch-index.json, then advance the baseline.
           --manifest   default <out>/.patch-manifest.json
           --overrides  files that win over --client (same relative path)
           --base-url   URL prefix for patch URLs in the index
         With --server <url> --api-key <key> instead of --out, pack runs in
         PUBLISH mode: it diffs against the SERVER's live baseline (fetched as
         hashes, no file download), uploads only the changed zips + index, and
         advances the server baseline. Stateless -- ideal for a build agent;
         no local seed/manifest needed.

  snapshot  Reconstruct a fully-patched client: copy --base, then apply every
            patch in --patches (patch-index.json + patches/) into --out. The
            consumer side of pack; the offline twin of the player patcher.

  upload    Push a pack output dir to a running Fiesta.PatchServer: PUTs each
            patches/*.zip then patch-index.json (index last). Authenticated with
            --api-key (the server's PATCH_API_KEY). Lets you build/pack on a
            workstation or build agent and publish to the live server.

SERVE / CLIENT
  server/  — a tiny HTTP server (Windows PowerShell / Dockerfile) that serves the
             output dir. Or serve <out> with any static file server (nginx, etc.).
  client/  — patch.bat / repair.bat / patcher.config: the player-side patcher.");

sealed class ArgException(string message) : Exception(message);
