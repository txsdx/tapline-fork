namespace Tapline.Core;

/// <summary>The room before correction and the response predicted for the exported hardware EQ.</summary>
public sealed record RoomReference(DateTimeOffset SavedAt, double[] Frequencies, double CorrectBelow,
                                   RoomReference.Curves Combined, RoomReference.Curves? Left, RoomReference.Curves? Right)
{
    public sealed record Curves(double[] Measured, double[] Target, double[] Predicted)
    {
        public static Curves FromFit(EqFitter.Result fit) => new(fit.Measurement, fit.Target, fit.Predicted);
    }

    public sealed record Check(Curves Saved, double[] MeasuredNow, double DifferenceDb);

    public Check? Compare(FrequencyResponse response, EqChannels channel)
    {
        var curves = channel switch
        {
            EqChannels.Left => Left ?? Combined,
            EqChannels.Right => Right ?? Combined,
            _ => Combined,
        };
        if (Frequencies.Length < 2 || curves.Predicted.Length != Frequencies.Length) return null;
        var measured = response.Resampled(Frequencies);
        // Use the same lower midrange as the fitter. A change of recording gain is not a change
        // in the room's response. Match to the prediction, which may itself alter the midrange.
        var mid = Enumerable.Range(0, Frequencies.Length).Where(i => Frequencies[i] is >= 200 and <= 1200).ToArray();
        if (mid.Length == 0) return null;
        double offset = mid.Average(i => curves.Predicted[i] - measured[i]);
        for (int i = 0; i < measured.Length; i++) measured[i] += offset;

        double top = CorrectBelow.Clamp(100, 10_000);
        var corrected = Enumerable.Range(0, Frequencies.Length).Where(i => Frequencies[i] >= 30 && Frequencies[i] <= top).ToArray();
        if (corrected.Length == 0) return null;
        double difference = Math.Sqrt(corrected.Average(i => Math.Pow(measured[i] - curves.Predicted[i], 2)));
        return new Check(curves, measured, difference);
    }
}
