using System.Numerics;

namespace Tapline.Core;

/// <summary>Compares three sweeps at the same listening position to check the subwoofer crossover.</summary>
public sealed record SubwooferIntegration(double[] Frequencies, double[] Sub, double[] Mains, double[] Together,
                                          double[] InPhase, double CrossoverHz, double LossDb, double? DipHz,
                                          double? SubLagSeconds, SubwooferIntegration.Adjustment? Suggestion)
{
    public sealed record Adjustment(bool FlipPolarity, double SubDelaySeconds, double PhaseDegrees,
                                    double LossDb, double[] Predicted);

    public static SubwooferIntegration? Analyze(RoomImpulse sub, RoomImpulse mains, RoomImpulse both)
    {
        double rate = sub.SampleRate;
        if (rate <= 1000 || rate != mains.SampleRate || rate != both.SampleRate) return null;
        double start = Math.Min(sub.PeakTime, Math.Min(mains.PeakTime, both.PeakTime)) - 0.02;
        int length = (int)(0.5 * rate);
        int fft = Fft.NextPowerOfTwo(length * 4);
        var frequencies = ImpulseAnalysis.LogGrid(20, 300, 48);

        Complex[] Spectrum(RoomImpulse impulse)
        {
            int offset = (int)Math.Round((start - impulse.StartTime) * rate);
            var samples = new double[length];
            int fade = length / 4;
            for (int j = Math.Max(0, -offset); j < length && j + offset < impulse.Samples.Length; j++)
            {
                double taper = j < length - fade ? 1 : 0.5 + 0.5 * Math.Cos(Math.PI * (j - length + fade) / fade);
                samples[j] = impulse.Samples[j + offset] * taper;
            }
            var (re, im) = Fft.RealForward(samples, fft);
            return frequencies.Select(f =>
            {
                int k = (int)Math.Round(f * fft / rate);
                return new Complex(re[k], im[k]);
            }).ToArray();
        }

        var s = Spectrum(sub);
        var m = Spectrum(mains);
        var b = Spectrum(both);
        static double Db(double magnitude) => 20 * Math.Log10(Math.Max(magnitude, 1e-12));
        var sDb = s.Select(v => Db(v.Magnitude)).ToArray();
        var mDb = m.Select(v => Db(v.Magnitude)).ToArray();
        var bDb = b.Select(v => Db(v.Magnitude)).ToArray();
        var inPhase = Enumerable.Range(0, s.Length).Select(i => Db(s[i].Magnitude + m[i].Magnitude)).ToArray();

        var smoothSub = Smoothing.FractionalOctave(sDb, frequencies, _ => 1.0 / 6);
        var smoothMains = Smoothing.FractionalOctave(mDb, frequencies, _ => 1.0 / 6);
        int crossing = Enumerable.Range(1, frequencies.Length - 1).FirstOrDefault(i =>
            frequencies[i] is >= 30 and <= 250 && smoothSub[i - 1] > smoothMains[i - 1] && smoothMains[i] >= smoothSub[i]);
        double crossover = crossing > 0 ? frequencies[crossing] : 80;
        var band = Enumerable.Range(0, frequencies.Length).Where(i => frequencies[i] >= crossover / 2 && frequencies[i] <= crossover * 2).ToArray();
        if (band.Length < 8) return null;

        double SumDb(int i, bool flip, double delay)
        {
            var rotation = Complex.FromPolarCoordinates(1, -2 * Math.PI * frequencies[i] * delay);
            return Db((m[i] + (flip ? -s[i] : s[i]) * rotation).Magnitude);
        }
        double FitError(bool flip, double delay) =>
            Math.Sqrt(band.Average(i => Math.Pow(SumDb(i, flip, delay) - bDb[i], 2)));
        double zeroError = FitError(false, 0);
        var fit = (Error: zeroError, Flip: false, Delay: 0.0);
        foreach (bool flip in new[] { false, true })
        {
            for (int step = -400; step <= 400; step++)
            {
                double delay = step * 0.00005;
                double error = FitError(flip, delay);
                if (error < fit.Error) fit = (error, flip, delay);
            }
        }
        if (zeroError <= fit.Error + 0.3) fit = (zeroError, false, 0);
        double loss = band.Average(i => inPhase[i] - bDb[i]);
        var gap = Smoothing.FractionalOctave(inPhase.Zip(bDb, (ideal, heard) => ideal - heard).ToArray(), frequencies, _ => 1.0 / 12);
        int dip = band.MaxBy(i => gap[i]);
        var result = new SubwooferIntegration(frequencies, sDb, mDb, bDb, inPhase, crossover, loss,
            gap[dip] >= 6 ? frequencies[dip] : null, null, null);
        if (fit.Error > 2 || band.Average(i => Math.Abs(sDb[i] - mDb[i])) > 24) return result;

        double Loss(bool flip, double delay) => band.Average(i => inPhase[i] - SumDb(i, flip ^ fit.Flip, fit.Delay + delay));
        int halfPeriod = (int)(0.5 / crossover / 0.0001);
        int lag = Enumerable.Range(-halfPeriod, 2 * halfPeriod + 1).MinBy(i => Loss(false, i * 0.0001));
        const double delayStep = 0.0001;
        var corrections = from flip in new[] { false, true }
                          from step in Enumerable.Range(-100, 251)
                          let delay = step * delayStep
                          select (Flip: flip, Delay: delay, Loss: Loss(flip, delay));
        var candidates = corrections.ToArray();
        double best = candidates.Min(c => c.Loss);
        var pick = candidates.Where(c => c.Loss <= best + 0.3)
            .MinBy(c => (c.Delay >= 0 ? c.Delay : -2 * c.Delay) * 1000 + (c.Flip ? 0.5 : 0));
        double phase = ((pick.Flip ? 180 : 0) + pick.Delay * crossover * 360) % 360;
        var suggestion = new Adjustment(pick.Flip, pick.Delay, (phase + 360) % 360, pick.Loss,
            Enumerable.Range(0, frequencies.Length).Select(i => SumDb(i, pick.Flip ^ fit.Flip, fit.Delay + pick.Delay)).ToArray());
        return result with { SubLagSeconds = -lag * delayStep, Suggestion = suggestion };
    }
}
