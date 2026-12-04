using System.Text.Json;
using Tapline.Core;

namespace Tapline.Core.Tests;

public class WindowsPortTests
{
    [Theory]
    [InlineData(8000)]
    [InlineData(16000)]
    [InlineData(24000)]
    [InlineData(32000)]
    public void SpectrumStopsAtNyquistAndRecoversWhenRateRises(int rate)
    {
        var analyzer = new SpectrumAnalyzer(2048, 320);
        float[] sine = Enumerable.Range(0, analyzer.FftSize).Select(i => 0.25f * MathF.Sin(2000 * MathF.PI * i / rate)).ToArray();
        var spectrum = analyzer.Process(sine, rate);
        for (int i = 0; i < spectrum.Length; i++)
        {
            if (analyzer.DisplayFrequencies[i] >= rate / 2.0) Assert.Equal(float.NegativeInfinity, spectrum[i]);
            else Assert.True(float.IsFinite(spectrum[i]));
        }
        Assert.All(analyzer.Process(sine, 48000), value => Assert.True(float.IsFinite(value)));
    }

    [Fact]
    public void LoudnessFollowsEndpointDbAndReservesApoHeadroom()
    {
        var fx = new EffectsSettings { LoudnessEnabled = true };
        var state = new DspSettings(eqEnabled: false, effects: fx);
        var full = new ApoConfig.Device("output", "Headphones", 2, 48000, state, EndpointAttenuationDb: 0);
        Assert.DoesNotContain("Loudness compensation", ApoConfig.Build(true, [full]));
        var quiet = full with { EndpointAttenuationDb = -20 };
        var text = ApoConfig.Build(true, [quiet]);
        var settings = LoudnessCompensation.Fit(60, 80);
        Assert.InRange(settings.BassDb, 3, 12);
        Assert.InRange(settings.TrebleDb, 0, 6);
        Assert.Contains("ON LSC", text);
        var preamp = ParametricEqFormat.Parse(text).PreampDb;
        Assert.NotNull(preamp);
        var response = ResponseCurve.ResponseDb(settings.BandsAt(48000), ResponseCurve.LogFrequencies(500), 48000);
        Assert.True(response.Max() + preamp.Value <= 0.01);
        Assert.DoesNotContain("ON HSC", ApoConfig.Build(true, [quiet with { SampleRate = 16000 }]));
        Assert.Equal(60, LoudnessCompensation.ListeningPhon(fx, -20));
        Assert.Equal(60, LoudnessCompensation.ListeningPhon(fx with { LoudnessLevelSource = LoudnessLevelSource.Manual }, 0));
        Assert.DoesNotContain("Loudness compensation", ApoConfig.Build(false, [quiet]));
    }

    private static FrequencyResponse BoomyRoom(double offset)
    {
        var grid = EqFitter.Grid;
        var response = ResponseCurve.ResponseDb(
            [new(FilterType.LowShelf, 90, 6, 0.7), new(FilterType.Peak, 48 + offset, 6, 6),
             new(FilterType.Peak, 75, 5, 5), new(FilterType.Peak, 140 + offset, 5, 6)], grid, 48000);
        return new FrequencyResponse(grid.ToArray(), response.Select(db => db + 80).ToArray());
    }

    [Fact]
    public void Adi2SharesBassShelfAndVerifiesExportedPrediction()
    {
        var options = Adi2Preset.FitOptions(new EqFitter.Options
        {
            CorrectOnlyBelow = 500, MaxBoostDb = 3, MaxQ = 10, LowSmoothingOctaves = 1.0 / 12,
        });
        var room = BoomyRoom(0);
        var target = RoomResponse.FlatTarget();
        var combined = EqFitter.Fit(room, target, options);
        var bass = Assert.Single(combined.Bands, b => b.Type != FilterType.Peak);
        Assert.Equal(FilterType.LowShelf, bass.Type);
        Assert.True(bass.Gain < -1);
        var channels = options with { ShelfSlots = default, FixedShelves = [bass] };
        var left = EqFitter.Fit(room, target, channels);
        var right = EqFitter.Fit(BoomyRoom(8), target, channels);
        Assert.Equal(bass, Assert.Single(left.Bands, b => b.Type != FilterType.Peak));
        Assert.Equal(bass, Assert.Single(right.Bands, b => b.Type != FilterType.Peak));
        var exported = Adi2Preset.Export(left.Bands, "Room", right.Bands);
        var parsed = Adi2Preset.Parse(exported);
        Assert.Single(parsed.Bands, b => b.Type == FilterType.LowShelf);
        var reference = new RoomReference(DateTimeOffset.UnixEpoch, combined.Frequencies, 500,
            RoomReference.Curves.FromFit(combined), RoomReference.Curves.FromFit(left), RoomReference.Curves.FromFit(right));
        reference = JsonSerializer.Deserialize<RoomReference>(JsonSerializer.Serialize(reference, TaplineJson.Options), TaplineJson.Options)!;
        var response = ResponseCurve.ResponseDb(parsed.Bands, EqFitter.Grid, 48000, EqChannels.Left);
        var corrected = new FrequencyResponse(room.Frequencies, room.Levels.Zip(response, (a, b) => a + b + 14).ToArray());
        Assert.InRange(reference.Compare(corrected, EqChannels.Left)!.DifferenceDb, 0, 0.03);
        Assert.True(reference.Compare(room, EqChannels.Left)!.DifferenceDb > 1.5);
    }

    [Fact]
    public void RoomAnalysisFindsReflectionBassModeAndReverberation()
    {
        const int rate = 24000, peak = rate / 10;
        var random = new Random(12);
        var samples = new float[(int)(1.3 * rate)];
        samples[peak] = 1;
        for (int i = peak + 1; i < samples.Length; i++)
        {
            double time = (i - peak) / (double)rate;
            samples[i] = (float)(0.025 * (2 * random.NextDouble() - 1) * Math.Pow(10, -3 * time / 0.30)
                + 0.025 * Math.Sin(2 * Math.PI * 47 * time) * Math.Pow(10, -3 * time / 0.65));
        }
        samples[peak + (int)(0.004 * rate)] += 0.55f;
        var room = new RoomImpulse(samples, rate, -0.1);
        var reflection = Assert.Single(EarlyReflections.Analyze(room), r => r.IsStrong);
        Assert.InRange(reflection.DelaySeconds, 0.0038, 0.0042);
        var decay = Assert.IsType<RoomDecay>(RoomDecay.Analyze(room));
        Assert.InRange(decay.TypicalRt60!.Value, 0.2, 0.4);
        Assert.Contains(decay.Modes, m => Math.Abs(m.Frequency - 47) < 3 && m.DecaySeconds > 0.45);
        Assert.Equal(decay.Bass.Seconds.Length, decay.Bass.LevelsDb.Length);
    }

    [Fact]
    public void SubwooferFitDetectsCancellationAndProposesImprovement()
    {
        const int rate = 8000;
        const int n = 9600;
        float[] Capture(bool sub)
        {
            var raw = new float[n];
            int delay = sub ? 840 : 800;
            double decay = Math.Exp(-2 * Math.PI * 85 / rate);
            for (int i = delay; i < raw.Length; i++)
            {
                // Complementary first-order filters with a realistic overlap near the crossover.
                double low = (1 - decay) * Math.Pow(decay, i - delay);
                raw[i] = (float)(sub ? low : (i == delay ? 1 : 0) - low);
            }
            return raw;
        }
        var sub = Capture(true);
        var mains = Capture(false);
        var together = sub.Zip(mains, (s, m) => s + m).ToArray();
        var result = Assert.IsType<SubwooferIntegration>(SubwooferIntegration.Analyze(
            new RoomImpulse(sub, rate, -0.1), new RoomImpulse(mains, rate, -0.1), new RoomImpulse(together, rate, -0.1)));
        Assert.InRange(result.CrossoverHz, 75, 95);
        Assert.NotNull(result.SubLagSeconds);
        Assert.NotNull(result.Suggestion);
        Assert.True(result.Suggestion.LossDb + 1 < result.LossDb);
    }

    [Fact]
    public void PresetSyncKeepsBothEditsAndPropagatesAnUnchangedDeletion()
    {
        var baseline = new EqPreset("Warm", []);
        var local = baseline.Clone();
        local.Name = "Warm local";
        var remote = baseline.Clone();
        remote.Name = "Warm remote";
        var now = DateTimeOffset.UnixEpoch.AddDays(1);
        var previous = new Dictionary<Guid, EqPreset> { [baseline.Id] = baseline };
        var plan = PresetFolderSync.Merge([local], [new("Warm remote.json", remote, now)], previous,
            new Dictionary<Guid, DateTimeOffset> { [local.Id] = now.AddHours(-1) }, now);
        Assert.Equal(1, plan.Conflicts);
        Assert.Contains(plan.Local, p => p.Equals(remote));
        Assert.Contains(plan.Write, w => w.Preset.Name == "Warm local (conflict)" && w.Preset.Id != local.Id);
        var deletion = PresetFolderSync.Merge([], [new("Warm.json", baseline, now)], previous,
            new Dictionary<Guid, DateTimeOffset>(), now);
        Assert.Empty(deletion.Local);
        Assert.Equal("Warm.json", Assert.Single(deletion.Archive));
        var unmounted = PresetFolderSync.Merge([local], [], previous, new Dictionary<Guid, DateTimeOffset>(), now);
        Assert.Equal(local, Assert.Single(unmounted.Local));
    }

    [Fact]
    public void PresetDirectoryRoundTripsSwiftEnvelopeAndArchivesPreviousFile()
    {
        var folder = Directory.CreateTempSubdirectory("tapline-presets-");
        try
        {
            var preset = new EqPreset("CON", [new(FilterType.Peak, 500, -3)])
            {
                Effects = new EffectsSettings { LoudnessEnabled = true, LoudnessLevelSource = LoudnessLevelSource.Manual },
            };
            string original = Path.Combine(folder.FullName, "Preset CON.json");
            PresetFolderSync.SyncDirectory(folder.FullName, [preset], new Dictionary<Guid, EqPreset>(),
                new Dictionary<Guid, DateTimeOffset>());
            Assert.True(File.Exists(original));
            using (var file = JsonDocument.Parse(File.ReadAllText(original)))
            {
                var root = file.RootElement;
                Assert.Equal("tapline-preset", root.GetProperty("format").GetString());
                Assert.Equal(1, root.GetProperty("version").GetInt32());
                Assert.EndsWith("Z", root.GetProperty("modified").GetString());
                Assert.Equal("manual", root.GetProperty("preset").GetProperty("effects").GetProperty("loudnessLevelSource").GetString());
            }
            var initial = PresetFolderSync.SyncDirectory(folder.FullName, [], new Dictionary<Guid, EqPreset>(),
                new Dictionary<Guid, DateTimeOffset>());
            Assert.Equal(preset, Assert.Single(initial.Local));
            Assert.Empty(initial.Write);

            var local = Assert.Single(initial.Local).Clone();
            local.Name = "名/字";
            var baseline = initial.Local.ToDictionary(p => p.Id);
            var stamps = new Dictionary<Guid, DateTimeOffset> { [local.Id] = DateTimeOffset.UtcNow };
            PresetFolderSync.SyncDirectory(folder.FullName, [local], baseline, stamps);
            Assert.False(File.Exists(original));
            Assert.Single(Directory.GetFiles(Path.Combine(folder.FullName, ".tapline-removed"), "*.json"));
            Assert.Equal(local, Assert.Single(PresetFolderSync.SyncDirectory(folder.FullName, [local], baseline, stamps).Local));

            // An unreadable sync placeholder must never make a local deletion remove its counterpart.
            var current = Assert.Single(Directory.GetFiles(folder.FullName, "*.json"));
            File.WriteAllText(Path.Combine(folder.FullName, "Newer.json"), "{");
            Assert.Throws<IOException>(() => PresetFolderSync.SyncDirectory(folder.FullName, [],
                new Dictionary<Guid, EqPreset> { [local.Id] = local }, stamps));
            Assert.True(File.Exists(current));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(FilterPhase.Minimum)]
    [InlineData(FilterPhase.Linear)]
    public void AbxMatchesAConstantGainWithAlignment(FilterPhase phase)
    {
        const int rate = 16000;
        float[] clip = Enumerable.Range(0, 2 * rate).Select(i => 0.33f * MathF.Sin(2 * MathF.PI * 1000 * (i / 2) / rate)).ToArray();
        var a = new DspSettings(eqEnabled: false);
        var b = new DspSettings(preampDb: 5, autoPreamp: false);
        var variants = AbxTest.Render(clip, rate, phase, a, b);
        Assert.Equal(variants.A.Length, clip.Length);
        Assert.InRange(variants.A.Zip(variants.B, (x, y) => Math.Abs(x - y)).Max(), 0, 1e-5);
        Assert.Equal(0.0107421875, AbxTest.ChanceAtLeast(9, 10), 12);
        var test = new AbxTest(5);
        while (!test.Finished) test.Answer(test.XIsB);
        Assert.Equal(5, test.Correct);
    }

    [Fact]
    public void HearingCompensationRespectsEarLevelAndIgnoresUnmeasuredTones()
    {
        const int rate = 48000;
        var test = new HearingTest(rate);
        while (!test.Finished)
        {
            var (side, frequency) = test.Current;
            if (frequency == 125)
            {
                test.Skip();
                continue;
            }
            double threshold = side == EqChannels.Right ? -48 : -64;
            Assert.InRange(test.LevelDb, HearingTest.MinimumDb, HearingTest.MaximumDb);
            test.Answer(test.LevelDb >= threshold);
        }
        var bands = test.Compensation(rate);
        Assert.NotEmpty(bands);
        Assert.All(bands, band => Assert.True(band.Channels == EqChannels.Right && band.Frequency != 125));
        Assert.InRange(ResponseCurve.MaxBoostDb(bands, rate), 0, 6.01);
    }
}
