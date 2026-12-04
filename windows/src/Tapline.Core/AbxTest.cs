using System.Security.Cryptography;

namespace Tapline.Core;

public sealed class AbxTest
{
    private readonly bool[] answers;

    public AbxTest(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 25);
        answers = Enumerable.Range(0, count).Select(_ => RandomNumberGenerator.GetInt32(2) == 1).ToArray();
    }

    public int Count => answers.Length;
    public int Answered { get; private set; }
    public int Correct { get; private set; }
    public bool Finished => Answered == Count;
    public bool XIsB => !Finished && answers[Answered];

    public void Answer(bool b)
    {
        if (Finished) return;
        if (b == XIsB) Correct++;
        Answered++;
    }

    public static double ChanceAtLeast(int correct, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 25);
        int required = Math.Clamp(correct, 0, count);
        double probability = Math.Pow(0.5, count), tail = required == 0 ? probability : 0;
        for (int k = 1; k <= count; k++)
        {
            probability *= (count - k + 1.0) / k;
            if (k >= required) tail += probability;
        }
        return Math.Min(1, tail);
    }

    /// <summary>Renders the same excerpt through two EQ curves. The listener hears aligned samples
    /// with common headroom and the louder version attenuated to match the quieter version.</summary>
    public static (float[] A, float[] B) Render(float[] interleavedStereo, int sampleRate, FilterPhase phase,
                                               DspSettings a, DspSettings b)
    {
        if (interleavedStereo.Length < 2 || interleavedStereo.Length % 2 != 0)
            throw new ArgumentException("Expected stereo samples.", nameof(interleavedStereo));
        float[] RenderEq(DspSettings settings)
        {
            if (!settings.EqEnabled) return (float[])interleavedStereo.Clone();
            int frames = interleavedStereo.Length / 2;
            var rendered = new float[interleavedStereo.Length];
            double gain = Db.ToLinear(settings.EffectivePreampDb(sampleRate));
            for (int channel = 0; channel < 2; channel++)
            {
                var data = new float[frames];
                for (int i = 0; i < frames; i++) data[i] = interleavedStereo[2 * i + channel];
                var stages = LinearPhaseEq.PlayedStages(settings, channel == 0 ? EqChannels.Left : EqChannels.Right, sampleRate);
                if (phase == FilterPhase.Linear)
                {
                    var fir = LinearPhaseEq.Design(stages, gain, sampleRate);
                    var convolved = SineSweep.Convolve(data, fir);
                    int latency = LinearPhaseEq.Latency(sampleRate);
                    convolved.AsSpan(latency, frames).CopyTo(data);
                }
                else
                {
                    foreach (var stage in stages) Filter(data, stage);
                    for (int i = 0; i < frames; i++) data[i] *= (float)gain;
                }
                for (int i = 0; i < frames; i++) rendered[2 * i + channel] = data[i];
            }
            return rendered;
        }

        var left = RenderEq(a);
        var right = RenderEq(b);
        double loudA = WeightedEnergy(left, sampleRate), loudB = WeightedEnergy(right, sampleRate);
        if (loudA < 1e-12 || loudB < 1e-12 || !double.IsFinite(loudA) || !double.IsFinite(loudB))
            throw new ArgumentException("Choose an excerpt with audible signal in both versions.");

        double target = Math.Min(loudA, loudB);
        double gainA = Math.Sqrt(target / loudA), gainB = Math.Sqrt(target / loudB);
        double peak = Math.Max(left.Max(v => Math.Abs(v)) * gainA, right.Max(v => Math.Abs(v)) * gainB);
        double headroom = Math.Min(1, 0.5 / peak);
        int fade = Math.Min(sampleRate / 100, left.Length / 4);
        for (int i = 0; i < left.Length; i++)
        {
            // Fade in/out each loop in both versions. Switching within a loop keeps its sample position.
            int frame = i / 2;
            float ramp = fade == 0 ? 1 : Math.Min(1f, Math.Min(frame, left.Length / 2 - 1 - frame) / (float)fade);
            left[i] *= (float)(gainA * headroom) * ramp;
            right[i] *= (float)(gainB * headroom) * ramp;
        }
        return (left, right);
    }

    private static void Filter(Span<float> data, BiquadCoefficients stage)
    {
        double z1 = 0, z2 = 0;
        for (int i = 0; i < data.Length; i++)
        {
            double input = data[i];
            double y = stage.B0 * input + z1;
            z1 = stage.B1 * input - stage.A1 * y + z2;
            z2 = stage.B2 * input - stage.A2 * y;
            data[i] = (float)y;
        }
    }

    private static double WeightedEnergy(float[] data, int rate)
    {
        var shelf = BiquadCoefficients.Design(FilterType.HighShelf, 1682, 4, 0.707, rate);
        var highPass = BiquadCoefficients.Design(FilterType.HighPass, 38, 0, 0.5, rate);
        var channel = new float[data.Length / 2];
        double energy = 0;
        for (int c = 0; c < 2; c++)
        {
            for (int i = 0; i < channel.Length; i++) channel[i] = data[2 * i + c];
            Filter(channel, shelf);
            Filter(channel, highPass);
            foreach (float v in channel) energy += (double)v * v;
        }
        return energy / channel.Length;
    }
}
