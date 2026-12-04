using System.IO;
using Tapline.Core;
using Tapline.Infrastructure;
using Tapline.UI;

namespace Tapline.Audio;

sealed partial class RoomAudio
{
    private static string HistoryFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tapline", "RoomMeasurements");

    private readonly RoomRecordingStore history = new(HistoryFolder);
    private bool historyLoadStarted;
    private bool deletingRecordings;
    public bool IsLoadingHistory { get; private set; } = !Snapshot.IsActive;
    public string? HistoryMessage { get; private set; }

    public async Task LoadHistory()
    {
        if (!IsLoadingHistory || historyLoadStarted) return;
        historyLoadStarted = true;
        try
        {
            var saved = await Task.Run(history.Load);
            measurements.AddRange(saved.Stereo);
            speakerRuns.AddRange(saved.Surround);
            if (saved.Unreadable > 0)
                HistoryMessage = L.F("Could not read %d saved room measurements.", saved.Unreadable);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            CrashLog.Write(e);
            HistoryMessage = L.T("Could not open the room recording history.");
        }
        finally
        {
            IsLoadingHistory = false;
            MeasurementsChanged();
        }
    }

    private RoomCaptureSource CaptureSource(AudioDevice output, AudioDevice input, int channel, double rate,
                                            FrequencyResponse? calibration) =>
        new(output.Id, output.Name, (int)rate, input.Id, Math.Clamp(channel, 0, Math.Max(0, input.Channels - 1)),
            calibration != null ? CalibrationName : null, calibration);

    private async Task SaveMeasurement(RoomMeasurement measurement, float[] recording, int rate)
    {
        await SaveRecording(store => store.Save(measurement, recording, rate));
        measurements.Add(measurement);
        MeasurementsChanged();
    }

    private async Task SaveRecording(Action<RoomRecordingStore> save)
    {
        if (Snapshot.IsActive) return;
        try
        {
            await Task.Run(() => save(history));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
            or ArgumentException)
        {
            CrashLog.Write(e);
            HistoryMessage = L.T("Could not save the room recording. This measurement is available for this session.");
        }
    }

    public Task Remove(Guid id) => DeleteRecordings([id]);
    public Task ClearMeasurements() => DeleteRecordings(Measurements.Select(m => m.Id).ToArray());
    public Task RemoveSpeakerRun(Guid id) => DeleteRecordings([id]);
    public Task ClearSpeakerRuns(SpeakerLayout layout) => DeleteRecordings(SpeakerRuns(layout).Select(m => m.Id).ToArray());

    private async Task DeleteRecordings(Guid[] ids)
    {
        if (IsBusy || ids.Length == 0) return;
        deletingRecordings = true;
        Changed?.Invoke();
        try
        {
            var deleted = await Task.Run(() =>
            {
                var completed = new HashSet<Guid>();
                foreach (Guid id in ids)
                {
                    try
                    {
                        if (!Snapshot.IsActive) history.Delete(id);
                        completed.Add(id);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        CrashLog.Write(e);
                    }
                }
                return completed;
            });
            measurements.RemoveAll(m => deleted.Contains(m.Id));
            speakerRuns.RemoveAll(m => deleted.Contains(m.Id));
            if (deleted.Count != ids.Length)
                HistoryMessage = L.T("Some room recordings could not be deleted.");
        }
        finally
        {
            deletingRecordings = false;
            MeasurementsChanged();
        }
    }

    public void OpenHistoryFolder()
    {
        if (Snapshot.IsActive) return;
        try
        {
            Directory.CreateDirectory(HistoryFolder);
            Ui.OpenUrl(HistoryFolder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            CrashLog.Write(e);
            HistoryMessage = L.T("Could not open the room recording history.");
            Changed?.Invoke();
        }
    }
}
