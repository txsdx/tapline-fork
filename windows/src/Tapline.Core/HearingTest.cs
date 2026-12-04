namespace Tapline.Core;

/// <summary>Relative per-ear thresholds at the chosen headphone volume, in digital dBFS.</summary>
public sealed class HearingTest
{
    public const double MaximumDb = -30;
    public const double MinimumDb = -105;
    public const double SampleDb = -40;
    private const double StartDb = -55;
    private static readonly int[] Frequencies = [1000, 2000, 3000, 4000, 6000, 8000, 500, 250, 125];
    private static readonly double[] Steps = [8, 4, 2];
    private readonly (EqChannels Side, int Frequency)[] plan;
    private readonly Dictionary<(EqChannels Side, int Frequency), double?> results = [];
    private readonly List<double> reversals = [];
    private int priorDirection, trials, missesAtTop, hitsAtBottom;

    public HearingTest(int sampleRate)
    {
        plan = (from side in new[] { EqChannels.Left, EqChannels.Right }
                from frequency in Frequencies
                where frequency < 0.45 * sampleRate
                select (side, frequency)).ToArray();
    }

    public int Count => plan.Length;
    public int Index { get; private set; }
    public bool Finished => Index >= Count;
    public (EqChannels Side, int Frequency) Current => plan[Index];
    public double LevelDb { get; private set; } = StartDb;
    /// Null is a frequency skipped by the listener or outside the test's level range.
    public IReadOnlyDictionary<(EqChannels Side, int Frequency), double?> Results => results;

    public void Answer(bool heard)
    {
        if (Finished) return;
        trials++;
        missesAtTop = !heard && LevelDb >= MaximumDb ? missesAtTop + 1 : 0;
        hitsAtBottom = heard && LevelDb <= MinimumDb ? hitsAtBottom + 1 : 0;
        if (missesAtTop >= 2 || hitsAtBottom >= 2)
        {
            Advance(null);
            return;
        }
        int direction = heard ? -1 : 1;
        if (priorDirection != 0 && priorDirection != direction) reversals.Add(LevelDb);
        if (reversals.Count >= 6 || trials >= 40)
        {
            Advance(reversals.Count >= 4 ? reversals.TakeLast(4).Average() : null);
            return;
        }
        priorDirection = direction;
        LevelDb = Math.Clamp(LevelDb + direction * Steps[Math.Min(2, reversals.Count)], MinimumDb, MaximumDb);
    }

    public void Skip()
    {
        if (!Finished) Advance(null);
    }

    private void Advance(double? threshold)
    {
        results[Current] = threshold;
        Index++;
        if (Finished) return;
        var side = Current.Side;
        double hardest = results.Where(r => r.Key.Side == side).Select(r => r.Value).OfType<double>().DefaultIfEmpty(StartDb - 10).Max();
        LevelDb = Math.Min(StartDb, hardest + 10);
        reversals.Clear();
        priorDirection = trials = missesAtTop = hitsAtBottom = 0;
    }

    public List<EqBand> Compensation(int rate)
    {
        var frequencies = Frequencies.Where(f => results.GetValueOrDefault((EqChannels.Left, f)).HasValue &&
            results.GetValueOrDefault((EqChannels.Right, f)).HasValue).Order().ToArray();
        if (!Finished || frequencies.Length < 3) return [];
        double[] best = frequencies.Select(f => Math.Min(results[(EqChannels.Left, f)]!.Value, results[(EqChannels.Right, f)]!.Value)).ToArray();
        var output = new List<EqBand>();
        foreach (var side in new[] { EqChannels.Left, EqChannels.Right })
        {
            var bands = new List<EqBand>();
            for (int i = 0; i < frequencies.Length; i++)
            {
                int f = frequencies[i];
                double reference = best[i];
                if (i > 0 && i < frequencies.Length - 1)
                    reference = Math.Min(reference, new[] { best[i - 1], best[i], best[i + 1] }.Order().ElementAt(1));
                double gain = Math.Clamp((results[(side, f)]!.Value - reference - 3) / 2, 0, 6);
                if (gain < 0.25) continue;
                double lowerGap = i > 0 ? Math.Log2(f / (double)frequencies[i - 1]) : 1;
                double upperGap = i + 1 < frequencies.Length ? Math.Log2(frequencies[i + 1] / (double)f) : 1;
                double ratio = Math.Pow(2, Math.Clamp(Math.Min(lowerGap, upperGap), 0.5, 1));
                bands.Add(new EqBand(FilterType.Peak, f, gain, Math.Sqrt(ratio) / (ratio - 1), channels: side));
            }
            double peak = ResponseCurve.MaxBoostDb(bands, rate);
            if (peak > 6)
                bands = bands.Select(b => b with { Gain = b.Gain * 6 / peak }).ToList();
            output.AddRange(bands);
        }
        return output;
    }
}
