namespace Tapline.Core;

/// <summary>A short section of a deconvolved sweep around its direct sound.</summary>
public sealed record RoomImpulse(float[] Samples, double SampleRate, double StartTime)
{
    public int PeakIndex { get; } = FindPeak(Samples);
    public double PeakTime => StartTime + PeakIndex / SampleRate;

    private static int FindPeak(float[] samples)
    {
        int peak = 0;
        for (int i = 1; i < samples.Length; i++)
            if (Math.Abs(samples[i]) > Math.Abs(samples[peak])) peak = i;
        return peak;
    }

    public static RoomImpulse? Segment(float[] samples, double rate, int zero, int? direct = null, double tail = 1.2)
    {
        if (samples.Length == 0 || rate <= 0 || !double.IsFinite(rate)) return null;
        int peak = direct ?? FindPeak(samples);
        int start = Math.Max(0, peak - (int)(0.1 * rate));
        int end = Math.Min(samples.Length, peak + (int)(tail * rate));
        if (end - start <= (int)(0.05 * rate)) return null;
        return new RoomImpulse(samples[start..end], rate, (start - zero) / rate);
    }
}

internal static class ImpulseAnalysis
{
    public static double[] BandPass(double[] samples, double rate, double? low, double? high)
    {
        const double edgeOctaves = 1.0 / 6;
        static double Edge(double f, double cut)
        {
            double octaves = Math.Log2(Math.Max(f, 1e-9) / cut) / edgeOctaves;
            if (octaves <= -1) return 0;
            if (octaves >= 1) return 1;
            return 0.5 - 0.5 * Math.Cos(Math.PI * (octaves + 1) / 2);
        }

        int n = Fft.NextPowerOfTwo(samples.Length * 2);
        var (re, im) = Fft.RealForward(samples, n);
        for (int k = 0; k < re.Length; k++)
        {
            double f = k * rate / n;
            double gain = (low is { } l ? Edge(f, l) : 1) * (high is { } h ? 1 - Edge(f, h) : 1);
            re[k] *= gain;
            im[k] *= gain;
        }
        return Fft.RealInverse(re, im, n)[..samples.Length];
    }

    public static double[] Envelope(double[] samples)
    {
        int n = Fft.NextPowerOfTwo(samples.Length * 2);
        var re = new double[n];
        var im = new double[n];
        samples.CopyTo(re, 0);
        Fft.Forward(re, im);
        for (int k = 1; k < n / 2; k++)
        {
            re[k] *= 2;
            im[k] *= 2;
        }
        Array.Clear(re, n / 2 + 1, n / 2 - 1);
        Array.Clear(im, n / 2 + 1, n / 2 - 1);
        Fft.Inverse(re, im);
        return Enumerable.Range(0, samples.Length).Select(i => double.Hypot(re[i], im[i])).ToArray();
    }

    public static double Slope(IReadOnlyList<(double X, double Y)> points)
    {
        double x = points.Average(p => p.X), y = points.Average(p => p.Y);
        double sxx = 0, sxy = 0;
        foreach (var point in points)
        {
            sxx += (point.X - x) * (point.X - x);
            sxy += (point.X - x) * (point.Y - y);
        }
        return sxx > 0 ? sxy / sxx : 0;
    }

    public static double[] LogGrid(double start, double end, int perOctave)
    {
        int count = (int)Math.Ceiling(Math.Log2(end / start) * perOctave) + 1;
        return Enumerable.Range(0, count).Select(i => start * Math.Pow(end / start, i / (count - 1.0))).ToArray();
    }
}
