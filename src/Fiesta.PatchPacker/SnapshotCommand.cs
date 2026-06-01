using System.IO.Compression;
using System.Text.Json;

namespace Fiesta.PatchPacker;

/// <summary>
/// Reconstructs a complete, fully-patched client on disk by overlaying every
/// patch on top of a base client. The consumer counterpart to the packer (and
/// the offline twin of the player-side patcher): useful for distributing a fresh
/// full client or re-seeding a baseline after many incremental patches.
/// Operates purely on directories + the patch-index — no project concepts.
/// </summary>
public static class SnapshotCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>
    /// Build a snapshot at <paramref name="outputDir"/> by:
    /// 1. Copying all files from <paramref name="basePath"/> (the base/vanilla client).
    /// 2. Applying every patch in <paramref name="patchesDir"/>/patch-index.json in version order.
    /// </summary>
    public static async Task<SnapshotResult> ExecuteAsync(
        string basePath, string patchesDir, string outputDir)
    {
        // Step 1: Copy all base files → output
        int sourceFiles = 0;
        if (Directory.Exists(basePath))
        {
            foreach (var file in Directory.EnumerateFiles(basePath, "*", SearchOption.AllDirectories))
            {
                var relPath = Path.GetRelativePath(basePath, file);
                var dest = Path.Combine(outputDir, relPath);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, overwrite: true);
                sourceFiles++;
            }
        }

        // Step 2: Load patch-index.json
        var indexPath = Path.Combine(patchesDir, "patch-index.json");
        if (!File.Exists(indexPath))
            return new SnapshotResult(sourceFiles, 0, 0, LatestVersion: 0, MissingPatches: 0);

        var index = JsonSerializer.Deserialize<PatchIndex>(
            await File.ReadAllTextAsync(indexPath), JsonOptions) ?? new PatchIndex();

        if (index.Patches.Count == 0)
            return new SnapshotResult(sourceFiles, 0, 0, LatestVersion: 0, MissingPatches: 0);

        // Step 3: Apply patches in ascending version order
        int appliedPatches = 0;
        int patchedFiles = 0;
        int missingPatches = 0;

        foreach (var patch in index.Patches.OrderBy(p => p.Version))
        {
            var zipPath = Path.Combine(patchesDir, "patches", $"patch-v{patch.Version}.zip");
            if (!File.Exists(zipPath))
            {
                missingPatches++;
                continue;
            }

            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                // Skip directory entries (name is empty when FullName ends with /)
                if (string.IsNullOrEmpty(entry.Name)) continue;

                var dest = Path.Combine(outputDir,
                    entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: true);
                patchedFiles++;
            }

            appliedPatches++;
        }

        return new SnapshotResult(sourceFiles, appliedPatches, patchedFiles,
            index.LatestVersion, missingPatches);
    }
}

public sealed record SnapshotResult(
    int SourceFiles,
    int AppliedPatches,
    int PatchedFiles,
    int LatestVersion,
    int MissingPatches);
