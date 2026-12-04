using System.Windows;
using System.Windows.Media;
using Tapline.Audio;
using Tapline.Core;
using Tapline.Infrastructure;
using Tapline.UI.Controls;

namespace Tapline.UI.Pages;

sealed partial class RoomPage
{
    private EqChannels acousticsSide = EqChannels.Left;
    private RoomImpulse? requestedImpulse;
    private (RoomDecay? Decay, IReadOnlyList<EarlyReflections.Reflection> Reflections)? acoustics;
    private string? acousticsProblem;

    private RoomImpulse? AcousticsImpulse()
    {
        if (SurroundLayout != null) return null;
        var measurement = room.Measurements.Where(m => m.Quality is MeasurementQuality.Good or MeasurementQuality.Fair &&
            m.OutputId == Model.CurrentDeviceId && (m.Impulse != null || m.LeftImpulse != null || m.RightImpulse != null))
            .OrderByDescending(m => m.Position == 0).ThenByDescending(m => m.Date).FirstOrDefault();
        return acousticsSide == EqChannels.Right ? measurement?.RightImpulse ?? measurement?.Impulse
            : measurement?.LeftImpulse ?? measurement?.Impulse;
    }

    private FrameworkElement AcousticsCard()
    {
        var side = Scope.Segmented<EqChannels>([(EqChannels.Left, L.T("Left")), (EqChannels.Right, L.T("Right"))],
            () => acousticsSide, value => { acousticsSide = value; Update(); }).Width(160);
        Scope.Bind(side, control => control.Visibility = room.Measurements.Any(m =>
            m.OutputId == Model.CurrentDeviceId && m.LeftImpulse != null && m.RightImpulse != null)
            ? Visibility.Visible : Visibility.Collapsed);

        var result = Scope.Dynamic(() => (AcousticsImpulse(), acoustics, acousticsProblem), inner =>
        {
            if (AcousticsImpulse() is not { } impulse)
                return Ui.Caption(L.T("Take a clean measurement at your listening position to analyze decay and reflections."));
            if (!ReferenceEquals(requestedImpulse, impulse)) _ = AnalyzeRoom(impulse);
            if (acoustics is not { } report) return Ui.Caption(acousticsProblem ?? L.T("Analyzing the room impulse…"));
            var view = Ui.VStack(8);
            if (report.Decay is { } decay)
            {
                view.Children.Add(Ui.Headline(L.T("Bass decay")));
                view.Children.Add(new BassDecayChart(decay.Bass) { Height = 165 });
                view.Children.Add(Ui.Caption(L.T("Colour shows level relative to the loudest point, from −45 to 0 dB.")));
                var typical = decay.TypicalRt60;
                if (typical is { } rt60)
                {
                    view.Children.Add(Ui.Caption(L.F("Typical room RT60: %.0f ms.", rt60 * 1000)));
                    foreach (var mode in decay.Modes.Where(m => m.DecaySeconds >= rt60 * 1.5))
                        view.Children.Add(Ui.Secondary(L.F("%.0f Hz rings for %.0f ms.", mode.Frequency, mode.DecaySeconds * 1000)));
                    if (decay.Modes.Any(m => m.DecaySeconds >= rt60 * 1.5))
                        view.Children.Add(Ui.Caption(L.T("EQ reduces the peak level. Try placement or bass trapping to shorten the decay.")));
                }
                foreach (var band in decay.Bands)
                    view.Children.Add(Ui.Caption(band.Rt60 is { } t
                        ? L.F("%@ · %.0f ms (%@)", Format.Frequency(band.Centre), t * 1000, band.T30 != null ? "T30" : "T20")
                        : L.F("%@ · Insufficient decay range", Format.Frequency(band.Centre))));
            }
            view.Children.Add(Ui.Headline(L.T("Early reflections")));
            if (report.Reflections.Count == 0) view.Children.Add(Ui.Caption(L.T("No distinct reflections found in the first 20 ms.")));
            foreach (var reflection in report.Reflections)
            {
                var surface = reflection.ExtraMetres < 0.7 ? L.T("desk or stand")
                    : reflection.ExtraMetres < 2 ? L.T("side wall, floor or ceiling") : L.T("far wall");
                var text = L.F("%.1f ms · %.1f dB · %.2f m extra path · %@", reflection.DelaySeconds * 1000,
                    reflection.LevelDb, reflection.ExtraMetres, surface);
                view.Children.Add(Ui.Text(text, 12, null, reflection.IsStrong ? Theme.Warning : Theme.Secondary, wrap: true));
            }
            return view;
        });
        return Ui.Card(L.T("Room Acoustics"), L.T("Bass decay, reverberation and early reflections at the listening position."),
            Glyphs.Spectrum, side, result);
    }

    private async Task AnalyzeRoom(RoomImpulse impulse)
    {
        requestedImpulse = impulse;
        acoustics = null;
        acousticsProblem = null;
        (RoomDecay?, IReadOnlyList<EarlyReflections.Reflection>)? report = null;
        string? problem = null;
        try { report = await Task.Run(() => (RoomDecay.Analyze(impulse), EarlyReflections.Analyze(impulse))); }
        catch (Exception e)
        {
            CrashLog.Write(e);
            problem = L.T("Could not analyze this impulse response. Take another measurement.");
        }
        if (!ReferenceEquals(requestedImpulse, impulse) || !ReferenceEquals(AcousticsImpulse(), impulse))
        {
            if (ReferenceEquals(requestedImpulse, impulse)) requestedImpulse = null;
            return;
        }
        acoustics = report;
        acousticsProblem = problem;
        Scope.Refresh();
    }

    private enum SubPart { Sub, Mains, Both }
    private readonly Dictionary<SubPart, RoomImpulse> subSweeps = [];
    private (string Output, string Input, int Channel, string? Calibration, int OutputRate, int InputRate)? subSetup;
    private SubwooferIntegration? subResult;
    private string? subMessage;
    private bool subAnalyzing;
    private int subRevision;

    private (string, string, int, string?, int, int)? CurrentSubSetup() =>
        Model.CurrentOutput is { } output && Input is { } input
            ? (output.Id, input.Id, inputChannel, room.CalibrationName, output.SampleRate, input.SampleRate) : null;

    private FrameworkElement SubwooferCard()
    {
        FrameworkElement InputRow(SubPart part, string label)
        {
            var measure = Scope.Bind(Ui.Button(L.T(label), () => _ = MeasureSub(part)),
                b => b.IsEnabled = CanRun && !subAnalyzing);
            return Ui.HStack(8, measure, Scope.Text(() =>
                subSetup == CurrentSubSetup() && subSweeps.ContainsKey(part) ? L.T("Measured") : "", 12, null, Theme.Accent));
        }

        var clear = Scope.Bind(Ui.Button(L.T("Clear Subwoofer Measurements"), () => { ClearSubSweeps(); Update(); }),
            b => b.IsEnabled = !room.IsBusy && !subAnalyzing && subSweeps.Count > 0);
        var verdict = Scope.Dynamic(() => (subSetup == CurrentSubSetup() ? subResult : null), _ =>
        {
            if (subSetup != CurrentSubSetup() || subResult is not { } r) return null;
            var graph = new MeasurementChart { Height = 170, MaximumFrequency = 300 };
            double offset = r.InPhase.Max();
            double[] Relative(double[] values) => values.Select(v => v - offset).ToArray();
            var recommendation = r.Suggestion is { } change && r.LossDb - change.LossDb >= 1 ? change : null;
            graph.Set(r.Frequencies, Relative(r.Together), Relative(r.InPhase), recommendation is { } advised ? Relative(advised.Predicted) : []);
            graph.SetReference(Relative(r.Sub));
            graph.SetSecondaryReference(Relative(r.Mains));
            var display = Ui.VStack(8, graph, Ui.HStack(12, Legend(Brushes.Orange, "Subwoofer"),
                    Legend(Brushes.SkyBlue, "Main speakers"), Legend(Brushes.Gray, "Together"),
                    Legend(Brushes.White, "In phase", dashed: true),
                    recommendation != null ? Legend(Theme.Accent, "Predicted") : null),
                Ui.Caption(L.F("Crossover around %.0f Hz · %.1f dB average loss relative to in phase.", r.CrossoverHz, Math.Max(0, r.LossDb))));
            if (r.DipHz is { } dip) display.Children.Add(Ui.Caption(L.F("Cancellation near %.0f Hz.", dip)));
            if (r.SubLagSeconds is not { } lag)
                display.Children.Add(Ui.Caption(L.T("The three measurements do not support a timing estimate. Recheck the speaker switches, volume and microphone position.")));
            else
                display.Children.Add(Ui.Caption(L.F("Estimated subwoofer lag at the crossover: %+.1f ms.", lag * 1000)));
            if (recommendation is { } changeToMake)
            {
                var polarity = changeToMake.FlipPolarity ? L.T("Reverse subwoofer polarity.") : L.T("Keep subwoofer polarity.");
                var delay = changeToMake.SubDelaySeconds < 0
                    ? L.F("Delay the main speakers by %.1f ms.", -changeToMake.SubDelaySeconds * 1000)
                    : L.F("Delay the subwoofer by %.1f ms.", changeToMake.SubDelaySeconds * 1000);
                display.Children.Add(Ui.Caption(polarity + " " + delay + " " + L.F("Equivalent at the crossover: %.0f°.", changeToMake.PhaseDegrees)));
            }
            return display;
        });
        return Ui.Card(L.T("Subwoofer Check"),
            L.T("Use your receiver or amplifier to select what plays. Keep the microphone, volume and crossover unchanged for all three sweeps."),
            Glyphs.Speakers, InputRow(SubPart.Sub, "Measure Subwoofer Only"), InputRow(SubPart.Mains, "Measure Main Speakers Only"),
            InputRow(SubPart.Both, "Measure Both Together"), clear,
            Scope.Text(() => subSetup == CurrentSubSetup() ? subMessage ?? "" : "", 12, null, Theme.Secondary, wrap: true), verdict);
    }

    private void ClearSubSweeps()
    {
        subRevision++;
        subSweeps.Clear();
        subResult = null;
        subMessage = null;
    }

    private async Task MeasureSub(SubPart part)
    {
        if (!CanRun || subAnalyzing || Model.CurrentOutput is not { } output || Input is not { } input ||
            CurrentSubSetup() is not { } setup) return;
        if (subSetup != setup)
        {
            ClearSubSweeps();
            subSetup = setup;
        }
        var measurement = await room.Measure(output, input, inputChannel, RoomSpeakers.Both, keep: false);
        if (CurrentSubSetup() != setup) return;
        if (measurement?.Impulse is not { } impulse || measurement.Quality is MeasurementQuality.Noisy or MeasurementQuality.Clipped)
        {
            subMessage = L.T("This sweep was too noisy, clipped or silent. Check the level and repeat this step.");
            Update();
            return;
        }
        subSweeps[part] = impulse;
        subResult = null;
        if (subSweeps.Count < 3)
        {
            subMessage = L.T("Sweep saved. Measure the remaining combinations.");
            Update();
            return;
        }
        subMessage = L.T("Analyzing the crossover…");
        subAnalyzing = true;
        int revision = subRevision;
        Update();
        var sub = subSweeps[SubPart.Sub];
        var mains = subSweeps[SubPart.Mains];
        var both = subSweeps[SubPart.Both];
        try
        {
            var result = await Task.Run(() => SubwooferIntegration.Analyze(sub, mains, both));
            if (subRevision == revision && CurrentSubSetup() == setup)
            {
                subResult = result;
                subMessage = result == null ? L.T("Repeat the three sweeps on the same output and input.") : null;
            }
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
            if (subRevision == revision && CurrentSubSetup() == setup)
                subMessage = L.T("Repeat the three sweeps on the same output and input.");
        }
        finally
        {
            subAnalyzing = false;
            Update();
        }
    }
}
