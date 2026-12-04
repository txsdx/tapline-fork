using System.IO.Compression;
using System.Text.Json;

namespace Tapline.Core;

/// <summary>Stores each completed sweep as a float WAV and a versioned analysis beside it.</summary>
public sealed class RoomRecordingStore(string folder)
{
    private sealed record Entry(int Version, RoomMeasurement? Stereo, RoomSpeakerRun? Surround);
    public sealed record History(IReadOnlyList<RoomMeasurement> Stereo, IReadOnlyList<RoomSpeakerRun> Surround,
                                 int Unreadable);
    private const string AnalysisFile = "analysis.json.gz";
    private const string RecordingFile = "recording.wav";

    public void Save(RoomMeasurement measurement, float[] samples, int rate) =>
        Save(measurement.Id, new Entry(1, measurement, null), samples, rate);

    public void Save(RoomSpeakerRun measurement, float[] samples, int rate) =>
        Save(measurement.Id, new Entry(1, null, measurement), samples, rate);

    private void Save(Guid id, Entry entry, float[] samples, int rate)
    {
        if (samples.Length == 0 || rate <= 0) throw new ArgumentException("Expected recorded samples and a sample rate.");
        Directory.CreateDirectory(folder);
        string staging = Path.Combine(folder, $".staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            File.WriteAllBytes(Path.Combine(staging, RecordingFile), new WavFile(rate, [samples]).Encode());
            using (var file = File.Create(Path.Combine(staging, AnalysisFile)))
            using (var compressed = new GZipStream(file, CompressionLevel.Fastest))
                JsonSerializer.Serialize(compressed, entry, TaplineJson.Options);
            Directory.Move(staging, RunFolder(id));
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    public History Load()
    {
        if (!Directory.Exists(folder)) return new History([], [], 0);
        var stereo = new List<RoomMeasurement>();
        var surround = new List<RoomSpeakerRun>();
        int unreadable = 0;
        foreach (var run in Directory.EnumerateDirectories(folder))
        {
            if (!Guid.TryParseExact(Path.GetFileName(run), "N", out var id)) continue;
            try
            {
                if (!File.Exists(Path.Combine(run, RecordingFile))) throw new IOException("Missing recording.");
                using var file = File.OpenRead(Path.Combine(run, AnalysisFile));
                using var compressed = new GZipStream(file, CompressionMode.Decompress);
                switch (JsonSerializer.Deserialize<Entry>(compressed, TaplineJson.Options))
                {
                    case { Version: 1, Stereo: { Source: not null } m, Surround: null } when m.Id == id &&
                        Valid(m.Response) && (m.Left == null || Valid(m.Left)) && (m.Right == null || Valid(m.Right)):
                        stereo.Add(m);
                        break;
                    case { Version: 1, Surround: { Source: not null } m, Stereo: null } when m.Id == id &&
                        m.Layout != null && m.Speakers is { Count: > 0 } &&
                        m.Speakers.All(s => s != null && s.Channel >= 0 && s.Channel < m.Layout.ChannelCount && Valid(s.Response)):
                        surround.Add(m);
                        break;
                    default:
                        unreadable++;
                        break;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                unreadable++;
            }
        }
        return new History(stereo.OrderBy(m => m.Date).ToArray(), surround.OrderBy(m => m.Date).ToArray(), unreadable);
    }

    public string RecordingPath(Guid id) => Path.Combine(RunFolder(id), RecordingFile);

    public void Delete(Guid id)
    {
        string run = RunFolder(id);
        if (Directory.Exists(run)) Directory.Delete(run, recursive: true);
    }

    private string RunFolder(Guid id) => Path.Combine(folder, id.ToString("N"));

    private static bool Valid(FrequencyResponse? response) =>
        response is { Frequencies.Length: > 0, Levels: not null } &&
        response.Frequencies.Length == response.Levels.Length;
}
