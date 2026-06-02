using System.Text.Json.Serialization;

namespace Fiesta.PatchClient;

/// <summary>
/// The <c>patch-index.json</c> a patch server publishes. This is the wire
/// contract every client (this library, the C DLL, the .bat) reads. See the
/// "Patch protocol" section of the README for the full schema.
/// </summary>
public sealed class PatchIndex
{
    /// <summary>Highest patch version available.</summary>
    public int LatestVersion { get; set; }

    /// <summary>Incremental patches, ascending by <see cref="PatchEntry.Version"/>.</summary>
    public List<PatchEntry> Patches { get; set; } = [];

    /// <summary>Full snapshot zip; clients too far behind fall back to it. May be null.</summary>
    public PatchEntry? MasterPatch { get; set; }

    /// <summary>Lowest version still covered by incrementals; below it, use the master.</summary>
    public int MinIncrementalVersion { get; set; } = 1;
}

/// <summary>One downloadable patch (incremental or master).</summary>
public sealed class PatchEntry
{
    public int Version { get; set; }
    /// <summary>Relative to the patch base URL, or an absolute http(s) URL.</summary>
    public string Url { get; set; } = "";
    /// <summary>Lowercase hex SHA-256 of the zip; verified before applying.</summary>
    public string Sha256 { get; set; } = "";
    public int FileCount { get; set; }
    public long SizeBytes { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PatchIndex))]
internal sealed partial class PatchJsonContext : JsonSerializerContext;
