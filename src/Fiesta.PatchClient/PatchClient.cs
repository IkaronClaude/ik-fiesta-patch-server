using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Fiesta.PatchClient;

/// <summary>What to patch and where from.</summary>
public sealed record PatchClientOptions
{
    /// <summary>Patch server base URL, e.g. <c>https://patches.example.com/</c>.</summary>
    public required string BaseUrl { get; init; }

    /// <summary>Local client directory to bring up to date.</summary>
    public required string ClientDir { get; init; }

    /// <summary>Version-tracking file inside <see cref="ClientDir"/>.</summary>
    public string VersionFileName { get; init; } = ".fiesta-version";

    /// <summary>Force a full re-download from the master (repair), ignoring the current version.</summary>
    public bool Repair { get; init; }
}

public enum PatchOutcome { UpToDate, Updated, Failed }

/// <summary>Progress tick. <see cref="Total"/> is 0 when indeterminate.</summary>
public sealed record PatchProgress(string Phase, long Current, long Total, string Message);

public sealed record PatchResult(PatchOutcome Outcome, int FromVersion, int ToVersion, string Message);

/// <summary>
/// Applies published patches to a local client directory: reads the current
/// version, fetches <c>patch-index.json</c>, then either replays the missing
/// incrementals or falls back to the full master — each download SHA-256
/// verified before it's extracted. Mirrors the bundled patch.bat.
/// </summary>
public sealed class PatchClient
{
    private readonly HttpClient _http;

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
        string baseUrl = options.BaseUrl.TrimEnd('/') + "/";
        Directory.CreateDirectory(options.ClientDir);
        string versionFile = Path.Combine(options.ClientDir, options.VersionFileName);

        int current = options.Repair ? -1 : ReadVersion(versionFile);
        Report(progress, "check", 0, 0, $"Current version: {current}");

        string indexJson = await _http.GetStringAsync(baseUrl + "patch-index.json", ct).ConfigureAwait(false);
        PatchIndex index = JsonSerializer.Deserialize(indexJson, PatchJsonContext.Default.PatchIndex)
            ?? throw new InvalidDataException("patch-index.json was empty or invalid.");

        int minVer = index.MinIncrementalVersion;

        // Too far behind (or repair) -> full master.
        if (index.MasterPatch is { } master && current < minVer - 1)
        {
            Report(progress, "master", 0, master.SizeBytes,
                $"Downloading full client v{master.Version} ({master.FileCount} files).");
            await DownloadVerifyExtractAsync(baseUrl, master, options.ClientDir, progress, ct).ConfigureAwait(false);
            WriteVersion(versionFile, master.Version);
            return new PatchResult(PatchOutcome.Updated, Math.Max(current, 0), master.Version,
                $"Reinstalled full client at version {master.Version}.");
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
            $"Updated to version {index.LatestVersion}.");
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

            ZipFile.ExtractToDirectory(tmp, clientDir, overwriteFiles: true);
            Report(progress, "extract", patch.Version, 0, $"Applied v{patch.Version}.");
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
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
