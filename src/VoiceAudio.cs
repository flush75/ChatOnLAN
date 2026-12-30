using System.Runtime.InteropServices;
using NAudio.Wave;
using SpeexDSPSharp.Core;

namespace ChatOnLAN;

public record AudioDevice(string? Key, int Number, string Name)
{
    public override string ToString() => Name;
}

public static class AudioDevices
{
    public static IReadOnlyList<AudioDevice> Inputs(string defaultLabel) =>
        List(WaveInEvent.DeviceCount, i => WaveInEvent.GetCapabilities(i).ProductName, defaultLabel);
    public static IReadOnlyList<AudioDevice> Outputs(string defaultLabel) =>
        List((int)waveOutGetNumDevs(), OutputName, defaultLabel);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OutputCaps
    {
        public ushort ManufacturerId, ProductId;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public uint Formats;
        public ushort Channels, Reserved;
        public uint Support;
    }

    [DllImport("winmm.dll")] private static extern uint waveOutGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint waveOutGetDevCapsW(UIntPtr device, out OutputCaps caps, uint size);

    private static string OutputName(int number)
    {
        uint result = waveOutGetDevCapsW((UIntPtr)(uint)number, out var caps, (uint)Marshal.SizeOf<OutputCaps>());
        if (result != 0) throw new InvalidOperationException($"MMRESULT {result}");
        return caps.Name;
    }

    private static IReadOnlyList<AudioDevice> List(int count, Func<int, string> name, string defaultLabel)
    {
        var devices = new List<AudioDevice> { new(null, -1, defaultLabel) };
        var occurrences = new Dictionary<string, int>();
        for (int i = 0; i < count; i++)
        {
            string product = name(i);
            occurrences.TryGetValue(product, out int occurrence);
            occurrences[product] = ++occurrence;
            devices.Add(new AudioDevice($"{product}|{occurrence}", i, occurrence == 1 ? product : $"{product} ({occurrence})"));
        }
        return devices;
    }

    public static int InputNumber(string? key) => Inputs("").FirstOrDefault(d => d.Key == key)?.Number ?? -1;
    public static int OutputNumber(string? key) => Outputs("").FirstOrDefault(d => d.Key == key)?.Number ?? -1;
}

/// <summary>SpeexDSP echo cancellation and noise reduction on 20 ms frames.</summary>
public sealed class VoiceDsp : IDisposable
{
    private readonly object gate = new();
    private readonly SpeexDSPEchoCanceler echo;
    private readonly SpeexDSPPreprocessor noise;
    private bool disposed;

    public VoiceDsp()
    {
        echo = new SpeexDSPEchoCanceler(VoiceRoom.FrameSize, VoiceRoom.SampleRate * 300 / 1000, use_static: false);
        SpeexDSPPreprocessor? preprocessor = null;
        try
        {
            int rate = VoiceRoom.SampleRate;
            echo.Ctl(EchoCancellationCtl.SPEEX_ECHO_SET_SAMPLING_RATE, ref rate);
            preprocessor = new SpeexDSPPreprocessor(VoiceRoom.FrameSize, VoiceRoom.SampleRate, use_static: false);
            int enabled = 1;
            int attenuation = -25;
            preprocessor.Ctl(PreprocessorCtl.SPEEX_PREPROCESS_SET_DENOISE, ref enabled);
            preprocessor.Ctl(PreprocessorCtl.SPEEX_PREPROCESS_SET_NOISE_SUPPRESS, ref attenuation);
            noise = preprocessor;
        }
        catch
        {
            preprocessor?.Dispose();
            echo.Dispose();
            throw;
        }
    }

    public void Playback(short[] pcm)
    {
        if (pcm.Length != VoiceRoom.FrameSize) throw new ArgumentException("Expected 20 ms of mono PCM.", nameof(pcm));
        lock (gate)
        {
            if (!disposed) echo.EchoPlayback(pcm);
        }
    }

    public short[] Capture(short[] pcm)
    {
        if (pcm.Length != VoiceRoom.FrameSize) throw new ArgumentException("Expected 20 ms of mono PCM.", nameof(pcm));
        var result = new short[VoiceRoom.FrameSize];
        lock (gate)
        {
            if (!disposed)
            {
                echo.EchoCapture(pcm, result);
                noise.Run(result);
            }
        }
        return result;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            noise.Dispose();
            echo.Dispose();
        }
    }
}

/// <summary>Windows capture and playback. The rendered mix is fed back to the echo canceller.</summary>
public sealed class WindowsVoiceAudio : IDisposable
{
    private static readonly WaveFormat Format = new(VoiceRoom.SampleRate, 16, 1);
    private readonly VoiceRoom room;
    private readonly VoiceDsp dsp;
    private readonly WaveInEvent microphone;
    private readonly WaveOutEvent speakers;
    private readonly byte[] captureBuffer = new byte[VoiceRoom.FrameSize * sizeof(short)];
    private int capturedBytes;
    private int disposed;
    public event Action<Exception>? Failed;

    public WindowsVoiceAudio(VoiceRoom room, Settings settings)
    {
        this.room = room;
        int inputNumber = AudioDevices.InputNumber(settings.Microphone);
        int outputNumber = AudioDevices.OutputNumber(settings.Speakers);
        dsp = new VoiceDsp();
        microphone = new WaveInEvent
        {
            DeviceNumber = inputNumber,
            WaveFormat = Format,
            BufferMilliseconds = 20,
            NumberOfBuffers = 3
        };
        speakers = new WaveOutEvent
        {
            DeviceNumber = outputNumber,
            DesiredLatency = 60,
            NumberOfBuffers = 3
        };
        microphone.DataAvailable += Capture;
        microphone.RecordingStopped += (_, e) => ReportFailure(e.Exception);
        speakers.PlaybackStopped += (_, e) => ReportFailure(e.Exception);
    }

    public void Start()
    {
        speakers.Init(new RenderProvider(room, dsp));
        speakers.Play();
        microphone.StartRecording();
    }

    private void Capture(object? sender, WaveInEventArgs e)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        try
        {
            int position = 0;
            while (position < e.BytesRecorded)
            {
                int count = Math.Min(captureBuffer.Length - capturedBytes, e.BytesRecorded - position);
                Buffer.BlockCopy(e.Buffer, position, captureBuffer, capturedBytes, count);
                position += count;
                capturedBytes += count;
                if (capturedBytes == captureBuffer.Length)
                {
                    var pcm = MemoryMarshal.Cast<byte, short>(captureBuffer).ToArray();
                    capturedBytes = 0;
                    room.SendFrame(dsp.Capture(pcm));
                }
            }
        }
        catch (Exception ex) { ReportFailure(ex); }
    }

    private void ReportFailure(Exception? error)
    {
        if (error is not null && Volatile.Read(ref disposed) == 0) Failed?.Invoke(error);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        microphone.DataAvailable -= Capture;
        try { microphone.StopRecording(); }
        finally
        {
            try { microphone.Dispose(); }
            finally
            {
                try { speakers.Dispose(); }
                finally { dsp.Dispose(); }
            }
        }
    }

    public static async Task PlayDepartureAsync(string? speaker)
    {
        try
        {
            var samples = VoiceCue.Frames(false).SelectMany(frame => frame).ToArray();
            using var stream = new RawSourceWaveStream(new MemoryStream(MemoryMarshal.AsBytes(samples.AsSpan()).ToArray()), Format);
            using var output = new WaveOutEvent { DeviceNumber = AudioDevices.OutputNumber(speaker), DesiredLatency = 60 };
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            output.PlaybackStopped += (_, _) => completed.TrySetResult();
            output.Init(stream);
            output.Play();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NAudio.MmException or InvalidOperationException or TimeoutException) { }
    }

    private sealed class RenderProvider(VoiceRoom room, VoiceDsp dsp) : IWaveProvider
    {
        private byte[] frame = [];
        private int offset;
        public WaveFormat WaveFormat => Format;
        public int Read(byte[] buffer, int destinationOffset, int count)
        {
            int done = 0;
            while (done < count)
            {
                if (offset >= frame.Length)
                {
                    var pcm = room.MixFrame();
                    dsp.Playback(pcm);
                    frame = MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray();
                    offset = 0;
                }
                int bytes = Math.Min(count - done, frame.Length - offset);
                Buffer.BlockCopy(frame, offset, buffer, destinationOffset + done, bytes);
                offset += bytes;
                done += bytes;
            }
            return count;
        }
    }
}
