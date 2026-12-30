using System.Reflection;
using NAudio.Wave;

namespace ChatOnLAN;

/// <summary>Files embedded in the application assembly, including in a single-file publish.</summary>
public static class AppAssets
{
    private const string Prefix = "ChatOnLAN.Assets.";
    private static readonly Assembly Assembly = typeof(AppAssets).Assembly;
    private static readonly string[] Names = Assembly.GetManifestResourceNames();

    public static IReadOnlyList<string> AudioFiles => Names
        .Where(name => name.StartsWith(Prefix, StringComparison.Ordinal) && name.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
        .Select(name => name[Prefix.Length..].Replace('\\', '/')).ToArray();

    public static Stream OpenAudio(string relativePath)
    {
        string normalized = relativePath.Replace('\\', '/');
        string? resource = Names.FirstOrDefault(name => name.StartsWith(Prefix, StringComparison.Ordinal) &&
            name.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) &&
            name[Prefix.Length..].Replace('\\', '/').Equals(normalized, StringComparison.OrdinalIgnoreCase));
        return resource is null ? throw new FileNotFoundException(relativePath) : OpenResource(resource);
    }

    public static Stream OpenIcon() => OpenResource(Prefix + "icone.ico");
    public static Stream OpenIconPng() => OpenResource(Prefix + "icone.png");

    private static Stream OpenResource(string name) =>
        Assembly.GetManifestResourceStream(name) ?? throw new FileNotFoundException(name);
}

internal sealed class RemoteCueAudio
{
    private CancellationTokenSource? active;

    internal async Task PlayAsync(Settings settings, Func<bool> canPlay)
    {
        if (!settings.Sound || !canPlay() || active is not null) return;
        using var cancellation = new CancellationTokenSource();
        active = cancellation;
        try
        {
            using var source = AppAssets.OpenAudio("cri.mp3");
            using var reader = new Mp3FileReader(source);
            using var output = new WaveOutEvent
            {
                DeviceNumber = AudioDevices.OutputNumber(settings.Speakers),
                DesiredLatency = 80
            };
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            output.PlaybackStopped += (_, _) => completed.TrySetResult();
            output.Init(reader);
            if (!settings.Sound || !canPlay()) return;
            output.Play();
            await completed.Task.WaitAsync(cancellation.Token);
        }
        catch (Exception ex) when (ex is IOException or NAudio.MmException or InvalidOperationException or
            OperationCanceledException or NotSupportedException or FormatException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
        finally
        {
            active = null;
        }
    }

    internal void Stop() => active?.Cancel();
}
