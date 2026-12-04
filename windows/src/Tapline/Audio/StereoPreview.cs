using NAudio.CoreAudioApi;
using NAudio.Wave;
using Tapline.Infrastructure;
using Tapline.Model;

namespace Tapline.Audio;

/// <summary>Plays the app's test signals on a stereo endpoint, using the same APO bypass as room measurements.</summary>
static class StereoPreview
{
    public static async Task Run(AppModel model, AudioDevice output, Func<MMDevice, int, Task> action, CancellationToken cancel)
    {
        if (!model.CanPreviewStereo) throw new InvalidOperationException(L.T("The audio test needs a stereo output and control of its Equalizer APO configuration."));
        await model.BypassWhile(output, async () =>
        {
            if (model.CurrentOutput != output) throw new InvalidOperationException(L.T("The output device changed. Start the audio test again."));
            using var device = model.Devices.Open(output) ?? throw new InvalidOperationException(L.T("Could not open the output device."));
            int rate;
            using (var client = device.AudioClient)
            {
                var mix = client.MixFormat;
                if (mix.Channels != 2 || mix.SampleRate < 8000)
                    throw new InvalidOperationException(L.T("The audio test needs a stereo output."));
                rate = mix.SampleRate;
            }
            await action(device, rate);
        }, cancel);
    }

    public static async Task Play(MMDevice device, ISampleProvider source, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        using var player = new WasapiOut(device, AudioClientShareMode.Shared, true, 80);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PlaybackStopped += (_, args) =>
        {
            if (args.Exception is { } problem) done.TrySetException(problem);
            else done.TrySetResult();
        };
        player.Init(source.ToWaveProvider());
        player.Play();
        try { await done.Task.WaitAsync(cancel); }
        finally { player.Stop(); }
    }
}
