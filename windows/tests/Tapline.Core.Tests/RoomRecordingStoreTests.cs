using Tapline.Core;

namespace Tapline.Core.Tests;

public sealed class RoomRecordingStoreTests
{
    [Fact]
    public void ReopenedStereoRecordingRetainsSamplesAndSupportsRefitting()
    {
        var folder = Directory.CreateTempSubdirectory("tapline-room-");
        try
        {
            const int rate = 16000;
            var sweep = new SineSweep(rate, duration: 1, endFrequency: 7500);
            var raw = new float[sweep.Signal.Length + rate / 2];
            sweep.Signal.CopyTo(raw, 128);
            raw[256] += 0.05f;
            var impulse = RoomImpulse.Segment(sweep.ImpulseResponse(raw), rate, sweep.Signal.Length - 1)!;
            var grid = EqFitter.Grid.ToArray();
            var response = new FrequencyResponse(grid, ResponseCurve.ResponseDb(
                [new EqBand(FilterType.Peak, 100, 7, 2), new EqBand(FilterType.Peak, 1400, 9, 2)], grid, rate));
            var calibration = new FrequencyResponse([20, 20000], [0, 1]);
            var measurement = new RoomMeasurement
            {
                Speakers = RoomSpeakers.Stereo,
                Source = new("speaker", "Speakers", rate, "mic", 1, "mic.txt", calibration),
                Response = response, Left = response, Right = response, LeftImpulse = impulse,
                PeakDb = -15, SnrDb = 48, Position = 2, ArrivalDifference = 0.0002, Date = new DateTime(2026, 12, 4),
            };
            new RoomRecordingStore(folder.FullName).Save(measurement, raw, rate);

            var reopened = new RoomRecordingStore(folder.FullName);
            var result = reopened.Load();
            var saved = Assert.Single(result.Stereo);
            Assert.Equal(0, result.Unreadable);
            Assert.Equal(measurement.Id, saved.Id);
            Assert.Equal(measurement.Date, saved.Date);
            Assert.Equal(measurement.Source, saved.Source);
            Assert.Equal(measurement.Position, saved.Position);
            Assert.Equal(measurement.ArrivalDifference, saved.ArrivalDifference);
            Assert.Equal(measurement.LeftImpulse.Samples, saved.LeftImpulse!.Samples);
            Assert.Equal(measurement.Response, saved.Response);
            var wav = WavFile.Parse(File.ReadAllBytes(reopened.RecordingPath(saved.Id)));
            Assert.Equal(rate, wav.SampleRate);
            Assert.Equal(raw, Assert.Single(wav.Channels));

            var average = RoomResponse.Average([saved.Response])!;
            var low = EqFitter.Fit(average, RoomResponse.FlatTarget(), new EqFitter.Options { CorrectOnlyBelow = 300 });
            var wide = EqFitter.Fit(average, RoomResponse.FlatTarget(), new EqFitter.Options { CorrectOnlyBelow = 2000 });
            Assert.NotEmpty(low.Bands);
            Assert.Contains(wide.Bands, b => b.Frequency > 1000 && b.Gain < -1);
            Assert.DoesNotContain(low.Bands, b => b.Frequency > 1000);

            reopened.Delete(saved.Id);
            Assert.Empty(new RoomRecordingStore(folder.FullName).Load().Stereo);
            Assert.False(File.Exists(reopened.RecordingPath(saved.Id)));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void SurroundHistoryRestoresTheLayoutAndSkipsIncompleteEntries()
    {
        var folder = Directory.CreateTempSubdirectory("tapline-room-");
        try
        {
            var store = new RoomRecordingStore(folder.FullName);
            var layout = SpeakerLayout.FromChannelMask(0x3f, 6);
            var response = new FrequencyResponse([20, 1000, 20000], [-3, 0, -8]);
            var run = new RoomSpeakerRun
            {
                Layout = layout, PeakDb = -18, Position = 0,
                Source = new("receiver", "Receiver", 48000, "mic", 0, null, null),
                Speakers = [new MeasuredSpeaker(0, SpeakerPosition.FrontLeft, response, 0.001, false, 40)],
            };
            store.Save(run, [0, 0.2f, -0.2f], 44100);
            Directory.CreateDirectory(Path.Combine(folder.FullName, Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(Path.Combine(folder.FullName, ".staging-interrupted"));
            var loaded = store.Load();
            var saved = Assert.Single(loaded.Surround);
            Assert.Equal(run.Id, saved.Id);
            Assert.Equal(run.Layout, saved.Layout);
            Assert.Equal(run.Source, saved.Source);
            Assert.Equal(run.Speakers, saved.Speakers);
            Assert.Equal(1, loaded.Unreadable);
            Assert.Equal(44100, WavFile.Parse(File.ReadAllBytes(store.RecordingPath(saved.Id))).SampleRate);
        }
        finally { folder.Delete(recursive: true); }
    }
}
