using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Concentus;
using Concentus.Enums;

namespace ChatOnLAN;

public record VoiceParticipant(Guid Id, string Nickname, bool Speaking, double Volume);

/// <summary>One ephemeral voice session. Audio packets and decoded samples remain in memory.</summary>
public sealed class VoiceRoom : IAsyncDisposable
{
    public const int SampleRate = 48000;
    public const int FrameSize = SampleRate / 50;
    private const int HeaderSize = 58;
    private const int MaxOpusSize = 1275;
    private const uint Magic = 0x564C4F43; // COLV, little-endian
    private readonly LanEngine network;
    private readonly Settings settings;
    private readonly Guid session = Guid.NewGuid();
    private readonly UdpClient socket;
    private readonly CancellationTokenSource stop = new();
    private readonly object gate = new();
    private readonly Dictionary<Guid, RemoteVoice> remotes = new();
    private readonly Queue<short[]> cues = new();
    private readonly IOpusEncoder encoder;
    private Task? receive;
    private uint sequence;
    private long localSpeakingUntil;
    private bool joined;
    private bool disposed;
    private bool muted;
    private bool deafened;
    private bool pushToTalk;
    private bool talkHeld;

    public event Action? ParticipantsChanged;
    public event Action<bool>? MembershipCue;
    public VoiceRoom(LanEngine network, Settings settings)
    {
        this.network = network;
        this.settings = settings;
        pushToTalk = settings.PushToTalk;
        encoder = OpusCodecFactory.CreateEncoder(SampleRate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        encoder.Bitrate = 64000;
        encoder.Complexity = 5;
        encoder.UseInbandFEC = true;
        encoder.PacketLossPercent = 5;
        try
        {
            socket = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            socket.Client.SendTimeout = 50;
        }
        catch { encoder.Dispose(); throw; }
    }

    public bool Muted { get { lock (gate) return muted; } set { lock (gate) { muted = value; if (value) localSpeakingUntil = 0; } } }
    public bool Deafened { get { lock (gate) return deafened; } set { lock (gate) { deafened = value; if (value) cues.Clear(); } } }
    public bool PushToTalk { get { lock (gate) return pushToTalk; } set { lock (gate) { pushToTalk = value; talkHeld = false; if (value) localSpeakingUntil = 0; } } }
    public bool TalkHeld { get { lock (gate) return talkHeld; } set { lock (gate) { talkHeld = value; if (pushToTalk && !value) localSpeakingUntil = 0; } } }
    public bool CanTransmit { get { lock (gate) return joined && !muted && (!pushToTalk || talkHeld); } }

    public IReadOnlyList<VoiceParticipant> Participants
    {
        get
        {
            lock (gate)
            {
                if (!joined) return [];
                var now = Environment.TickCount64;
                return remotes.Values.Select(p => new VoiceParticipant(p.Peer.Id, p.Peer.Nickname,
                    p.SpeakingUntil > now, Volume(p.Peer.Id)))
                    .Prepend(new VoiceParticipant(settings.Id, settings.Nickname, localSpeakingUntil > now, 1))
                    .ToArray();
            }
        }
    }

    public double Volume(Guid id) => settings.VoiceVolumes.TryGetValue(id, out var value) && double.IsFinite(value)
        ? Math.Clamp(value, 0, 2) : 1;

    public void SetVolume(Guid id, double value)
    {
        if (double.IsFinite(value)) settings.VoiceVolumes[id] = Math.Clamp(value, 0, 2);
    }

    public void Start()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (joined) return;
            joined = true;
            network.PeersChanged += RefreshPeers;
            receive = ReceiveLoop();
        }
        RefreshPeers(notify: false);
        network.SetVoicePresence(((IPEndPoint)socket.Client.LocalEndPoint!).Port, session);
        ParticipantsChanged?.Invoke();
    }

    private void RefreshPeers() => RefreshPeers(notify: true);
    private void RefreshPeers(bool notify)
    {
        int added = 0, removed = 0;
        bool changed = false;
        lock (gate)
        {
            if (!joined) return;
            var active = network.Peers.Where(p => p.VoicePort > 0 && p.VoiceSession != Guid.Empty).ToDictionary(p => p.Id);
            foreach (var id in remotes.Keys.ToArray())
            {
                if (!active.TryGetValue(id, out var peer) || remotes[id].Peer.VoiceSession != peer.VoiceSession)
                {
                    remotes[id].Dispose();
                    remotes.Remove(id);
                    removed++;
                    changed = true;
                }
            }
            foreach (var peer in active.Values)
            {
                if (!remotes.TryGetValue(peer.Id, out var remote))
                {
                    remotes.Add(peer.Id, new RemoteVoice(peer));
                    added++;
                    changed = true;
                }
                else
                {
                    changed |= remote.Peer.Nickname != peer.Nickname;
                    remote.UpdatePeer(peer);
                }
            }
        }
        if (notify)
        {
            if (removed > 0) MembershipCue?.Invoke(false);
            if (added > 0) MembershipCue?.Invoke(true);
        }
        if (changed) ParticipantsChanged?.Invoke();
    }

    public bool SendFrame(ReadOnlySpan<short> pcm)
    {
        if (pcm.Length != FrameSize) throw new ArgumentException("Expected 20 ms of mono PCM.", nameof(pcm));
        lock (gate)
        {
            if (!joined) return false;
            uint frameNumber = sequence++;
            if (muted || (pushToTalk && !talkHeld)) return false;
            long energy = 0;
            foreach (var sample in pcm) energy += (long)sample * sample;
            bool speaking = energy > (long)FrameSize * 300 * 300;
            if (speaking) localSpeakingUntil = Environment.TickCount64 + 350;

            Span<byte> packet = stackalloc byte[HeaderSize + MaxOpusSize];
            int length = encoder.Encode(pcm, FrameSize, packet[HeaderSize..], MaxOpusSize);
            BinaryPrimitives.WriteUInt32LittleEndian(packet, Magic);
            packet[4] = 1;
            packet[5] = speaking ? (byte)1 : (byte)0;
            settings.Id.TryWriteBytes(packet[6..22]);
            session.TryWriteBytes(packet[22..38]);
            BinaryPrimitives.WriteUInt32LittleEndian(packet[54..58], frameNumber);

            foreach (var remote in remotes.Values)
            {
                remote.Peer.VoiceSession.TryWriteBytes(packet[38..54]);
                try
                {
                    socket.Client.SendTo(packet[..(HeaderSize + length)], SocketFlags.None,
                        new IPEndPoint(remote.Peer.Address, remote.Peer.VoicePort));
                }
                catch (SocketException) { }
            }
            return true;
        }
    }

    private async Task ReceiveLoop()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var datagram = await socket.ReceiveAsync(stop.Token).ConfigureAwait(false);
                AcceptPacket(datagram.Buffer, datagram.RemoteEndPoint);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException) when (!stop.IsCancellationRequested) { await Task.Delay(20, stop.Token).ConfigureAwait(false); }
        }
    }

    private void AcceptPacket(byte[] packet, IPEndPoint source)
    {
        if (packet.Length <= HeaderSize || packet.Length > HeaderSize + MaxOpusSize ||
            BinaryPrimitives.ReadUInt32LittleEndian(packet) != Magic || packet[4] != 1 ||
            new Guid(packet.AsSpan(38, 16)) != session) return;

        var sender = new Guid(packet.AsSpan(6, 16));
        var senderSession = new Guid(packet.AsSpan(22, 16));
        var number = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(54, 4));
        lock (gate)
        {
            if (!joined || !remotes.TryGetValue(sender, out var remote) ||
                remote.Peer.VoiceSession != senderSession || remote.Peer.VoicePort != source.Port ||
                !remote.KnowsAddress(source.Address)) return;
            remote.Add(number, packet[HeaderSize..], packet[5] == 1);
        }
    }

    public void QueueCue(bool arrival)
    {
        lock (gate)
        {
            if (!joined || deafened || !settings.VoiceNotifications) return;
            foreach (var frame in VoiceCue.Frames(arrival))
            {
                if (cues.Count >= 30) cues.Dequeue();
                cues.Enqueue(frame);
            }
        }
    }

    public short[] MixFrame()
    {
        var result = new short[FrameSize];
        lock (gate)
        {
            if (!joined) return result;
            Span<float> mixed = stackalloc float[FrameSize];
            mixed.Clear();
            Span<short> decoded = stackalloc short[FrameSize];
            foreach (var remote in remotes.Values)
            {
                decoded.Clear();
                remote.Read(decoded);
                if (deafened) continue;
                float gain = (float)Volume(remote.Peer.Id);
                for (int i = 0; i < FrameSize; i++) mixed[i] += decoded[i] * gain;
            }
            if (!settings.VoiceNotifications) cues.Clear();
            if (!deafened && cues.TryDequeue(out var cue))
                for (int i = 0; i < FrameSize; i++) mixed[i] += cue[i];
            for (int i = 0; i < FrameSize; i++)
                result[i] = (short)Math.Clamp(mixed[i], short.MinValue, short.MaxValue);
        }
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (joined)
            {
                joined = false;
                network.PeersChanged -= RefreshPeers;
                network.SetVoicePresence(0, Guid.Empty);
            }
            foreach (var remote in remotes.Values) remote.Dispose();
            remotes.Clear();
            cues.Clear();
            encoder.Dispose();
            stop.Cancel();
            socket.Dispose();
        }
        if (receive is not null)
        {
            try { await receive.ConfigureAwait(false); }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
        stop.Dispose();
    }

    private sealed class RemoteVoice : IDisposable
    {
        private const int BufferLimit = 12;
        private const int InitialFrames = 3;
        private readonly SortedDictionary<uint, byte[]> pending = new();
        private readonly IOpusDecoder decoder = OpusCodecFactory.CreateDecoder(SampleRate, 1);
        private uint next;
        private uint latest;
        private bool hasLatest;
        private uint minimumSequence;
        private bool hasMinimum;
        private bool playing;
        private int misses;
        private long lastPacket;
        private readonly HashSet<IPAddress> addresses = new();
        public Peer Peer { get; private set; }
        public long SpeakingUntil { get; private set; }

        public RemoteVoice(Peer peer)
        {
            Peer = peer;
            addresses.Add(peer.Address);
        }
        public void UpdatePeer(Peer peer)
        {
            Peer = peer;
            addresses.Add(peer.Address);
        }
        public bool KnowsAddress(IPAddress address) => addresses.Contains(address);

        public void Add(uint number, byte[] payload, bool speaking)
        {
            long now = Environment.TickCount64;
            if (hasMinimum && number < minimumSequence) return;
            if (hasLatest && number <= latest && (now - lastPacket > 250 || pending.Count >= BufferLimit)) return;
            if (now - lastPacket > 250 || (playing && number > next + BufferLimit) || pending.Count >= BufferLimit)
            {
                pending.Clear();
                decoder.ResetState();
                playing = false;
                misses = 0;
                if (hasLatest) { minimumSequence = number; hasMinimum = true; }
            }
            if (!pending.TryAdd(number, payload)) return;
            if (!hasLatest || number > latest) latest = number;
            hasLatest = true;
            lastPacket = now;
            if (speaking) SpeakingUntil = now + 350;
        }

        public void Read(Span<short> pcm)
        {
            if (!playing)
            {
                if (pending.Count == 0 || (pending.Count < InitialFrames && Environment.TickCount64 - lastPacket < 60)) return;
                next = pending.First().Key;
                playing = true;
                misses = 0;
            }
            try
            {
                if (pending.Remove(next, out var payload))
                {
                    decoder.Decode(payload, pcm, FrameSize, false);
                    misses = 0;
                }
                else if (++misses <= 3)
                {
                    if (pending.TryGetValue(next + 1, out var following)) decoder.Decode(following, pcm, FrameSize, true);
                    else decoder.Decode(ReadOnlySpan<byte>.Empty, pcm, FrameSize, false);
                }
                else
                {
                    playing = false;
                    decoder.ResetState();
                }
            }
            catch (Exception ex) when (ex is ArgumentException or OpusException)
            {
                pcm.Clear();
                playing = false;
                decoder.ResetState();
            }
            minimumSequence = ++next;
            hasMinimum = true;
        }
        public void Dispose() => decoder.Dispose();
    }
}

public static class VoiceCue
{
    // Short, distinct synthetic notification tones, never written to disk.
    public static IEnumerable<short[]> Frames(bool arrival)
    {
        for (int frame = 0; frame < 8; frame++)
        {
            var samples = new short[VoiceRoom.FrameSize];
            double hz = (frame < 4) == arrival ? 520 : 780;
            for (int i = 0; i < samples.Length; i++)
            {
                int position = (frame % 4) * samples.Length + i;
                int duration = 4 * samples.Length;
                double envelope = Math.Min(1, Math.Min(position, duration - position) / 100.0);
                samples[i] = (short)(2500 * envelope * Math.Sin(2 * Math.PI * hz * position / VoiceRoom.SampleRate));
            }
            yield return samples;
        }
    }
}
