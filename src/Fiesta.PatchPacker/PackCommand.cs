using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fiesta.PatchPacker;

/// <summary>
/// Tracks file hashes from the last pack, stored as .patch-manifest.json in the project dir.
/// </summary>
public sealed class PackManifest
{
    [JsonPropertyName("version")]
    public int Version { get; set; }

    /// <summary>Current full client: relative path → sha256. The diff baseline.</summary>
    [JsonPropertyName("files")]
    public Dictionary<string, string> Files { get; set; } = new();

    /// <summary>Every file changed since v0 (cumulative). The master = these, at
    /// current content — a catch-up patch over an existing client, not the whole client.</summary>
    [JsonPropertyName("touched")]
    public List<string> Touched { get; set; } = new();
}

/// <summary>
/// Hosted patch index listing all available patches.
/// </summary>
public sealed class PatchIndex
{
    [JsonPropertyName("latestVersion")]
    public int LatestVersion { get; set; }

    [JsonPropertyName("patches")]
    public List<PatchEntry> Patches { get; set; } = new();

    [JsonPropertyName("masterPatch")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MasterPatchEntry? MasterPatch { get; set; }

    [JsonPropertyName("minIncrementalVersion")]
    public int MinIncrementalVersion { get; set; } = 1;
}

public sealed class PatchEntry
{
    [JsonPropertyName("version")]
    public int Version { get; set; }

    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = "";

    [JsonPropertyName("fileCount")]
    public int FileCount { get; set; }

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }
}

public sealed class MasterPatchEntry
{
    [JsonPropertyName("version")]  public int Version   { get; set; }
    [JsonPropertyName("url")]      public string Url    { get; set; } = "";
    [JsonPropertyName("sha256")]   public string Sha256 { get; set; } = "";
    [JsonPropertyName("fileCount")]public int FileCount { get; set; }
    [JsonPropertyName("sizeBytes")]public long SizeBytes{ get; set; }
}

/// <summary>
/// The pack command logic, extracted for testability.
/// Builds incremental patch zips from client build output.
/// </summary>
public static class PackCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <param name="clientDir">Directory of the current client files to publish
    /// (e.g. a `fiesta build` output dir, or any client file tree — the packer is
    /// content-agnostic and diffs whatever is here).</param>
    /// <param name="outputDir">Where patches/ and patch-index.json are written.</param>
    /// <param name="manifestPath">JSON manifest of the last-packed hashes; read to
    /// diff, rewritten after packing. Seed it first with the `seed` command.</param>
    /// <param name="overridesDir">Optional files that win over clientDir (same relpath).</param>
    /// <param name="baseUrl">Optional URL prefix for patch URLs in the index.</param>
    public static async Task<(string message, int version)> ExecuteAsync(
        string clientDir, string outputDir, string manifestPath,
        string? overridesDir = null, string? baseUrl = null)
    {
        // Step 1: the current client files
        if (!Directory.Exists(clientDir))
            return ($"Client directory does not exist: {clientDir}", 0);

        // Step 2: Hash all files. Maps relative path → (sha256, absolute source path)
        var currentFiles = new Dictionary<string, (string hash, string sourcePath)>();
        foreach (var file in Directory.EnumerateFiles(clientDir, "*", SearchOption.AllDirectories))
        {
            var relPath = Path.GetRelativePath(clientDir, file).Replace('\\', '/');
            var hash = await HashFileAsync(file);
            currentFiles[relPath] = (hash, file);
        }

        // Step 2b: Overlay override files (win over clientDir on matching relpath).
        if (!string.IsNullOrEmpty(overridesDir) && Directory.Exists(overridesDir))
        {
            foreach (var file in Directory.EnumerateFiles(overridesDir, "*", SearchOption.AllDirectories))
            {
                var relPath = Path.GetRelativePath(overridesDir, file).Replace('\\', '/');
                var hash = await HashFileAsync(file);
                currentFiles[relPath] = (hash, file);
            }
        }

        if (currentFiles.Count == 0)
            return ("No files found in client directory.", 0);

        // Step 3: Load previous manifest. The baseline (v0) is established by the
        // `seed` command (hashes of what players currently have / the stock client).
        PackManifest? previousManifest = null;
        if (File.Exists(manifestPath))
        {
            previousManifest = JsonSerializer.Deserialize<PackManifest>(
                await File.ReadAllTextAsync(manifestPath), JsonOptions);
        }

        // Step 4: Find changed files
        var changedFiles = new List<string>();
        foreach (var (relPath, (hash, _)) in currentFiles)
        {
            if (previousManifest == null
                || !previousManifest.Files.TryGetValue(relPath, out var prevHash)
                || prevHash != hash)
            {
                changedFiles.Add(relPath);
            }
        }

        if (changedFiles.Count == 0)
            return ("No changes to pack.", previousManifest?.Version ?? 0);

        changedFiles.Sort(StringComparer.OrdinalIgnoreCase);

        // Cumulative touched set: every file changed since v0. The master is built
        // from these (at current content), so it's a catch-up patch over an
        // existing client -- not the whole client (that's the server's /download).
        var touched = new SortedSet<string>(
            previousManifest?.Touched ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var f in changedFiles) touched.Add(f);

        // Step 5: Determine version
        var nextVersion = (previousManifest?.Version ?? 0) + 1;

        // Log changed files
        Console.WriteLine($"  Changed files ({changedFiles.Count}):");
        foreach (var f in changedFiles)
            Console.WriteLine($"    {f}");

        // Step 6: Create zip with only changed files
        var patchesDir = Path.Combine(outputDir, "patches");
        Directory.CreateDirectory(patchesDir);
        var zipFileName = $"patch-v{nextVersion}.zip";
        var zipPath = Path.Combine(patchesDir, zipFileName);

        // Delete if exists (re-packing same version)
        if (File.Exists(zipPath)) File.Delete(zipPath);

        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            foreach (var relPath in changedFiles.OrderBy(f => f))
            {
                var sourcePath = currentFiles[relPath].sourcePath;
                zip.CreateEntryFromFile(sourcePath, relPath);
            }
        }

        // Step 6b: Create/overwrite the master = cumulative touched files at current
        // content (skipping any since-deleted ones). A player with an existing
        // client applies this to catch up in one shot; brand-new players get the
        // full client from the server's /download instead.
        var masterFiles = touched.Where(currentFiles.ContainsKey)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        var masterZipPath = Path.Combine(patchesDir, "patch-master.zip");
        if (File.Exists(masterZipPath)) File.Delete(masterZipPath);
        using (var masterZip = ZipFile.Open(masterZipPath, ZipArchiveMode.Create))
        {
            foreach (var relPath in masterFiles)
                masterZip.CreateEntryFromFile(currentFiles[relPath].sourcePath, relPath);
        }
        var masterHash = await HashFileAsync(masterZipPath);
        var masterSize = new FileInfo(masterZipPath).Length;
        var masterUrl = "patches/patch-master.zip";
        if (!string.IsNullOrEmpty(baseUrl))
            masterUrl = (baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/") + masterUrl;

        // Step 7: Hash the zip
        var zipHash = await HashFileAsync(zipPath);
        var zipSize = new FileInfo(zipPath).Length;

        // Step 8: Update patch-index.json
        var indexPath = Path.Combine(outputDir, "patch-index.json");
        PatchIndex index;
        if (File.Exists(indexPath))
        {
            index = JsonSerializer.Deserialize<PatchIndex>(
                await File.ReadAllTextAsync(indexPath), JsonOptions) ?? new PatchIndex();
        }
        else
        {
            index = new PatchIndex();
        }

        var patchUrl = $"patches/{zipFileName}";
        if (!string.IsNullOrEmpty(baseUrl))
        {
            var prefix = baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/";
            patchUrl = prefix + patchUrl;
        }

        index.Patches.Add(new PatchEntry
        {
            Version = nextVersion,
            Url = patchUrl,
            Sha256 = zipHash,
            FileCount = changedFiles.Count,
            SizeBytes = zipSize
        });
        index.LatestVersion = nextVersion;

        // Update master patch entry in index
        index.MasterPatch = new MasterPatchEntry
        {
            Version   = nextVersion,
            Url       = masterUrl,
            Sha256    = masterHash,
            FileCount = masterFiles.Count,
            SizeBytes = masterSize
        };

        // Prune oldest incrementals while their cumulative size exceeds the master patch size.
        // Clients below minIncrementalVersion fall back to master (always at latestVersion).
        if (index.Patches.Count > 1)
        {
            index.Patches.Sort((a, b) => a.Version.CompareTo(b.Version)); // oldest first
            while (index.Patches.Count > 1
                   && index.Patches.Sum(p => p.SizeBytes) > masterSize)
            {
                var pruned = index.Patches[0];
                index.Patches.RemoveAt(0);
                var prunedZip = Path.Combine(patchesDir, $"patch-v{pruned.Version}.zip");
                if (File.Exists(prunedZip)) File.Delete(prunedZip);
            }
        }
        index.MinIncrementalVersion = index.Patches.Count > 0
            ? index.Patches.Min(p => p.Version)
            : nextVersion; // no incrementals remain — must use master for any client

        await File.WriteAllTextAsync(indexPath, JsonSerializer.Serialize(index, JsonOptions));

        // Step 9: Update pack manifest
        var newManifest = new PackManifest
        {
            Version = nextVersion,
            Files = currentFiles.ToDictionary(kv => kv.Key, kv => kv.Value.hash),
            Touched = touched.ToList()
        };
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(newManifest, JsonOptions));

        return ($"Packed version {nextVersion}: {changedFiles.Count} files, {zipSize} bytes", nextVersion);
    }

    /// <summary>
    /// Server-baseline publish: pack against what's actually live and upload.
    /// Pulls the server's published baseline (patch-manifest.json — hashes only,
    /// no file download) and current index, diffs <paramref name="clientDir"/>
    /// against them, then diff-uploads the new/changed zips + index and advances
    /// the server baseline. Stateless: needs no local seed/manifest, so a build
    /// agent with a fresh checkout produces a correct incremental every time.
    /// </summary>
    public static async Task<int> PublishAsync(
        string clientDir, string server, string apiKey,
        string? overridesDir = null, string? baseUrl = null, bool uploadFullClient = true)
    {
        if (!Directory.Exists(clientDir))
        {
            Console.Error.WriteLine($"Client directory does not exist: {clientDir}");
            return 1;
        }

        string serverBase = server.TrimEnd('/') + "/";
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(60) };

        string temp = Path.Combine(Path.GetTempPath(), "fiesta-publish-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            // Prime the temp dir with the server's published baseline + index, so
            // the existing pack logic diffs against the live state.
            string manifestPath = Path.Combine(temp, "patch-manifest.json");
            string indexPath = Path.Combine(temp, "patch-index.json");
            bool haveBaseline = await TryDownloadAsync(http, serverBase + "patch-manifest.json", manifestPath);
            await TryDownloadAsync(http, serverBase + "patch-index.json", indexPath);

            if (!haveBaseline)
            {
                // First publish = SEED. Record the full client as the v0 baseline and
                // publish it once as the downloadable full client; no patches yet.
                // New players grab /download, then patch up from v0.
                int seeded = await SeedBaselineAsync(clientDir, manifestPath);
                await File.WriteAllTextAsync(indexPath, JsonSerializer.Serialize(new PatchIndex(), JsonOptions));
                await UploadCommand.PutFileAsync(http, serverBase + "patch-index.json", indexPath, apiKey);
                await UploadCommand.PutFileAsync(http, serverBase + "patch-manifest.json", manifestPath, apiKey);
                Console.WriteLine($"Seeded baseline v0 ({seeded} files); no patches yet.");
                if (uploadFullClient)
                {
                    string clientZip = Path.Combine(temp, "full-client.zip");
                    ZipFile.CreateFromDirectory(clientDir, clientZip);
                    await UploadCommand.PutFileAsync(http, serverBase + "download", clientZip, apiKey);
                    Console.WriteLine("Published the full client to /download.");
                }
                else
                {
                    Console.WriteLine("Skipped the full-client upload (--no-full-client) -- set FULL_CLIENT_URL on the server for /download.");
                }
                return 0;
            }

            Console.WriteLine("Diffing against the server baseline (patch-manifest.json).");
            var (msg, ver) = await ExecuteAsync(clientDir, temp, manifestPath, overridesDir, baseUrl);
            Console.WriteLine(msg);
            if (msg.StartsWith("No changes", StringComparison.Ordinal)) return 0; // nothing to publish
            if (ver == 0) return 1;                                               // no files / missing dir

            int rc = await UploadCommand.UploadDirAsync(temp, serverBase, apiKey, http);
            if (rc != 0) return rc;

            // Advance the server baseline so the next publish diffs against this one.
            await UploadCommand.PutFileAsync(http, serverBase + "patch-manifest.json", manifestPath, apiKey);
            Console.WriteLine($"Published version {ver} to {serverBase}");
            return 0;
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { /* best effort cleanup */ }
        }
    }

    private static async Task<bool> TryDownloadAsync(HttpClient http, string url, string dest)
    {
        try
        {
            using var resp = await http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return false;
            await using var fs = File.Create(dest);
            await resp.Content.CopyToAsync(fs);
            return true;
        }
        catch (HttpRequestException)
        {
            return false; // unreachable now surfaces as a clear error at upload time
        }
    }

    /// <summary>
    /// Seed the baseline manifest (version 0) by hashing what players currently
    /// have — the stock client tree at <paramref name="clientDir"/>. The first
    /// <c>pack</c> then includes every file that differs from this baseline
    /// (including files that differ only due to rebuild/roundtrip fidelity, which
    /// players still need to pass client integrity checks). Subsequent packs only
    /// include actually-changed files. Optionally restrict to
    /// <paramref name="includeExtensions"/> (e.g. <c>.shn</c>, <c>.txt</c>);
    /// null/empty includes everything.
    /// </summary>
    public static async Task<int> SeedBaselineAsync(
        string clientDir, string manifestPath, IReadOnlyCollection<string>? includeExtensions = null)
    {
        var allFiles = new Dictionary<string, string>();
        if (Directory.Exists(clientDir))
        {
            foreach (var file in Directory.EnumerateFiles(clientDir, "*", SearchOption.AllDirectories))
            {
                if (includeExtensions is { Count: > 0 }
                    && !includeExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                    continue;
                var relPath = Path.GetRelativePath(clientDir, file).Replace('\\', '/');
                allFiles[relPath] = await HashFileAsync(file);
            }
        }

        var manifest = new PackManifest { Version = 0, Files = allFiles };
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, JsonOptions));
        return allFiles.Count;
    }

    private static async Task<string> HashFileAsync(string path)
    {
        var bytes = await File.ReadAllBytesAsync(path);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
