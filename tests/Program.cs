using ChatOnLAN;
using System.Net;
using System.Net.Sockets;

if (args is ["--signal", var name])
{
    ChatOnLAN.Program.RunOnce(name, () => Environment.ExitCode = 1, () => { });
    return;
}
if (args.Contains("--voice-only")) { await VoiceIntegration.Run(); return; }
if (args.Contains("--events-only")) { await EventIntegration.Run(); return; }
if (args.Contains("--ui-only")) { await UiIntegration.Run(); return; }
var folder = Path.Combine(Path.GetTempPath(), "ChatOnLAN-test-" + Guid.NewGuid());
Directory.CreateDirectory(folder);
var a = new MessageStore(Path.Combine(folder,"a.db"));
var b = new MessageStore(Path.Combine(folder,"b.db"));
var sa = new Settings { Nickname="Alice" };
var sb = new Settings { Nickname="Bob" };
int port;
using (var socket = new UdpClient(0)) port = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    Console.WriteLine("OK " + name);
}
async Task Wait(Func<bool> condition, string name)
{
    for(int i=0;i<100 && !condition();i++) await Task.Delay(200);
    Check(condition(),name);
}
await using var first = new LanEngine(sa,a,port);
first.Start();
var offline = first.Send("  ligne 1\n\tligne 2\n");
await using (var second = new LanEngine(sb,b,port))
{
    second.Send("Bob hors connexion");
    second.Start();
    await Wait(()=>first.Peers.Count==1 && second.Peers.Count==1,"decouverte UDP bidirectionnelle");
    await Wait(()=>a.Read().Count==2 && b.Read().Count==2,"historique initial dans les deux sens");
    Check(b.Read().Single(m=>m.Id==offline.Id).Body==offline.Body,"contenu exact");
    var source = Path.Combine(folder, "source.bin");
    var target = Path.Combine(folder, "target.bin");
    File.WriteAllBytes(source, System.Security.Cryptography.RandomNumberGenerator.GetBytes(150001));
    var offer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var decision = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    second.ChooseDestination = (peer, name, size, token) =>
    {
        offer.TrySetResult(peer.Id == sa.Id && name == "source.bin" && size == 150001);
        return decision.Task;
    };
    var pending = first.SendFileAsync(sb.Id, source);
    Check(await offer.Task.WaitAsync(TimeSpan.FromSeconds(5)), "offre fichier");
    Check(!await first.SendFileAsync(sb.Id, source), "transfert unique");
    decision.SetResult(null);
    Check(!await pending && !File.Exists(target), "refus sans ecriture");
    second.ChooseDestination = (_, _, _, _) => Task.FromResult<string?>(target);
    Check(await first.SendFileAsync(sb.Id, source) &&
        File.ReadAllBytes(source).SequenceEqual(File.ReadAllBytes(target)), "acceptation et contenu binaire exact");
    Check(!await first.SendFileAsync(sb.Id, source), "pas de remplacement");
    first.Send("En ligne");
    await Wait(()=>b.Read().Count==3,"message en ligne");
}
first.Send("Pendant deconnexion");
await using (var second = new LanEngine(sb,b,port))
{
    second.Send("Bob deconnecte");
    second.Start();
    await Wait(()=>a.Read().Count==5 && b.Read().Count==5,"rattrapage apres reconnexion");
    await Task.Delay(6500);
    Check(a.Read().Count==5 && b.Read().Count==5,"aucun doublon apres plusieurs cycles");
    Check(!a.Add(offline),"cle unique SQLite");
    Check(new MessageStore(Path.Combine(folder,"b.db")).Read().Count==5,"persistance");
}
await using (var second = new LanEngine(sb, b, port))
await using (var third = new LanEngine(new Settings { Nickname = "Charlie" }, new MessageStore(Path.Combine(folder, "c.db")), port))
{
    var c = new MessageStore(Path.Combine(folder, "c.db"));
    second.Start();
    third.Start();
    await Wait(() => first.Peers.Count == 2 && second.Peers.Count == 2 && third.Peers.Count == 2, "trois clients fichiers");
    string source = Path.Combine(folder, "pièce jointe.bin");
    var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(2_000_001);
    File.WriteAllBytes(source, bytes);
    var shared = await first.ShareAsync(source, "  légende\n");
    File.Delete(source);
    await Wait(() => b.Read(id: shared.Id).Count == 1 && c.Read(id: shared.Id).Count == 1, "partage au salon");
    var copy = new MessageStore(Path.Combine(folder, "b.db")).Read(id: shared.Id).Single();
    Check(copy == shared && copy.File!.Size == bytes.Length && !File.Exists(b.ContentPath(shared.Id)), "metadonnees SQLite sans contenu automatique");
    var targetB = Path.Combine(folder, "b.bin");
    var targetC = Path.Combine(folder, "c.bin");
    var done = new System.Collections.Concurrent.ConcurrentDictionary<Guid, bool>();
    first.UploadProgress += (_, peer, percent) => { if (percent == 100) done[peer.Id] = true; };
    var results = await Task.WhenAll(second.DownloadAsync(copy, targetB), third.DownloadAsync(c.Read(id: shared.Id).Single(), targetC));
    Check(results.All(v => v) && File.ReadAllBytes(targetB).SequenceEqual(bytes) &&
        File.ReadAllBytes(targetC).SequenceEqual(bytes), "deux telechargements simultanes identiques");
    await Wait(() => done.Count == 2, "progression et confirmation des deux destinataires");
    Check(!await second.DownloadAsync(copy, targetB), "destination existante preservee");
    using var cancel = new CancellationTokenSource();
    var retry = Path.Combine(folder, "retry.bin");
    Check(!await second.DownloadAsync(copy, retry, _ => cancel.Cancel(), cancel.Token) &&
        !File.Exists(retry) && !Directory.EnumerateFiles(folder, "*.part").Any(), "annulation sans residu");
    Check(await second.DownloadAsync(copy, retry), "nouvel essai apres annulation");
    var closing = new LanEngine(new Settings { Nickname = "Closing" }, new MessageStore(Path.Combine(folder, "closing.db")), port);
    closing.Start();
    await Wait(() => closing.Peers.Any(p => p.Id == sa.Id) && first.Peers.Count == 3, "connexion avant fermeture");
    var interrupted = Path.Combine(folder, "interrupted.bin");
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var resume = new ManualResetEventSlim();
    var download = closing.DownloadAsync(copy, interrupted, _ =>
    {
        started.TrySetResult();
        resume.Wait(TimeSpan.FromSeconds(5));
    });
    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var shutdown = closing.DisposeAsync().AsTask();
    await Wait(() => first.Peers.Count == 2, "depart pendant reception");
    resume.Set();
    await shutdown;
    Check(!await download && !File.Exists(interrupted) && !Directory.EnumerateFiles(folder, "*.part").Any(),
        "fermeture sans fichier partiel");
    var mismatch = copy with { File = copy.File! with { Digest = new string('0', 64) } };
    var corrupt = Path.Combine(folder, "corrupt.bin");
    Check(!await third.DownloadAsync(mismatch, corrupt) && !File.Exists(corrupt), "rejet des donnees alterees");
}
using (var android = new UdpClient())
{
    var id = Guid.NewGuid();
    var hello = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, Id = id, Nickname = "Android", Port = 45555 });
    await android.SendAsync(hello, new IPEndPoint(IPAddress.Loopback, port));
    await Wait(() => first.Peers.Any(p => p.Id == id), "annonce Android v0.2");
    await Wait(() => first.Peers.All(p => p.Id != id), "expiration Android sans depart explicite");
}
Check(VoiceRoom.SampleRate == 48000 && VoiceRoom.FrameSize == 960, "Opus HD 20 ms");
await VoiceIntegration.Run();
await EventIntegration.Run();
await UiIntegration.Run();
