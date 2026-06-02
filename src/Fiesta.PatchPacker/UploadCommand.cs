using System.Text.Json;

namespace Fiesta.PatchPacker;

/// <summary>
/// Publishes a `pack` output dir to a running Fiesta.PatchServer, uploading only
/// what changed: it GETs the server's current patch-index.json, diffs by SHA-256
/// against the local index, and PUTs just the new/changed zips — then the index
/// last (so a client polling mid-upload never sees an index pointing at a zip
/// that isn't there yet). New incrementals and the always-refreshed master get
/// pushed; unchanged older incrementals are skipped.
/// </summary>
public static class UploadCommand
{
    public static async Task<int> ExecuteAsync(string outDir, string server, string apiKey)
    {
        string indexPath = Path.Combine(outDir, "patch-index.json");
        string patchesDir = Path.Combine(outDir, "patches");
        if (!File.Exists(indexPath))
        {
            Console.Error.WriteLine($"No patch-index.json in {outDir} -- run `pack` first.");
            return 1;
        }

        string baseUrl = server.TrimEnd('/') + "/";
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };

        // Local index entries (zip name -> sha256), and the server's current set.
        var local = ReadEntries(await File.ReadAllTextAsync(indexPath));
        Dictionary<string, string> remote;
        try
        {
            using var resp = await http.GetAsync(baseUrl + "patch-index.json");
            remote = resp.IsSuccessStatusCode
                ? ReadEntries(await resp.Content.ReadAsStringAsync())
                : new(StringComparer.OrdinalIgnoreCase); // 404 = nothing published yet
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"Cannot reach {baseUrl}: {ex.Message}");
            return 1;
        }

        // Upload a zip only if the server lacks it or has a different SHA-256.
        var changed = local
            .Where(kv => !remote.TryGetValue(kv.Key, out string? s)
                         || !string.Equals(s, kv.Value, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key)
            .ToList();
        int skipped = local.Count - changed.Count;

        try
        {
            foreach (string name in changed)
            {
                string file = Path.Combine(patchesDir, name);
                if (!File.Exists(file))
                {
                    Console.Error.WriteLine($"  WARN: index references {name} but {file} is missing -- skipping.");
                    continue;
                }
                await PutAsync(http, baseUrl + "patches/" + name, file, apiKey);
            }
            // Index last.
            await PutAsync(http, baseUrl + "patch-index.json", indexPath, apiKey);
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"Upload failed: {ex.Message}");
            if (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                Console.Error.WriteLine("  (check --api-key matches the server's PATCH_API_KEY)");
            else if (ex.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
                Console.Error.WriteLine("  (the server has uploads disabled -- set PATCH_API_KEY on it)");
            return 1;
        }

        Console.WriteLine(
            $"Uploaded {changed.Count} changed zip(s) + patch-index.json to {baseUrl} "
            + $"({skipped} unchanged skipped).");
        return 0;
    }

    /// <summary>zip filename -> sha256, for every entry (patches[] + masterPatch) in an index.</summary>
    private static Dictionary<string, string> ReadEntries(string json)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.TryGetProperty("patches", out JsonElement patches) && patches.ValueKind == JsonValueKind.Array)
            foreach (JsonElement e in patches.EnumerateArray())
                Add(map, e);
        if (root.TryGetProperty("masterPatch", out JsonElement master) && master.ValueKind == JsonValueKind.Object)
            Add(map, master);
        return map;
    }

    private static void Add(Dictionary<string, string> map, JsonElement entry)
    {
        if (entry.TryGetProperty("url", out JsonElement url) && url.ValueKind == JsonValueKind.String
            && entry.TryGetProperty("sha256", out JsonElement sha) && sha.ValueKind == JsonValueKind.String)
        {
            // url may be relative ("patches/patch-v7.zip") or absolute -- key by file name.
            string name = Path.GetFileName(url.GetString()!.Replace('\\', '/'));
            if (!string.IsNullOrEmpty(name))
                map[name] = sha.GetString()!;
        }
    }

    private static async Task PutAsync(HttpClient http, string url, string file, string apiKey)
    {
        await using var stream = File.OpenRead(file);
        using var content = new StreamContent(stream);
        using var req = new HttpRequestMessage(HttpMethod.Put, url) { Content = content };
        req.Headers.Add("X-Api-Key", apiKey);
        using var resp = await http.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        Console.WriteLine($"  PUT {Path.GetFileName(file)} -> {url}  ({(int)resp.StatusCode})");
    }
}
