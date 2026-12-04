using System.Windows;
using System.Windows.Media;
using Tapline.Audio;
using Tapline.Core;
using Tapline.Infrastructure;
using Tapline.UI.Controls;

namespace Tapline.UI.Pages;

sealed partial class RoomPage
{
    public sealed record SavedAdi2Check(RoomReference Reference, string InputId, int InputChannel,
                                        string? CalibrationName, RoomSpeakers Speakers);
    private SavedAdi2Check? adi2Reference;
    private RoomAudio.Measurement? adi2Measurement;
    private string? adi2ReferenceKey;
    private string? adi2CheckMessage;

    private SavedAdi2Check? CurrentAdi2Reference
    {
        get
        {
            var key = "roomAdi2Reference:" + Model.CurrentDeviceId;
            if (adi2ReferenceKey != key)
            {
                adi2ReferenceKey = key;
                adi2Reference = Model.Prefs.Get<SavedAdi2Check?>(key, null);
                adi2Measurement = null;
                adi2CheckMessage = null;
            }
            return adi2Reference;
        }
    }

    private FrameworkElement Adi2CheckCard()
    {
        var content = Scope.Dynamic(() => (CurrentAdi2Reference, adi2Measurement, chartChannel), inner =>
        {
            if (CurrentAdi2Reference is not { } saved)
            {
                var save = inner.Bind(Ui.Button(L.T("Save for Checking"), SaveAdi2Check),
                    button => button.IsEnabled = fits != null && CanRun);
                return Ui.VStack(6, Ui.Caption(L.T("Save the response and prediction before loading the correction onto the DAC.")), save);
            }

            var measure = inner.Bind(Ui.Button(L.T("Measure with ADI-2 EQ on"), () => _ = CheckAdi2()),
                button => button.IsEnabled = CanRun && MatchesAdi2Input(saved));
            var clear = inner.Bind(Ui.Button(L.T("Clear Saved"), ClearAdi2Check), button => button.IsEnabled = !room.IsBusy);
            var status = inner.Text(() => !MatchesAdi2Input(saved) ? L.T("Use the same microphone, calibration and input channel as the saved measurement.")
                : adi2CheckMessage ?? L.T("Load and enable the preset on the ADI-2, then measure again at the same listening position."),
                12, null, Theme.Secondary, wrap: true);
            var view = Ui.VStack(8, Ui.Caption(L.F("Saved %@.", saved.Reference.SavedAt.ToLocalTime().ToString("d"))),
                status, Ui.HStack(8, measure, clear));
            var channel = saved.Reference.Left != null && saved.Reference.Right != null ? chartChannel : EqChannels.Both;
            var response = channel switch
            {
                EqChannels.Left => adi2Measurement?.LeftResponse,
                EqChannels.Right => adi2Measurement?.RightResponse,
                _ => adi2Measurement?.Response,
            };
            var curves = channel switch
            {
                EqChannels.Left => saved.Reference.Left ?? saved.Reference.Combined,
                EqChannels.Right => saved.Reference.Right ?? saved.Reference.Combined,
                _ => saved.Reference.Combined,
            };
            var check = response == null ? null : saved.Reference.Compare(response, channel);
            var graph = new MeasurementChart { Height = 180 };
            graph.Set(saved.Reference.Frequencies, check?.MeasuredNow ?? [], curves.Target, curves.Predicted);
            graph.SetReference(curves.Measured);
            if (channel != EqChannels.Both)
                view.Children.Add(inner.Segmented<EqChannels>([(EqChannels.Left, L.T("Left")), (EqChannels.Right, L.T("Right"))],
                    () => chartChannel, value => { chartChannel = value; Update(); }).Width(160));
            view.Children.Add(graph);
            view.Children.Add(Ui.HStack(12, Legend(Brushes.Orange, "Saved"), Legend(Theme.Accent, "Predicted"),
                Legend(Brushes.White, "Target", dashed: true), check != null ? Legend(Brushes.Gray, "Measured") : null));
            if (check != null)
                view.Children.Add(Ui.Caption(L.F("%.1f dB RMS from the prediction in the correction range.", check.DifferenceDb)));
            return view;
        });
        return Visible(Scope, Ui.VStack(8, Ui.Headline(L.T("Check the ADI-2 correction")), content), () => hardware == Hardware.Adi2);
    }

    private bool MatchesAdi2Input(SavedAdi2Check saved) =>
        Input?.Id == saved.InputId && inputChannel == saved.InputChannel && room.CalibrationName == saved.CalibrationName;

    private void SaveAdi2Check()
    {
        if (CurrentAdi2Reference != null || fits is not { } fitted || Input is not { } input || !CanRun) return;
        var reference = new RoomReference(DateTimeOffset.Now, fitted.Combined.Frequencies, correctBelow,
            RoomReference.Curves.FromFit(fitted.Combined),
            fitted.Left is { } left ? RoomReference.Curves.FromFit(left) : null,
            fitted.Right is { } right ? RoomReference.Curves.FromFit(right) : null);
        adi2Reference = new SavedAdi2Check(reference, input.Id, inputChannel, room.CalibrationName,
            fitted.IsSeparate ? RoomSpeakers.Stereo : speakers);
        Save(adi2ReferenceKey!, adi2Reference);
        Model.SaveNow();
        Update();
    }

    private void ClearAdi2Check()
    {
        if (CurrentAdi2Reference == null || room.IsBusy) return;
        adi2Reference = null;
        adi2Measurement = null;
        adi2CheckMessage = null;
        Save<SavedAdi2Check?>(adi2ReferenceKey!, null);
        Update();
    }

    private async Task CheckAdi2()
    {
        if (CurrentAdi2Reference is not { } saved || !MatchesAdi2Input(saved) || !CanRun ||
            Model.CurrentOutput is not { } output || Input is not { } input) return;
        adi2Measurement = null;
        adi2CheckMessage = L.T("Measuring with the DAC correction…");
        var result = await room.Measure(output, input, inputChannel, saved.Speakers, keep: false);
        if (CurrentAdi2Reference != saved) return;
        adi2Measurement = result is { Quality: MeasurementQuality.Good or MeasurementQuality.Fair } ? result : null;
        adi2CheckMessage = adi2Measurement != null ? room.LastMessage :
            L.T("Measure again after checking the microphone level and background noise.");
        Update();
    }
}
