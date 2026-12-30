using ChatOnLAN;
using System.Net;
using System.Net.Sockets;

internal static class VoiceIntegration
{
    internal static async Task Run()
    {
        CheckDsp();
        var old = new Hello(1, Guid.NewGuid(), "peer", 1234, 4444, Guid.NewGuid(), Sequence: 20, Started: 1);
        var restarted = old with { Port = 1235, Started = 2, Sequence = 1, VoicePort = 0, VoiceSession = Guid.Empty };
        Check(!LanEngine.IsStale(restarted, old) && LanEngine.IsStale(old, restarted) &&
            LanEngine.IsStale(restarted, restarted) && LanEngine.IsStale(restarted, restarted with { Leaving = true }),
            "doublons et annonces vocales retardees apres redemarrage ou sortie");
        var legacy = System.Text.Json.JsonSerializer.Deserialize<Hello>("{\"Version\":1,\"Id\":\"00000000-0000-0000-0000-000000000001\",\"Nickname\":\"V0.1\",\"Port\":45732}");
        Check(legacy is { VoicePort: 0 } && legacy.VoiceSession == Guid.Empty, "annonces V0.1 compatibles");

        var folder = Path.Combine(Path.GetTempPath(), "ChatOnLAN-voice-" + Guid.NewGuid());
        Directory.CreateDirectory(folder);
        var legacyPath = Path.Combine(folder, "legacy.json");
        var legacyId = Guid.NewGuid();
        File.WriteAllText(legacyPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            Id = legacyId, Nickname = "V0.1", Sound = false, Visual = true, Startup = false
        }));
        var migrated = Settings.Load(legacyPath);
        Check(migrated.Id == legacyId && migrated.Nickname == "V0.1" && !migrated.Sound &&
            migrated.Visual && !migrated.Startup && migrated.VoiceNotifications &&
            !migrated.PushToTalk && migrated.VoiceVolumes.IsEmpty, "migration des parametres Windows V0.1");
        var settings = Enumerable.Range(1, 3).Select(i => new Settings { Nickname = $"Voice {i}", VoiceNotifications = false }).ToArray();
        int port;
        using (var socket = new UdpClient(0)) port = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        var stores = Enumerable.Range(1, 3).Select(i => new MessageStore(Path.Combine(folder, $"{i}.db"))).ToArray();
        var engines = settings.Select((s, i) => new LanEngine(s, stores[i], port)).ToArray();
        var rooms = new List<VoiceRoom>();
        try
        {
            foreach (var engine in engines) engine.Start();
            await Wait(() => engines.All(e => e.Peers.Count == 2), "decouverte de trois pairs");

            Check(engines.All(e => e.Peers.All(p => p.VoicePort == 0)), "aucune adhesion automatique");
            foreach (var (engine, index) in engines.Select((e, i) => (e, i)))
            {
                var room = new VoiceRoom(engine, settings[index]);
                rooms.Add(room);
                room.Start();
            }
            await Wait(() => rooms.All(r => r.Participants.Count == 3), "trois participants vocaux simultanes");

            var samples = new[] { TestFrame(310), TestFrame(470), TestFrame(690) };
            var received = new bool[3];
            for (int frame = 0; frame < 24; frame++)
            {
                await Task.WhenAll(rooms.Select((room, i) => Task.Run(() => room.SendFrame(samples[i]))));
                await Task.Delay(20);
                for (int i = 0; i < rooms.Count; i++)
                    received[i] |= Rms(rooms[i].MixFrame()) > 100;
            }
            Check(received.All(x => x), "mixage Opus bidirectionnel sur trois participants");
            Check(rooms.All(r => r.Participants.All(p => p.Speaking)), "indicateurs de parole simultanes");

            var receiver = rooms[2];
            receiver.SetVolume(settings[0].Id, 0);
            receiver.SetVolume(settings[1].Id, 0);
            Check(receiver.MixFrame().All(s => s == 0), "volume individuel zero sur deux participants");
            receiver.SetVolume(settings[0].Id, 1);
            bool audible = false;
            for (int i = 0; i < 10; i++)
            {
                rooms[0].SendFrame(samples[0]);
                rooms[1].SendFrame(samples[1]);
                await Task.Delay(20);
                audible |= Rms(receiver.MixFrame()) > 100;
            }
            Check(audible && receiver.Volume(settings[1].Id) == 0, "volume independant du participant actif");
            receiver.SetVolume(settings[0].Id, 0);
            receiver.SetVolume(settings[1].Id, 1);
            audible = false;
            for (int i = 0; i < 10; i++)
            {
                rooms[0].SendFrame(samples[0]);
                rooms[1].SendFrame(samples[1]);
                await Task.Delay(20);
                audible |= Rms(receiver.MixFrame()) > 100;
            }
            Check(audible && receiver.Volume(settings[0].Id) == 0, "volume independant du second participant");
            receiver.SetVolume(settings[0].Id, 1);

            receiver.Deafened = true;
            bool silent = true;
            for (int i = 0; i < 6; i++)
            {
                rooms[0].SendFrame(samples[0]);
                await Task.Delay(20);
                silent &= receiver.MixFrame().All(s => s == 0);
            }
            Check(silent, "ecoute coupee");
            receiver.Deafened = false;
            receiver.SetVolume(settings[1].Id, 1);

            rooms[0].Muted = true;
            Check(!rooms[0].CanTransmit && !rooms[0].SendFrame(samples[0]), "micro coupe");
            rooms[0].Muted = false;
            rooms[0].PushToTalk = true;
            Check(!rooms[0].SendFrame(samples[0]), "PTT au repos");
            rooms[0].TalkHeld = true;
            Check(rooms[0].SendFrame(samples[0]), "PTT enfonce");
            rooms[0].TalkHeld = false;
            Check(!rooms[0].SendFrame(samples[0]), "PTT relache");
            rooms[0].PushToTalk = false;

            var text = engines[0].Send("Texte pendant la conversation vocale\n\tTest");
            await Wait(() => stores.All(s => s.Read().Any(m => m.Id == text.Id)), "messagerie ecrite pendant le vocal");
            Check(stores.All(s => s.Read().Count == 1), "aucun paquet vocal dans SQLite");

            int exits = 0, arrivals = 0;
            rooms[0].MembershipCue += joined => { if (joined) Interlocked.Increment(ref arrivals); else Interlocked.Increment(ref exits); };
            await rooms[1].DisposeAsync();
            await Wait(() => rooms[0].Participants.Count == 2 && rooms[2].Participants.Count == 2 && Volatile.Read(ref exits) > 0, "depart du salon et notification");
            rooms[1] = new VoiceRoom(engines[1], settings[1]);
            rooms[1].Start();
            await Wait(() => rooms.All(r => r.Participants.Count == 3) && Volatile.Read(ref arrivals) > 0, "reconnexion vocale et notification");
            for (int cycle = 2; cycle <= 4; cycle++)
            {
                await rooms[1].DisposeAsync();
                await Wait(() => rooms[0].Participants.Count == 2 && rooms[2].Participants.Count == 2, "depart unique");
                rooms[1] = new VoiceRoom(engines[1], settings[1]);
                rooms[1].Start();
                rooms[1].Start();
                await Wait(() => rooms.All(r => r.Participants.Count == 3 &&
                    r.Participants.Select(p => p.Id).Distinct().Count() == 3), "trois identites uniques");
            }
            await Task.Delay(3500);
            Check(arrivals == 4 && exits == 4, "quatre cycles volontaires sans transition supplementaire");
            bool rejoinedAudio = false;
            for (int i = 0; i < 15; i++)
            {
                rooms[1].SendFrame(samples[1]);
                await Task.Delay(20);
                rejoinedAudio |= Rms(rooms[0].MixFrame()) > 100;
            }
            Check(rejoinedAudio, "reception Opus apres reconnexion");
            Check(settings.All(s => !s.PushToTalk && !s.VoiceNotifications), "parametres independants des commandes de session");
            receiver.SetVolume(settings[0].Id, 0);
            receiver.SetVolume(settings[1].Id, 0);
            receiver.QueueCue(true);
            Check(receiver.MixFrame().All(s => s == 0), "notifications vocales desactivees");
            settings[2].VoiceNotifications = true;
            receiver.QueueCue(true);
            Check(Rms(receiver.MixFrame()) > 100, "notification vocale activee");
            settings[2].VoiceNotifications = false;
            Check(receiver.MixFrame().All(s => s == 0), "arret immediat des notifications vocales");
            var path = Path.Combine(folder, "settings.json");
            settings[2].VoiceNotifications = true;
            settings[2].PushToTalk = true;
            settings[2].Microphone = "micro|1";
            settings[2].Speakers = "speaker|1";
            receiver.SetVolume(settings[0].Id, 0.4);
            settings[2].Save(path);
            var loaded = Settings.Load(path);
            Check(loaded.VoiceNotifications && loaded.PushToTalk && loaded.Microphone == "micro|1" &&
                loaded.Speakers == "speaker|1" && loaded.VoiceVolumes[settings[0].Id] == 0.4, "persistance des parametres audio");

            Check(!VoiceCue.Frames(true).SelectMany(f => f).SequenceEqual(VoiceCue.Frames(false).SelectMany(f => f)),
                "sons distincts pour arrivee et depart");
        }
        finally
        {
            foreach (var room in rooms) await room.DisposeAsync();
            foreach (var engine in engines) await engine.DisposeAsync();
        }
    }

    private static void CheckDsp()
    {
        // Exercise the real native DSP with a synthetic far-end echo and independent noise.
        using var dsp = new VoiceDsp();
        using var withoutReference = new VoiceDsp();
        var random = new Random(11);
        var delay = new Queue<short[]>();
        double before = 0, after = 0, withoutEcho = 0;
        for (int i = 0; i < 250; i++)
        {
            var far = Enumerable.Range(0, VoiceRoom.FrameSize).Select(n =>
            {
                double phase = 2 * Math.PI * (120 + i % 23 * 11) * n / VoiceRoom.SampleRate;
                return (short)(4000 * (Math.Sin(phase) + 0.35 * Math.Sin(2 * phase)) + random.Next(-900, 901));
            }).ToArray();
            delay.Enqueue(far);
            var echo = delay.Count > 2 ? delay.Dequeue() : new short[VoiceRoom.FrameSize];
            var near = echo.Select(s => (short)(s * 0.6 + random.Next(-150, 151))).ToArray();
            dsp.Playback(far);
            var cleaned = dsp.Capture(near);
            withoutReference.Playback(new short[VoiceRoom.FrameSize]);
            var denoisedOnly = withoutReference.Capture(near);
            if (i > 200)
            {
                before += Rms(near);
                after += Rms(cleaned);
                withoutEcho += Rms(denoisedOnly);
            }
        }
        Check(after < before * 0.8 && after < withoutEcho * 0.8, $"annulation echo SpeexDSP avec reference ({after / before:P0} RMS, sans reference {withoutEcho / before:P0})");
        using var denoise = new VoiceDsp();
        before = after = 0;
        for (int i = 0; i < 200; i++)
        {
            var noise = Enumerable.Range(0, VoiceRoom.FrameSize).Select(_ => (short)random.Next(-600, 601)).ToArray();
            denoise.Playback(new short[VoiceRoom.FrameSize]);
            var cleaned = denoise.Capture(noise);
            if (i > 150) { before += Rms(noise); after += Rms(cleaned); }
        }
        Check(after < before * 0.95, $"reduction du bruit ({after / before:P0} RMS residuel)");
        using var speechDsp = new VoiceDsp();
        before = after = 0;
        for (int frame = 0; frame < 100; frame++)
        {
            // A varying, voiced synthetic signal is preserved with no far-end signal.
            int frequency = 120 + frame % 17 * 13;
            var voiced = Enumerable.Range(0, VoiceRoom.FrameSize).Select(i =>
            {
                double phase = 2 * Math.PI * frequency * i / VoiceRoom.SampleRate;
                return (short)(4000 * (Math.Sin(phase) + 0.4 * Math.Sin(2 * phase)));
            }).ToArray();
            speechDsp.Playback(new short[VoiceRoom.FrameSize]);
            var cleaned = speechDsp.Capture(voiced);
            if (frame > 50) { before += Rms(voiced); after += Rms(cleaned); }
        }
        Check(after > before * 0.1, $"signal proche conserve ({after / before:P0} RMS)");
        var inputs = AudioDevices.Inputs("Default");
        var outputs = AudioDevices.Outputs("Default");
        Check(inputs.Count >= 1 && outputs.Count >= 1 && inputs[0].Number == -1 && outputs[0].Number == -1,
            "enumeration des peripheriques Windows");
    }

    private static short[] TestFrame(int hz) => Enumerable.Range(0, VoiceRoom.FrameSize)
        .Select(i => (short)(5000 * Math.Sin(2 * Math.PI * hz * i / VoiceRoom.SampleRate))).ToArray();
    private static double Rms(short[] pcm) => Math.Sqrt(pcm.Select(s => (double)s * s).Average());

    private static async Task Wait(Func<bool> condition, string name)
    {
        for (int i = 0; i < 150 && !condition(); i++) await Task.Delay(100);
        Check(condition(), name);
    }

    private static void Check(bool success, string name)
    {
        if (!success) throw new InvalidOperationException(name);
        Console.WriteLine("OK " + name);
    }
}
