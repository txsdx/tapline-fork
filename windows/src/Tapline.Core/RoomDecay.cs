namespace Tapline.Core;

/// <summary>Cumulative bass decay and octave-band reverberation from a speaker impulse.</summary>
public sealed record RoomDecay(RoomDecay.Waterfall Bass, IReadOnlyList<RoomDecay.Mode> Modes, IReadOnlyList<RoomDecay.Band> Bands)
{
    public sealed record Waterfall(double[] Frequencies, double[] Seconds, double[][] LevelsDb);
    public sealed record Mode(double Frequency, double DecaySeconds);
    public sealed record Band(double Centre, double? T20, double? T30)
    {
        public double? Rt60 => T30 ?? T20;
    }
    private const double WindowSeconds = 0.2, Hop = 0.01;

    public double? TypicalRt60
    {
        get
        {
            var values = Bands.Where(b => b.Centre is >= 125 and <= 2000).Select(b => b.Rt60).OfType<double>().Order().ToArray();
            return values.Length == 0 ? null : (values[(values.Length - 1) / 2] + values[values.Length / 2]) / 2;
        }
    }

    public static RoomDecay? Analyze(RoomImpulse impulse)
    {
        double rate = impulse.SampleRate;
        if (rate <= 1000 || impulse.Samples.Length <= 0.3 * rate) return null;
        var samples = impulse.Samples.Select(x => (double)x).ToArray();
        int peak = impulse.PeakIndex;
        if (BassDecay(samples, peak, rate) is not { } bass) return null;
        double[] centres = [63, 125, 250, 500, 1000, 2000, 4000];
        var bands = centres.Where(f => f * Math.Sqrt(2) < rate * 0.45).Select(f => OctaveDecay(samples, peak, rate, f)).ToArray();
        return new RoomDecay(bass.Waterfall, bass.Modes, bands);
    }

    private static (Waterfall Waterfall, Mode[] Modes)? BassDecay(double[] samples, int peak, double rate)
    {
        var filtered = ImpulseAnalysis.BandPass(samples, rate, null, 400);
        int step = Math.Max(1, (int)(rate / 2400));
        double downRate = rate / step;
        int downPeak = peak / step;
        var down = Enumerable.Range(0, filtered.Length / step).Select(i => filtered[i * step]).ToArray();
        int length = (int)(downRate * WindowSeconds) / 2 * 2;
        double duration = Math.Min(0.8, (down.Length - downPeak - length / 2) / downRate);
        if (duration < 0.3 || length <= 16) return null;

        int fft = Fft.NextPowerOfTwo(length * 8);
        double binHz = downRate / fft;
        int count = Math.Min(fft / 2 + 1, (int)(330 / binHz) + 2);
        var window = Fft.HannWindow(length, normalized: false);
        var levels = new double[(int)(duration / Hop) + 1][];
        for (int i = 0; i < levels.Length; i++)
        {
            int start = downPeak + (int)Math.Round(i * Hop * downRate) - length / 2;
            var part = new double[length];
            for (int j = Math.Max(0, -start); j < length && start + j < down.Length; j++)
                part[j] = down[start + j] * window[j];
            var (re, im) = Fft.RealForward(part, fft);
            levels[i] = Enumerable.Range(0, count).Select(k => 10 * Math.Log10(re[k] * re[k] + im[k] * im[k] + 1e-30)).ToArray();
        }

        int Bin(double frequency) => Math.Clamp((int)Math.Round(frequency / binHz), 0, count - 1);
        int lo = Bin(20), hi = Bin(300);
        double peakDb = levels.Max(row => row[lo..(hi + 1)].Max());
        var grid = ImpulseAnalysis.LogGrid(20, 300, 24);
        var shown = Enumerable.Range(0, 1 + Math.Min(50, levels.Length - 1) / 5).Select(i => i * 5).ToArray();
        var waterfall = new Waterfall(grid, shown.Select(i => i * Hop).ToArray(),
            shown.Select(i => grid.Select(f => levels[i][Bin(f)] - peakDb).ToArray()).ToArray());

        var ringing = levels[10];
        double top = ringing[lo..(hi + 1)].Max();
        var modes = new List<Mode>();
        for (int k = lo; k <= hi; k++)
        {
            double frequency = k * binHz;
            if (frequency is < 20 or > 300 || ringing[k] < top - 25) continue;
            int left = Bin(frequency / Math.Pow(2, 1.0 / 12)), right = Bin(frequency * Math.Pow(2, 1.0 / 12));
            if (Enumerable.Range(left, right - left + 1).Any(i => i != k && ringing[i] >= ringing[k])) continue;
            int wideLeft = Bin(frequency / Math.Pow(2, 1.0 / 6)), wideRight = Bin(frequency * Math.Pow(2, 1.0 / 6));
            if (ringing[k] - ringing[wideLeft..(wideRight + 1)].Min() < 3) continue;
            var trace = levels.Select(row => row[k]).ToArray();
            int first = 10 + Enumerable.Range(0, 16).MaxBy(i => trace[i]);
            var tail = trace.TakeLast(Math.Max(3, trace.Length / 5)).Order().ToArray();
            double stop = Math.Max(trace[first] - 30, tail[tail.Length / 2] + 6);
            int last = first;
            while (last + 1 < trace.Length && trace[last + 1] > stop) last++;
            if (last - first < 4) continue;
            double slope = ImpulseAnalysis.Slope(Enumerable.Range(first, last - first + 1).Select(i => (i * Hop, trace[i])).ToArray());
            if (slope < -1) modes.Add(new Mode(frequency, -60 / slope));
        }
        return (waterfall, modes.OrderByDescending(m => m.DecaySeconds).Take(8).ToArray());
    }

    private static Band OctaveDecay(double[] x, int peak, double rate, double centre)
    {
        var filtered = ImpulseAnalysis.BandPass(x, rate, centre / Math.Sqrt(2), centre * Math.Sqrt(2));
        var energy = filtered.Skip(peak).Select(s => s * s).ToArray();
        int block = Math.Max(1, (int)(Hop * rate)), blocks = energy.Length / block;
        if (blocks < 20) return new Band(centre, null, null);
        var envelope = new double[blocks];
        for (int b = 0; b < blocks; b++)
        {
            for (int i = b * block; i < (b + 1) * block; i++) envelope[b] += energy[i];
            envelope[b] /= block;
        }

        int maxBlock = Enumerable.Range(0, blocks).MaxBy(i => envelope[i]);
        double maximum = envelope[maxBlock];
        if (maximum <= 0) return new Band(centre, null, null);
        double noise = energy.TakeLast(Math.Max(block, energy.Length / 10)).Average();
        double dynamic = 10 * Math.Log10(maximum / Math.Max(noise, maximum * 1e-15));
        int cut = Array.FindIndex(envelope, maxBlock, e => e <= noise * Math.Sqrt(10));
        if (cut < 0) cut = blocks - 1;
        var log = envelope.Select(e => 10 * Math.Log10(Math.Max(e, 1e-300))).ToArray();
        double noiseDb = 10 * Math.Log10(Math.Max(noise, 1e-300)), maxDb = log[maxBlock];
        var late = Enumerable.Range(maxBlock, cut - maxBlock + 1)
            .Where(i => log[i] <= maxDb - 5 && log[i] >= Math.Max(noiseDb + 10, maxDb - 45))
            .Select(i => ((double)i, log[i])).ToArray();
        double slope = late.Length >= 3 ? ImpulseAnalysis.Slope(late) : 0;
        double tail = slope < 0 ? Math.Max(envelope[cut] - noise, 0) / (-slope * Math.Log(10) / (10 * block)) : 0;

        var integrated = new double[(cut + 1) * block];
        double sum = tail;
        for (int i = integrated.Length - 1; i >= 0; i--)
        {
            sum += energy[i] - noise;
            integrated[i] = sum;
        }
        if (sum <= 0) return new Band(centre, null, null);
        double Relative(double value) => 10 * Math.Log10(Math.Max(value / sum, 1e-30));
        double? Estimate(double bottom)
        {
            if (dynamic < -bottom + 10 || Relative(tail) > bottom) return null;
            var points = new List<(double, double)>();
            for (int i = 0; i < integrated.Length; i += Math.Max(1, block / 10))
            {
                double db = Relative(integrated[i]);
                if (db <= -5 && db >= bottom) points.Add((i / rate, db));
            }
            double s = points.Count >= 5 ? ImpulseAnalysis.Slope(points) : 0;
            return s < 0 ? -60 / s : null;
        }
        return new Band(centre, Estimate(-25), Estimate(-35));
    }
}

/// <summary>Strong early reflections in the energy-time curve of a speaker impulse.</summary>
public static class EarlyReflections
{
    public sealed record Reflection(double DelaySeconds, double LevelDb)
    {
        public double ExtraMetres => DelaySeconds * 343;
        public bool IsStrong => LevelDb >= -10;
    }

    public static IReadOnlyList<Reflection> Analyze(RoomImpulse impulse)
    {
        double rate = impulse.SampleRate;
        int peak = impulse.PeakIndex;
        int lo = Math.Max(0, peak - (int)(0.05 * rate)), hi = Math.Min(impulse.Samples.Length, peak + (int)(0.1 * rate));
        if (hi - lo <= 0.03 * rate) return [];
        var section = impulse.Samples[lo..hi].Select(x => (double)x).ToArray();
        var envelope = ImpulseAnalysis.Envelope(ImpulseAnalysis.BandPass(section, rate, 300, null));
        int reach = Math.Max(1, (int)(0.001 * rate));
        int direct = LocalPeak(Math.Max(0, peak - lo - reach), Math.Min(envelope.Length - 1, peak - lo + reach));
        if (envelope[direct] <= 0) return [];
        var levels = envelope.Select(x => 20 * Math.Log10(Math.Max(x / envelope[direct], 1e-10))).ToArray();
        int half = Math.Max(1, (int)(0.00025 * rate));
        var reflections = new List<Reflection>();
        for (int i = direct + Math.Max(1, (int)(0.0005 * rate)); i <= Math.Min(envelope.Length - 2, direct + (int)(0.02 * rate)); i++)
        {
            if (levels[i] <= -20 || LocalPeak(Math.Max(0, i - half), Math.Min(envelope.Length - 1, i + half)) != i) continue;
            double left = levels[Math.Max(direct, i - reach)..(i + 1)].Min();
            double right = levels[i..Math.Min(envelope.Length, i + reach + 1)].Min();
            if (levels[i] - Math.Max(left, right) >= 3) reflections.Add(new Reflection((i - direct) / rate, levels[i]));
        }
        return reflections.OrderByDescending(p => p.LevelDb).Take(5).OrderBy(p => p.DelaySeconds).ToArray();

        int LocalPeak(int first, int last) => Enumerable.Range(first, last - first + 1).MaxBy(i => envelope[i]);
    }
}
