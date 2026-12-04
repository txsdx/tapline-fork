using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Tapline.Core;
using Tapline.Infrastructure;

namespace Tapline.Model;

/// <summary>The folder is a second copy of the user presets. Reads and writes stay off the UI thread.</summary>
sealed class PresetFolder
{
    private readonly PersistedState state;
    private readonly DispatcherTimer timer;
    private readonly Action changed;
    private readonly Action save;
    private bool stopped;

    public PresetFolder(PersistedState state, Dispatcher dispatcher, Action changed, Action save)
    {
        this.state = state;
        this.changed = changed;
        this.save = save;
        timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(12) };
        timer.Tick += (_, _) => _ = Sync();
    }

    public string? PathName => state.PresetFolderPath;
    public bool Enabled => state.PresetFolderEnabled;
    public bool Busy { get; private set; }
    public string? Status { get; private set; }

    public void Start()
    {
        if (!Enabled || Snapshot.IsActive) return;
        timer.Start();
        _ = Sync();
    }

    public void Set(string? folder, bool enabled)
    {
        if (Busy || enabled && string.IsNullOrEmpty(folder)) return;
        if (!string.Equals(folder, PathName, StringComparison.OrdinalIgnoreCase))
        {
            state.PresetFolderPath = folder;
            state.PresetFolderBase.Clear();
            state.PresetFolderModified.Clear();
        }
        state.PresetFolderEnabled = enabled;
        Status = null;
        save();
        changed();
        if (enabled) Start();
        else timer.Stop();
    }

    public void LocalChanged(Guid id)
    {
        if (!Enabled) return;
        state.PresetFolderModified[id] = DateTimeOffset.UtcNow;
        // Restart the poll timer with a short delay after local edits.
        timer.Stop();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Start();
    }

    public void DetachForReset()
    {
        timer.Stop();
        state.PresetFolderEnabled = false;
        state.PresetFolderBase.Clear();
        state.PresetFolderModified.Clear();
        Status = null;
    }

    public void Stop()
    {
        stopped = true;
        timer.Stop();
    }

    public async Task Sync()
    {
        if (stopped || Busy || !Enabled || Snapshot.IsActive || PathName is not { } folder) return;
        timer.Interval = TimeSpan.FromSeconds(12);
        if (StateStore.HasUnreadablePresets)
        {
            Status = L.T("Preset sync is waiting because some local presets could not be read.");
            changed();
            return;
        }
        Busy = true;
        changed();
        var old = state.UserPresets.Select(p => p.Clone()).ToList();
        var baseline = new Dictionary<Guid, EqPreset>(state.PresetFolderBase);
        var stamps = new Dictionary<Guid, DateTimeOffset>(state.PresetFolderModified);
        try
        {
            var plan = await Task.Run(() => PresetFolderSync.SyncDirectory(folder, old, baseline, stamps));
            if (stopped || !Enabled || PathName != folder) return;
            var pending = state.UserPresets.DistinctBy(p => p.Id).ToDictionary(p => p.Id);
            var prior = old.DistinctBy(p => p.Id).ToDictionary(p => p.Id);
            var next = plan.Local.ToDictionary(p => p.Id,
                p => pending.GetValueOrDefault(p.Id) is { } live && live.Equals(p) ? live : p);
            // Replay edits made while the folder was being read or written.
            foreach (var id in prior.Keys.Concat(pending.Keys).Distinct())
            {
                var current = pending.GetValueOrDefault(id);
                if (Equals(current, prior.GetValueOrDefault(id))) continue;
                if (current == null) next.Remove(id);
                else next[id] = current;
            }
            bool localChanged = !state.UserPresets.SequenceEqual(next.Values);
            bool baselineChanged = !state.PresetFolderBase.Values.SequenceEqual(plan.Local);
            if (baselineChanged) state.PresetFolderBase = plan.Local.ToDictionary(p => p.Id, p => p.Clone());
            if (localChanged) state.UserPresets = next.Values.ToList();
            foreach (var id in state.PresetFolderModified.Keys.ToArray())
                if (!next.ContainsKey(id) && !state.PresetFolderBase.ContainsKey(id)) state.PresetFolderModified.Remove(id);
            if (localChanged || baselineChanged) save();
            int copies = next.Values.Count(p => p.Name.EndsWith(" (conflict)", StringComparison.Ordinal));
            Status = copies > 0 ? L.F("Synced %d presets. Kept %d conflict copies.", next.Count, copies)
                : L.F("Synced %d presets.", next.Count);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or JsonException or ArgumentException)
        {
            Status = L.F("Preset folder: %@", e.Message);
        }
        finally
        {
            Busy = false;
            if (!stopped) changed();
        }
    }
}
