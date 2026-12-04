using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Tapline.Core;

public static partial class PresetFolderSync
{
    /// <summary>Syncs one directory of preset files, retaining displaced files for recovery.</summary>
    public static Plan SyncDirectory(string folder, IReadOnlyList<EqPreset> local,
        IReadOnlyDictionary<Guid, EqPreset> baseline, IReadOnlyDictionary<Guid, DateTimeOffset> changed)
    {
        var remotes = new List<Remote>();
        var read = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(folder, "*.json", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(path);
            names.Add(name);
            if (new FileInfo(path).Length > 2 * 1024 * 1024) throw new IOException($"Preset file is too large: {name}");
            var bytes = File.ReadAllBytes(path);
            Remote? remote;
            try { remote = ReadPreset(name, bytes, File.GetLastWriteTimeUtc(path)); }
            catch (JsonException e) { throw new IOException($"Could not read {name}.", e); }
            if (remote == null) continue;
            read.Add(name, SHA256.HashData(bytes));
            remotes.Add(remote);
        }

        var plan = Merge(local, remotes, baseline, changed, DateTimeOffset.UtcNow);
        if (plan.Archive.Count > 0) Directory.CreateDirectory(Path.Combine(folder, ".tapline-removed"));
        foreach (var (preset, stamp) in plan.Write)
        {
            string name = UniqueName(preset.Name, names);
            var file = new PresetFile(PresetFile.FormatName, 1, stamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), preset);
            var temp = Path.Combine(folder, $".tapline-{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(file, TaplineJson.Options));
                File.Move(temp, Path.Combine(folder, name));
            }
            finally
            {
                File.Delete(temp);
            }
        }
        foreach (var name in plan.Archive)
        {
            var path = Path.Combine(folder, name);
            var archive = Path.Combine(folder, ".tapline-removed", $"{Guid.NewGuid():N}-{name}");
            if (!SHA256.HashData(File.ReadAllBytes(path)).AsSpan().SequenceEqual(read[name]))
                throw new IOException($"The folder changed while syncing {name}. Tapline will try again.");
            File.Move(path, archive);
        }
        return plan;
    }

    private static Remote? ReadPreset(string name, byte[] bytes, DateTimeOffset fileDate)
    {
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        EqPreset? preset;
        if (root.TryGetProperty("format", out var format))
        {
            if (format.ValueKind != JsonValueKind.String || format.GetString() != PresetFile.FormatName) return null;
            var file = root.Deserialize<PresetFile>(TaplineJson.Options);
            if (file is not { Version: 1 } || !DateTimeOffset.TryParse(file.Modified, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out fileDate)) throw new JsonException("Unsupported Tapline preset version or timestamp.");
            if (!root.TryGetProperty("preset", out var body) || !IsPreset(body)) throw new JsonException("Incomplete Tapline preset.");
            preset = file.Preset;
        }
        else
        {
            if (!IsPreset(root)) return null;
            preset = root.Deserialize<EqPreset>(TaplineJson.Options);
        }
        if (preset == null || preset.Id == Guid.Empty || string.IsNullOrWhiteSpace(preset.Name))
            throw new JsonException("Incomplete Tapline preset.");
        preset.IsBuiltIn = false;
        return new Remote(name, preset, fileDate);

        static bool IsPreset(JsonElement body) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty("id", out _) &&
            body.TryGetProperty("name", out _) && body.TryGetProperty("bands", out var bands) && bands.ValueKind == JsonValueKind.Array;
    }

    private static string UniqueName(string name, HashSet<string> names)
    {
        const string invalid = "/\\:*?\"<>|";
        string stem = string.Concat(name.EnumerateRunes().Take(100).Select(r => r.IsAscii && (char.IsControl((char)r.Value) ||
            invalid.Contains((char)r.Value)) ? "-" : r.ToString())).Trim(' ', '.');
        if (stem.Length == 0) stem = "Preset";
        var first = stem.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (first is "CON" or "PRN" or "AUX" or "NUL" || first.Length == 4 &&
            (first.StartsWith("COM", StringComparison.Ordinal) || first.StartsWith("LPT", StringComparison.Ordinal)) &&
            "123456789¹²³".Contains(first[3])) stem = "Preset " + stem;
        string candidate = stem + ".json";
        for (int number = 2; !names.Add(candidate); number++) candidate = $"{stem} {number}.json";
        return candidate;
    }
}
