using System.Windows;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Tapline.Audio;
using Tapline.Core;
using Tapline.Infrastructure;
using Tapline.Model;

namespace Tapline.UI.Pages;

sealed class HearingTestWindow : DarkWindow
{
    private readonly AppModel model;
    private readonly AudioDevice output;
    private readonly UiScope scope = new();
    private readonly CancellationTokenSource cancel = new();
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private MMDevice? device;
    private Task? tonePlayback;
    private HearingTest? test;
    private int rate;
    private bool running, playing, closed, played, checkedVolume;
    private double? testVolumeDb;
    private string? message;
    private IReadOnlyList<EqBand> compensation = [];

    public HearingTestWindow(Window? owner, AppModel model, AudioDevice output)
    {
        this.model = model;
        this.output = output;
        Owner = owner;
        Title = L.T("Relative Hearing Test");
        Width = 510;
        SizeToContent = SizeToContent.Height;
        ShowInTaskbar = false;
        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;

        var preparation = scope.Bind(Ui.HStack(8,
            scope.Bind(Ui.Button(L.T("Play Sample"), () => _ = Sample()), b =>
                b.IsEnabled = (!running || device != null) && !playing && !cancel.IsCancellationRequested),
            scope.Bind(Ui.Button(L.T("Start Test"), Begin, accent: true), b => b.IsEnabled = device != null && checkedVolume && !playing && !model.Devices.OutputMuted)),
            panel => panel.Visibility = test == null ? Visibility.Visible : Visibility.Collapsed);
        var progress = scope.Text(() => message ?? Progress(), 13, null, Theme.Secondary, wrap: true);
        var buttons = scope.Bind(Ui.HStack(8,
            scope.Bind(Ui.Button(L.T("Play Tone"), () => _ = Tone()), b => b.IsEnabled = !playing),
            scope.Bind(Ui.Button(L.T("I Hear It"), () => Answer(true), accent: true), b => b.IsEnabled = !playing && played),
            scope.Bind(Ui.Button(L.T("I Do Not Hear It"), () => Answer(false)), b => b.IsEnabled = !playing && played),
            scope.Bind(Ui.Button(L.T("Skip"), Skip), b => b.IsEnabled = !playing)),
            panel => panel.Visibility = device != null && test is { Finished: false } ? Visibility.Visible : Visibility.Collapsed);
        var results = scope.Dynamic(() => test?.Finished == true && device == null, inner =>
        {
            if (test is not { Finished: true } finished || device != null) return null;
            var rows = finished.Results.Keys.Select(key => key.Frequency).Distinct().Order().Select(f =>
            {
                string Db(EqChannels side) => finished.Results.GetValueOrDefault((side, f)) is { } value ? L.F("%.0f dBFS", value) : "—";
                return (Format.Frequency(f), (UIElement)Ui.Columns((Ui.Text(Db(EqChannels.Left)), Ui.Star()),
                        (Ui.Text(Db(EqChannels.Right)), Ui.Star())));
            }).ToArray();
            var apply = inner.Bind(Ui.Button(L.T("Add to Current EQ"), Apply),
                b => b.IsEnabled = compensation.Count > 0 && model.Settings.Bands.Count + compensation.Count <= DspSettings.MaxBands);
            var save = Ui.Button(L.T("Save as Preset"), Save).Disabled(compensation.Count == 0);
            return Ui.VStack(8,
                Ui.Form(110, [(L.T("Frequency"), Ui.Columns((Ui.Headline(L.T("Left")), Ui.Star()),
                    (Ui.Headline(L.T("Right")), Ui.Star()))), .. rows]),
                Ui.Caption(compensation.Count == 0 ? L.T("No reliable compensation was calculated.")
                    : L.T("The suggested EQ gently balances the ears and fills narrow dips, with at most 6 dB of boost.")),
                Ui.HStack(8, apply, save),
                inner.Text(() => model.Settings.Bands.Count + compensation.Count > DspSettings.MaxBands && compensation.Count > 0
                    ? L.T("The current EQ has too few free bands. Save the compensation as a separate preset.") : "", 12, null, Theme.Secondary, wrap: true));
        });

        Content = Ui.VStack(12,
            Ui.Caption(L.T("Use headphones in a quiet room. Pause all other audio and turn the output level down before the sample. Keep the volume fixed during the test.")),
            Ui.Caption(L.T("Results are relative to these headphones and are for EQ fine-tuning only.")),
            preparation, progress, buttons, results, Ui.Button(L.T("Close"), Close).Right()).Margin(20, 18, 20, 18);
        model.Changed += ModelChanged;
        Closed += (_, _) =>
        {
            closed = true;
            model.Changed -= ModelChanged;
            cancel.Cancel();
            if (!running) cancel.Dispose();
        };
    }

    private void ModelChanged()
    {
        if (model.CurrentOutput != output)
        {
            Close();
            return;
        }
        if (test is { Finished: false } && (Math.Abs((model.Devices.OutputAttenuationDb ?? 0) - (testVolumeDb ?? 0)) > 0.1 ||
            model.Devices.OutputMuted))
        {
            message = L.T("The output volume changed. Close this window and start a new test.");
            test = null;
            cancel.Cancel();
        }
        scope.Refresh();
    }

    private async Task Run()
    {
        running = true;
        var token = cancel.Token;
        message = null;
        scope.Refresh();
        try
        {
            await StereoPreview.Run(model, output, async (endpoint, sampleRate) =>
            {
                device = endpoint;
                rate = sampleRate;
                try
                {
                    await Sample();
                    await release.Task.WaitAsync(token);
                }
                finally
                {
                    if (tonePlayback is { } tone)
                    {
                        // Let PlayTone handle playback errors. It must stop before the endpoint is released.
                        try { await tone; }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    }
                    device = null;
                }
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            CrashLog.Write(e);
            message = e.Message;
        }
        finally
        {
            device = null;
            running = false;
            if (closed) cancel.Dispose();
            else scope.Refresh();
        }
    }

    private string Progress()
    {
        if (test is not { Finished: false } active)
            return device == null && running ? L.T("Preparing the output…") : "";
        var (side, frequency) = active.Current;
        return L.F("%@ · %@ · %d of %d", side == EqChannels.Left ? L.T("Left") : L.T("Right"),
            Format.Frequency(frequency), active.Index + 1, active.Count);
    }

    private async Task Sample()
    {
        if (!running)
        {
            _ = Run();
            return;
        }
        checkedVolume = await PlayTone(EqChannels.Left, 1000, HearingTest.SampleDb);
        if (!closed) scope.Refresh();
    }

    private void Begin()
    {
        if (!checkedVolume || playing || device == null || model.Devices.OutputMuted) return;
        testVolumeDb = model.Devices.OutputAttenuationDb;
        test = new HearingTest(rate);
        played = false;
        message = null;
        scope.Refresh();
        _ = Tone();
    }

    private async Task Tone()
    {
        if (test is not { Finished: false } active) return;
        var (side, frequency) = active.Current;
        played = false;
        played = await PlayTone(side, frequency, active.LevelDb);
        if (!closed) scope.Refresh();
    }

    private async Task<bool> PlayTone(EqChannels side, int frequency, double db)
    {
        if (device is not { } endpoint || playing || closed) return false;
        playing = true;
        message = null;
        var token = cancel.Token;
        scope.Refresh();
        try
        {
            tonePlayback = StereoPreview.Play(endpoint, new ToneSignal(rate, side, frequency, db), token);
            await tonePlayback;
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception e)
        {
            CrashLog.Write(e);
            message = e.Message;
            return false;
        }
        finally
        {
            tonePlayback = null;
            playing = false;
        }
    }

    private void Answer(bool heard)
    {
        if (!played || playing || test is not { Finished: false } active) return;
        active.Answer(heard);
        Advance(active);
    }

    private void Skip()
    {
        if (playing || test is not { Finished: false } active) return;
        active.Skip();
        Advance(active);
    }

    private void Advance(HearingTest active)
    {
        played = false;
        if (active.Finished)
        {
            compensation = active.Compensation(rate);
            release.TrySetResult();
            return;
        }
        _ = Tone();
    }

    private void Apply()
    {
        if (device != null || model.CurrentOutput != output || compensation.Count == 0 ||
            model.Settings.Bands.Count + compensation.Count > DspSettings.MaxBands) return;
        model.Mutate(s =>
        {
            s.Bands.AddRange(compensation.Select(b => b with { Id = Guid.NewGuid() }));
            s.AutoPreamp = true;
            s.EqEnabled = true;
        });
        Close();
    }

    private void Save()
    {
        if (device != null || compensation.Count == 0) return;
        var (ok, name, _) = Dialogs.SavePreset(this, L.T("Personal Compensation"), offerEffects: false);
        if (ok)
        {
            model.SavePreset(new EqPreset(name, compensation, source: L.T("Relative Hearing Test")));
            message = L.T("Compensation saved as a preset.");
            scope.Refresh();
        }
    }

    private sealed class ToneSignal(int rate, EqChannels side, double frequency, double db) : ISampleProvider
    {
        private readonly int pulse = (int)(0.2 * rate);
        private readonly int gap = (int)(0.13 * rate);
        private int frame;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = Math.Min(count / 2, 3 * (pulse + gap) - frame);
            Array.Clear(buffer, offset, frames * 2);
            int channel = side == EqChannels.Left ? 0 : 1;
            double gain = Db.ToLinear(Math.Clamp(db, HearingTest.MinimumDb, HearingTest.MaximumDb));
            int ramp = Math.Max(1, rate / 100);
            for (int i = 0; i < frames; i++)
            {
                int t = (frame + i) % (pulse + gap);
                if (t >= pulse) continue;
                double envelope = Math.Min(1, Math.Min(t, pulse - 1 - t) / (double)ramp);
                buffer[offset + i * 2 + channel] = (float)(gain * envelope * Math.Sin(2 * Math.PI * frequency * t / rate));
            }
            frame += frames;
            return frames * 2;
        }
    }
}
