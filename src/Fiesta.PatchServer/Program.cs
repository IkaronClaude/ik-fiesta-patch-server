// Fiesta patch server: serves patch-index.json + patches/*.zip over HTTP, and
// accepts authenticated uploads (PUT, X-Api-Key) so a build agent can push pack
// output with `fiesta-patch upload`. Set PATCH_API_KEY to enable uploads; leave
// it unset for a serve-only (read-only) deployment. PATCH_DIR is the data dir.

var builder = WebApplication.CreateBuilder(args);
// Patch zips (esp. the master) can be large -- don't cap the upload body.
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = null);
var app = builder.Build();

string dataDir = Environment.GetEnvironmentVariable("PATCH_DIR") is { Length: > 0 } d
    ? d
    : OperatingSystem.IsWindows() ? @"C:\patches" : "/patches";
string patchesDir = Path.Combine(dataDir, "patches");
Directory.CreateDirectory(patchesDir);
string? apiKey = Environment.GetEnvironmentVariable("PATCH_API_KEY");
// Optional external location of the full client (CDN / file host). If set,
// GET /download 302-redirects here when no full-client zip is hosted locally.
string? fullClientUrl = Environment.GetEnvironmentVariable("FULL_CLIENT_URL");

app.Logger.LogInformation("Patch dir: {Dir}", dataDir);
app.Logger.LogInformation("Uploads: {State}",
    string.IsNullOrEmpty(apiKey) ? "DISABLED (set PATCH_API_KEY to enable)" : "enabled (PUT, X-Api-Key)");

string IndexPath() => Path.Combine(dataDir, "patch-index.json");
string ManifestPath() => Path.Combine(dataDir, "patch-manifest.json");
string FullClientPath() => Path.Combine(dataDir, "full-client.zip");
string PatchPath(string file) => Path.Combine(patchesDir, file);

// A safe patch filename: no path separators, no traversal, must be a zip.
static bool IsPatchName(string file) =>
    !string.IsNullOrEmpty(file)
    && file.IndexOfAny(['/', '\\']) < 0
    && !file.Contains("..", StringComparison.Ordinal)
    && file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

// --- serve (public) ---
app.MapGet("/patch-index.json", () =>
    File.Exists(IndexPath()) ? Results.File(IndexPath(), "application/json") : Results.NotFound());

app.MapGet("/patches/{file}", (string file) =>
    IsPatchName(file) && File.Exists(PatchPath(file))
        ? Results.File(PatchPath(file), "application/zip")
        : Results.NotFound());

// Full client for new players (NOT the master -- the master is only the touched
// files). Serves the hosted full-client zip if one was uploaded (PUT /download),
// else redirects to FULL_CLIENT_URL (external host), else 404. New players grab
// this once, unzip into an empty folder, then run the patcher to catch up.
app.MapGet("/download", () =>
{
    if (File.Exists(FullClientPath()))
        return Results.File(FullClientPath(), "application/zip", fileDownloadName: "fiesta-client.zip");
    return string.IsNullOrEmpty(fullClientUrl) ? Results.NotFound() : Results.Redirect(fullClientUrl, permanent: false);
});

// Baseline manifest = file->sha256 of the current full client. It's the
// publishing baseline `fiesta-patch pack --server` diffs against (hashes only,
// no file download). Read is open (it's no more revealing than the public
// master zip); only the upload (PUT below) is key-gated. Players never need it.
app.MapGet("/patch-manifest.json", () =>
    File.Exists(ManifestPath()) ? Results.File(ManifestPath(), "application/json") : Results.NotFound());

app.MapGet("/healthz", () => Results.Ok("ok"));

// --- upload (PUT, API key) ---
async Task<IResult> SaveAsync(HttpRequest req, string dest)
{
    if (string.IsNullOrEmpty(apiKey))
        return Results.Problem("Uploads are disabled (PATCH_API_KEY not set).", statusCode: 503);
    if (!CryptographicEquals(req.Headers["X-Api-Key"].ToString(), apiKey))
        return Results.Unauthorized();

    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
    string tmp = dest + ".upload-" + Guid.NewGuid().ToString("N");
    try
    {
        await using (var fs = File.Create(tmp))
            await req.Body.CopyToAsync(fs);
        File.Move(tmp, dest, overwrite: true); // swap in atomically
    }
    finally
    {
        if (File.Exists(tmp)) File.Delete(tmp);
    }
    app.Logger.LogInformation("Uploaded {File} ({Bytes} bytes)", Path.GetFileName(dest), new FileInfo(dest).Length);
    return Results.Ok(new { saved = Path.GetFileName(dest) });
}

// Upload zips first, then the index last (so clients never read an index that
// references a not-yet-uploaded zip).
app.MapPut("/patches/{file}", (string file, HttpRequest req) =>
    IsPatchName(file) ? SaveAsync(req, PatchPath(file)) : Task.FromResult(Results.BadRequest("invalid patch name")));

app.MapPut("/patch-index.json", (HttpRequest req) => SaveAsync(req, IndexPath()));

app.MapPut("/patch-manifest.json", (HttpRequest req) => SaveAsync(req, ManifestPath()));

// Upload the full client (once, at seed -- or to refresh the download baseline).
app.MapPut("/download", (HttpRequest req) => SaveAsync(req, FullClientPath()));

app.Run();

// Length-independent compare so the key check doesn't leak timing.
static bool CryptographicEquals(string a, string b)
{
    if (a.Length != b.Length) return false;
    int diff = 0;
    for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
    return diff == 0;
}
