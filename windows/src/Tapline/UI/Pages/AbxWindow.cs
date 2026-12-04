using System.IO;
using System.Windows;
using System.Windows.Controls;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Tapline.Audio;
using Tapline.Core;
using Tapline.Infrastructure;
using Tapline.Model;

namespace Tapline.UI.Pages;

sealed class AbxWindow : DarkWindow
{
    private sealed record Option(string Name, DspSettings Settings);
    private readonly AppModel model;
    private readonly AudioDevice output;
    private readonly DspSettings current;
    private readonly UiScope scope = new();
    private readonly CancellationTokenSource cancel = new();
    private string? path;
    private Option selected;
    private int trials = 10;
    private AbxTest? test;
    private Loop? playback;
    private bool playing, heardX, closed;
    private string? error;
    private string? playingLabel;

    public AbxWindow(Window? owner, AppModel model, AudioDevice output)
    {
        this.model = model;
        this.output = output;
        current = model.Settings.Clone();
        Title = L.T("Blind EQ Test (ABX)");
        Owner = owner;
        Width = 470;
        SizeToContent = SizeToContent.Height;
        ShowInTaskbar = false;
        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;

        var options = new List<Option> { new(L.T("EQ off"), new DspSettings(eqEnabled: false)), new(L.T("Other A/B slot"), model.OtherCompareSettings) };
        foreach (var preset in model.AllPresets)
        {
            var settings = current.Clone();
            preset.ApplyTo(settings);
            options.Add(new Option(AppModel.DisplayName(preset), settings));
        }
        selected = options[0];
        var compare = scope.Combo(() => options, o => o.Name, () => selected, o => selected = o, 220);
        var trialsBox = scope.Combo(() => new[] { 5, 10, 16, 20, 25 }, v => v.ToString(), () => trials, n => trials = n, 80);
        var picker = Ui.Button(L.T("Choose WAV…"), () =>
        {
            var picked = Dialogs.OpenFile(L.T("WAV files") + " (*.wav)|*.wav");
            if (picked != null) path = picked;
            scope.Refresh();
        });
        var filename = scope.Text(() => path == null ? L.T("No audio selected") : Path.GetFileName(path), 12, null, Theme.Secondary, wrap: true);
        var start = scope.Bind(Ui.Button(L.T("Start"), () => _ = Start(), accent: true), b => b.IsEnabled = path != null && !playing);
        var setup = scope.Bind(Ui.VStack(8, Ui.HStack(8, Ui.Text(L.T("Compare current EQ with")), compare),
            Ui.HStack(8, Ui.Text(L.T("Trials")), trialsBox), Ui.HStack(8, picker, filename.Filling()), start),
            control => control.Visibility = playing || test?.Finished == true ? Visibility.Collapsed : Visibility.Visible);
        var status = scope.Text(() => error ?? (test?.Finished == true
            ? L.F("%d of %d correct · %.2f%% chance of this score or better by guessing.",
                test.Correct, test.Count, 100 * AbxTest.ChanceAtLeast(test.Correct, test.Count))
            : playback != null ? L.F("Trial %d of %d · Playing %@", test!.Answered + 1, test.Count, playingLabel ?? "A")
            : playing ? L.T("Preparing the audio…") : ""), 13, null, Theme.Secondary, wrap: true);
        var listen = scope.Bind(Ui.VStack(10,
            Ui.HStack(8, Ui.Button("A", () => Listen("A")), Ui.Button("B", () => Listen("B")), Ui.Button("X", () => Listen("X"))),
            Ui.HStack(8, scope.Bind(Ui.Button(L.T("X is A"), () => Answer(false)), b => b.IsEnabled = heardX),
                scope.Bind(Ui.Button(L.T("X is B"), () => Answer(true)), b => b.IsEnabled = heardX))),
            control => control.Visibility = playback != null && test?.Finished != true ? Visibility.Visible : Visibility.Collapsed);

        Content = Ui.VStack(13,
            Ui.Caption(L.T("Pause other audio and turn the volume down. The test loops up to 12 seconds of a local WAV, with the EQ curves matched in level and Tapline’s other effects bypassed.")),
            setup, status, listen, Ui.Button(L.T("Close"), Close).Right()).Margin(20, 18, 20, 18);
        model.Changed += DeviceChanged;
        Closed += (_, _) =>
        {
            closed = true;
            model.Changed -= DeviceChanged;
            cancel.Cancel();
            if (!playing) cancel.Dispose();
        };
    }

    private void DeviceChanged()
    {
        if (model.CurrentOutput != output) Close();
    }

    private async Task Start()
    {
        if (path is not { } file || playing) return;
        playing = true;
        error = null;
        var source = selected.Settings;
        var phase = current.FilterPhase;
        var token = cancel.Token;
        scope.Refresh();
        try
        {
            // Prepare before bypassing APO so the current configuration stays live during rendering.
            var pair = await Task.Run(() => AbxTest.Render(ReadExcerpt(file, output.SampleRate), output.SampleRate, phase, current, source), token);
            token.ThrowIfCancellationRequested();
            await StereoPreview.Run(model, output, async (device, rate) =>
            {
                if (rate != output.SampleRate) throw new InvalidOperationException(L.T("The output sample rate changed. Start the audio test again."));
                test = new AbxTest(trials);
                var loop = new Loop(pair.A, pair.B, rate);
                playback = loop;
                heardX = false;
                playingLabel = "A";
                scope.Refresh();
                await StereoPreview.Play(device, loop, token);
                if (!token.IsCancellationRequested) throw new IOException(L.T("Audio playback stopped before the test finished."));
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            CrashLog.Write(e);
            error = e.Message;
        }
        finally
        {
            playback = null;
            playing = false;
            if (closed) cancel.Dispose();
            if (IsVisible) scope.Refresh();
        }
    }

    private void Listen(string kind)
    {
        if (playback == null || test == null || test.Finished) return;
        playback.PlayB = kind == "B" || kind == "X" && test.XIsB;
        playingLabel = kind;
        heardX |= kind == "X";
        scope.Refresh();
    }

    private void Answer(bool b)
    {
        if (test == null || !heardX) return;
        test.Answer(b);
        heardX = false;
        if (test.Finished) cancel.Cancel();
        else Listen("A");
        scope.Refresh();
    }

    private static float[] ReadExcerpt(string file, int rate)
    {
        using var reader = new WaveFileReader(file);
        if (reader.WaveFormat.Channels is not (1 or 2)) throw new IOException(L.T("Choose a mono or stereo WAV file."));
        ISampleProvider source = reader.ToSampleProvider();
        if (source.WaveFormat.Channels == 1) source = new MonoToStereoSampleProvider(source);
        if (source.WaveFormat.SampleRate != rate) source = new WdlResamplingSampleProvider(source, rate);
        var data = new float[rate * 2 * 12];
        int position = 0;
        while (position < data.Length)
        {
            int read = source.Read(data, position, data.Length - position);
            if (read <= 0) break;
            position += read;
        }
        if (position < 2 * rate) throw new IOException(L.T("Choose at least one second of audio."));
        for (int i = 0; i < position; i++) data[i] = float.IsFinite(data[i]) ? Math.Clamp(data[i], -1, 1) : 0;
        return data[..(position / 2 * 2)];
    }

    private sealed class Loop(float[] a, float[] b, int rate) : ISampleProvider
    {
        private int index;
        private float mix;
        private volatile bool playB;
        public bool PlayB { set => playB = value; }
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            float target = playB ? 1 : 0;
            float step = 1f / Math.Max(1, rate * 0.015f);
            for (int i = 0; i < count; i += 2)
            {
                mix += Math.Clamp(target - mix, -step, step);
                buffer[offset + i] = a[index] * (1 - mix) + b[index] * mix;
                buffer[offset + i + 1] = a[index + 1] * (1 - mix) + b[index + 1] * mix;
                index += 2;
                if (index == a.Length) index = 0;
            }
            return count;
        }
    }
}
