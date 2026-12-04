namespace Tapline.Core;

/// <summary>ISO 226:2023 contour differences, fitted to a bass and a treble shelf.</summary>
public readonly record struct LoudnessCompensation(double BassDb, double TrebleDb)
{
    public const double MinimumPhon = 20;
    public const double MinimumReferencePhon = 60;
    public const double MaximumReferencePhon = 100;

    private static readonly double[] Frequencies =
    [
        20, 25, 31.5, 40, 50, 63, 80, 100, 125, 160, 200, 250, 315, 400, 500, 630, 800,
        1000, 1250, 1600, 2000, 2500, 3150, 4000, 5000, 6300, 8000, 10000, 12500,
    ];
    private static readonly double[] Alpha =
    [
        0.635, 0.602, 0.569, 0.537, 0.509, 0.482, 0.456, 0.433, 0.412, 0.391, 0.373, 0.357, 0.343, 0.330, 0.320, 0.311, 0.303,
        0.300, 0.295, 0.292, 0.290, 0.290, 0.289, 0.289, 0.289, 0.293, 0.303, 0.323, 0.354,
    ];
    private static readonly double[] Transfer =
    [
        -31.5, -27.2, -23.1, -19.3, -16.1, -13.1, -10.4, -8.2, -6.3, -4.6, -3.2, -2.1, -1.2, -0.5, 0.0, 0.4, 0.5,
        0.0, -2.7, -4.2, -1.2, 1.4, 2.3, 1.0, -2.3, -7.2, -11.2, -10.9, -3.5,
    ];
    private static readonly double[] Threshold =
    [
        78.1, 68.7, 59.5, 51.1, 44.0, 37.5, 31.5, 26.5, 22.1, 17.9, 14.4, 11.4, 8.6, 6.2, 4.4, 3.0, 2.2,
        2.4, 3.5, 1.7, -1.3, -4.2, -6.0, -5.4, -1.5, 6.0, 12.6, 13.9, 12.3,
    ];
    private const double BassFrequency = 150, TrebleFrequency = 10_000, ShelfQ = 0.5;
    private static readonly double[] Grid = Enumerable.Range(0, 58).Select(i => 20 * Math.Pow(2, i / 6.0))
        .TakeWhile(f => f <= 16_000).ToArray();
    private static readonly double[] BassShape = Shape(FilterType.LowShelf, BassFrequency);
    private static readonly double[] TrebleShape = Shape(FilterType.HighShelf, TrebleFrequency);

    public IEnumerable<EqBand> BandsAt(double sampleRate)
    {
        if (BassDb > 0 && BassFrequency < sampleRate / 2)
            yield return new EqBand(FilterType.LowShelf, BassFrequency, BassDb, ShelfQ);
        if (TrebleDb > 0 && TrebleFrequency < sampleRate / 2)
            yield return new EqBand(FilterType.HighShelf, TrebleFrequency, TrebleDb, ShelfQ);
    }

    public static double ListeningPhon(EffectsSettings settings, double? attenuationDb)
    {
        double reference = settings.LoudnessReferencePhon.Clamp(MinimumReferencePhon, MaximumReferencePhon);
        double listening = settings.LoudnessLevelSource == LoudnessLevelSource.Automatic && attenuationDb is { } db && double.IsFinite(db)
            ? reference + Math.Min(db, 0)
            : settings.LoudnessManualPhon;
        return listening.Clamp(MinimumPhon, reference);
    }

    public static LoudnessCompensation Fit(double listeningPhon, double referencePhon)
    {
        double reference = referencePhon.Clamp(MinimumPhon, MaximumReferencePhon);
        double listening = listeningPhon.Clamp(MinimumPhon, reference);
        if (listening >= reference - 0.01) return default;

        double a11 = 0, a12 = 0, a22 = 0, b1 = 0, b2 = 0;
        for (int i = 0; i < Grid.Length; i++)
        {
            double desired = Difference(Grid[i], listening, reference);
            a11 += BassShape[i] * BassShape[i];
            a12 += BassShape[i] * TrebleShape[i];
            a22 += TrebleShape[i] * TrebleShape[i];
            b1 += BassShape[i] * desired;
            b2 += TrebleShape[i] * desired;
        }
        double bass = ((b1 * a22 - b2 * a12) / (a11 * a22 - a12 * a12)).Clamp(0, 12);
        double treble = ((b2 - a12 * bass) / a22).Clamp(0, 6);
        // Use the same steps in the displayed gains, the APO filters and the preamp.
        return new LoudnessCompensation(Math.Round(bass, 2), Math.Round(treble, 2));
    }

    private static double Difference(double frequency, double listening, double reference)
    {
        double At(int i) => Level(listening, i) - Level(reference, i) + reference - listening;
        int upper = Array.FindIndex(Frequencies, f => f >= frequency);
        if (upper < 0) return Math.Min(12, At(Frequencies.Length - 1));
        if (upper == 0) return Math.Min(12, At(0));
        double fraction = Math.Log(frequency / Frequencies[upper - 1]) / Math.Log(Frequencies[upper] / Frequencies[upper - 1]);
        double lower = At(upper - 1);
        return Math.Min(12, lower + (At(upper) - lower) * fraction);
    }

    private static double Level(double phon, int i)
    {
        double a = Alpha[i], lu = Transfer[i], tf = Threshold[i];
        double inner = Math.Pow(4e-10, 0.3 - a) * (Math.Pow(10, 0.03 * phon) - Math.Pow(10, 0.072)) + Math.Pow(10, a * (tf + lu) / 10);
        return 10 / a * Math.Log10(inner) - lu;
    }

    private static double[] Shape(FilterType type, double frequency)
    {
        var shelf = BiquadCoefficients.Design(type, frequency, 6, ShelfQ, 48_000);
        return Grid.Select(f => shelf.MagnitudeDb(f, 48_000) / 6).ToArray();
    }
}
