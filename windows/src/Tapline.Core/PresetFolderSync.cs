namespace Tapline.Core;

/// <summary>The file envelope shared with Tapline on macOS.</summary>
public sealed record PresetFile(string Format, int Version, string Modified, EqPreset Preset)
{
    public const string FormatName = "tapline-preset";
}

public static partial class PresetFolderSync
{
    public sealed record Remote(string Name, EqPreset Preset, DateTimeOffset Modified);
    public sealed record Plan(List<EqPreset> Local, List<(EqPreset Preset, DateTimeOffset Modified)> Write,
                              List<string> Archive, int Conflicts);

    /// <summary>Three-way merge against the last common version. Keep a copy of the losing edit
    /// when both sides changed. An empty folder may be an unmounted sync drive.</summary>
    public static Plan Merge(IReadOnlyList<EqPreset> local, IReadOnlyList<Remote> remote,
                             IReadOnlyDictionary<Guid, EqPreset> previous, IReadOnlyDictionary<Guid, DateTimeOffset> changed,
                             DateTimeOffset now)
    {
        var plan = new Plan([], [], [], 0);
        var byId = local.Where(p => !p.IsBuiltIn).DistinctBy(p => p.Id).ToDictionary(p => p.Id);
        var groups = remote.GroupBy(r => r.Preset.Id).ToDictionary(g => g.Key,
            g => g.OrderByDescending(r => r.Modified).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToArray());
        int conflicts = 0;

        void Keep(EqPreset preset, DateTimeOffset modified, bool write)
        {
            plan.Local.Add(preset);
            if (write) plan.Write.Add((preset, modified));
        }

        void Conflict(EqPreset preset, DateTimeOffset modified)
        {
            var copy = preset.Clone();
            copy.Id = Guid.NewGuid();
            copy.Name += " (conflict)";
            Keep(copy, modified, write: true);
            conflicts++;
        }

        foreach (var id in byId.Keys.Concat(groups.Keys).Distinct())
        {
            byId.TryGetValue(id, out var here);
            previous.TryGetValue(id, out var baseline);
            var files = groups.GetValueOrDefault(id) ?? [];
            var there = files.FirstOrDefault();
            DateTimeOffset stamp = changed.GetValueOrDefault(id, now);
            if (there == null)
            {
                if (here != null && (remote.Count == 0 || baseline == null || !here.Equals(baseline)))
                    Keep(here, stamp, write: true);
                continue;
            }

            foreach (var duplicate in files.Skip(1))
            {
                if (!duplicate.Preset.Equals(there.Preset) && !duplicate.Preset.Equals(here))
                    Conflict(duplicate.Preset, duplicate.Modified);
                plan.Archive.Add(duplicate.Name);
            }
            if (here == null)
            {
                if (!there.Preset.Equals(baseline)) Keep(there.Preset, there.Modified, write: false);
                else plan.Archive.Add(there.Name);
            }
            else if (here.Equals(there.Preset) || here.Equals(baseline))
            {
                Keep(there.Preset, there.Modified, write: false);
            }
            else if (there.Preset.Equals(baseline) || stamp > there.Modified)
            {
                if (!there.Preset.Equals(baseline)) Conflict(there.Preset, there.Modified);
                Keep(here, stamp, write: true);
                plan.Archive.Add(there.Name);
            }
            else
            {
                Keep(there.Preset, there.Modified, write: false);
                Conflict(here, stamp);
            }
        }
        return plan with { Conflicts = conflicts };
    }
}
