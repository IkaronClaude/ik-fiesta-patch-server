using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Fiesta.PatchClient;

/// <summary>How to bring the client up to date.</summary>
public enum RepairMode
{
    /// <summary>Normal: apply the incrementals the client is missing (or the master if too far behind).</summary>
    None,
    /// <summary>Light repair: re-apply the master + any newer incrementals over the current client,
    /// regardless of its recorded version — fixes a half-applied/corrupted patch cheaply (touched files only).</summary>
    Light,
    /// <summary>Full repair: re-download the whole client from <c>/download</c>, then bring it current.
    /// Last resort; far larger than light.</summary>
    Full,
}

/// <summary>What to patch and where from.</summary>
public sealed record PatchClientOptions
{
    /// <summary>Patch server base URL, e.g. <c>https://patches.example.com/</c>.</summary>
    public required string BaseUrl { get; init; }

    /// <summary>Local client directory to bring up to date.</summary>
    public required string ClientDir { get; init; }

    /// <summary>Version-tracking file inside <see cref="ClientDir"/>.</summary>
    public string VersionFileName { get; init; } = ".fiesta-version";

    /// <summary>Update vs light/full repair. Default = normal update.</summary>
    public RepairMode Repair { get; init; } = RepairMode.None;
}

public enum PatchOutcome { UpToDate, Updated, Failed }

/// <summary>Progress tick. <see cref="Total"/> is 0 when indeterminate.</summary>
public sealed record PatchProgress(string Phase, long Current, long Total, string Message);

/// <summary><see cref="SelfUpdated"/> is true when a patch replaced the running
/// executable (the patcher updated itself) -- the host should relaunch.</summary>
public sealed record PatchResult(
    PatchOutcome Outcome, int FromVersion, int ToVersion, string Message, bool SelfUpdated = false);

/// <summary>
/// Applies published patches to a local client directory: reads the current
/// version, fetches <c>patch-index.json</c>, then either replays the missing
/// incrementals or falls back to the full master — each download SHA-256
/// verified before it's extracted. Mirrors the bundled patch.bat.
/// </summary>
public sealed class PatchClient
{
    private readonly HttpClient _http;
    // Path of the running executable, so a patch that contains it can self-update.
    private readonly string? _processPath = Environment.ProcessPath;
    private bool _selfUpdated;

    public PatchClient(HttpClient? http = null) => _http = http ?? new HttpClient();

    public async Task<PatchResult> UpdateAsync(
        PatchClientOptions options,
        IProgress<PatchProgress>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            return await RunAsync(options, progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PatchResult(PatchOutcome.Failed, 0, 0, ex.Message);
        }
    }

    private async Task<PatchResult> RunAsync(
        PatchClientOptions options, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        _selfUpdated = false;
        string baseUrl = options.BaseUrl.TrimEnd('/') + "/";
        Directory.CreateDirectory(options.ClientDir);
        string versionFile = Path.Combine(options.ClientDir, options.VersionFileName);

        string indexJson = await _http.GetStringAsync(baseUrl + "patch-index.json", ct).ConfigureAwait(false);
        PatchIndex index = JsonSerializer.Deserialize(indexJson, PatchJsonContext.Default.PatchIndex)
            ?? throw new InvalidDataException("patch-index.json was empty or invalid.");

        // Full repair: pull the whole client from /download first (HttpClient
        // follows the 302 if the server redirects), then fall through to the
        // master re-apply so it ends up current regardless of /download's age.
        if (options.Repair == RepairMode.Full)
        {
            Report(progress, "download", 0, 0, "Downloading the full client from /download...");
            await DownloadFullClientAsync(baseUrl, options.ClientDir, ct).ConfigureAwait(false);
        }

        // Light/Full repair: force-reapply the master + any newer incrementals over
        // the client, regardless of its recorded version (fixes a half-applied patch).
        if (options.Repair is RepairMode.Light or RepairMode.Full)
        {
            await ReapplyAsync(baseUrl, index, options.ClientDir, progress, ct).ConfigureAwait(false);
            WriteVersion(versionFile, index.LatestVersion);
            return new PatchResult(PatchOutcome.Updated, -1, index.LatestVersion,
                $"Repaired to version {index.LatestVersion}.", SelfUpdated: _selfUpdated);
        }

        // Normal update.
        int current = ReadVersion(versionFile);
        Report(progress, "check", 0, 0, $"Current version: {current}");
        int minVer = index.MinIncrementalVersion;

        // Too far behind for the kept incrementals -> catch up via the master.
        if (index.MasterPatch is { } master && current < minVer - 1)
        {
            Report(progress, "master", 0, master.SizeBytes,
                $"Catching up via master v{master.Version} ({master.FileCount} files).");
            await DownloadVerifyExtractAsync(baseUrl, master, options.ClientDir, progress, ct).ConfigureAwait(false);
            WriteVersion(versionFile, master.Version);
            return new PatchResult(PatchOutcome.Updated, Math.Max(current, 0), master.Version,
                $"Caught up to version {master.Version}.", SelfUpdated: _selfUpdated);
        }

        if (current >= index.LatestVersion)
            return new PatchResult(PatchOutcome.UpToDate, current, current, "Client is up to date.");

        var pending = index.Patches.Where(p => p.Version > current).OrderBy(p => p.Version).ToList();
        for (int i = 0; i < pending.Count; i++)
        {
            PatchEntry patch = pending[i];
            Report(progress, "patch", i + 1, pending.Count,
                $"Applying patch v{patch.Version} ({patch.FileCount} files).");
            await DownloadVerifyExtractAsync(baseUrl, patch, options.ClientDir, progress, ct).ConfigureAwait(false);
            WriteVersion(versionFile, patch.Version);
        }

        return new PatchResult(PatchOutcome.Updated, current, index.LatestVersion,
            $"Updated to version {index.LatestVersion}.", SelfUpdated: _selfUpdated);
    }

    // Light/Full repair: re-apply the master (cumulative touched files) + any
    // incrementals newer than it, over the client dir.
    private async Task ReapplyAsync(
        string baseUrl, PatchIndex index, string clientDir, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        if (index.MasterPatch is not { } master)
            return; // only a seed so far -> the client IS the full client at v0; nothing to re-apply.

        Report(progress, "master", 0, master.SizeBytes,
            $"Re-applying master v{master.Version} ({master.FileCount} files).");
        await DownloadVerifyExtractAsync(baseUrl, master, clientDir, progress, ct).ConfigureAwait(false);

        foreach (PatchEntry patch in index.Patches.Where(p => p.Version > master.Version).OrderBy(p => p.Version))
        {
            Report(progress, "patch", patch.Version, 0, $"Applying patch v{patch.Version}.");
            await DownloadVerifyExtractAsync(baseUrl, patch, clientDir, progress, ct).ConfigureAwait(false);
        }
    }

    private async Task DownloadFullClientAsync(string baseUrl, string clientDir, CancellationToken ct)
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"fiesta-fullclient-{Guid.NewGuid():N}.zip");
        try
        {
            using (var resp = await _http.GetAsync(baseUrl + "download", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = File.Create(tmp);
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            }
            ExtractOver(tmp, clientDir);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    private async Task DownloadVerifyExtractAsync(
        string baseUrl, PatchEntry patch, string clientDir, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        string url = patch.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                  || patch.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? patch.Url : baseUrl + patch.Url;

        string tmp = Path.Combine(Path.GetTempPath(), $"fiesta-patch-{Guid.NewGuid():N}.zip");
        try
        {
            using (var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dst = File.Create(tmp);
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            }

            string actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(File.OpenRead(tmp), ct).ConfigureAwait(false));
            if (!string.IsNullOrEmpty(patch.Sha256)
                && !actual.Equals(patch.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"SHA-256 mismatch for v{patch.Version} (expected {patch.Sha256}, got {actual}).");
            }

            ExtractOver(tmp, clientDir);
            Report(progress, "extract", patch.Version, 0, $"Applied v{patch.Version}.");
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    // Extract a zip over the client dir, overwriting. If an entry targets the
    // running executable (the patcher updating itself), Windows won't let us
    // overwrite it in place -- rename the running exe aside to ".old", write the
    // new one, and flag _selfUpdated so the host can relaunch (and the next launch
    // can delete the ".old").
    private void ExtractOver(string zipPath, string clientDir)
    {
        string root = Path.GetFullPath(clientDir).TrimEnd(Path.DirectorySeparatorChar);
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
            string dest = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!dest.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                continue; // zip-slip guard
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

            if (_processPath != null
                && string.Equals(dest, _processPath, StringComparison.OrdinalIgnoreCase)
                && File.Exists(dest))
            {
                string old = dest + ".old";
                try { if (File.Exists(old)) File.Delete(old); }
                catch { old = dest + ".old." + Guid.NewGuid().ToString("N"); } // prior .old still locked
                File.Move(dest, old); // renaming a running exe is allowed on Windows
                _selfUpdated = true;
            }

            entry.ExtractToFile(dest, overwrite: true);
        }
    }

    private static int ReadVersion(string versionFile)
    {
        if (!File.Exists(versionFile)) return 0;
        return int.TryParse(File.ReadAllText(versionFile).Trim(), out int v) ? v : 0;
    }

    private static void WriteVersion(string versionFile, int version) =>
        File.WriteAllText(versionFile, version.ToString());

    private static void Report(IProgress<PatchProgress>? p, string phase, long cur, long total, string msg) =>
        p?.Report(new PatchProgress(phase, cur, total, msg));
}
