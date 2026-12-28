extern alias windows;
extern alias mobile;

using Win = windows::ChatOnLAN;
using Mobile = mobile::ChatOnLAN;
using System.Net;
using System.Net.Sockets;

var folder = Path.Combine(Path.GetTempPath(), "ChatOnLAN-interop-" + Guid.NewGuid());
Directory.CreateDirectory(folder);
var windowsPath = Path.Combine(folder, "windows.db");
var androidPath = Path.Combine(folder, "android.db");
var w = new Win.MessageStore(windowsPath);
var a = new Mobile.MessageStore(androidPath);
var ws = new Win.Settings { Id = Guid.Parse("00000000-0000-0000-0000-000000000001"), Nickname = "Windows" };
var androidSettingsPath = Path.Combine(folder, "android.json");
var original = new Mobile.Settings { Id = Guid.Parse("00000000-0000-0000-0000-000000000002"), Nickname = "Android", Sound = false, Visual = true };
original.Save(androidSettingsPath);
var ms = Mobile.Settings.Load(androidSettingsPath);
Check(ms.Id == original.Id && !ms.Sound && ms.Visual && !ms.Startup, "Parametres persistants");
var old = new Win.Message(Guid.NewGuid(), ws.Id, ws.Nickname, "192.168.1.1", DateTimeOffset.UtcNow.AddMonths(-2), "Ancien");
w.Add(old);
int port;
using (var socket = new UdpClient(0)) port = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
await using var win = new Win.LanEngine(ws, w, port);
win.Start();
var body = "  Unicode : é 👋\n\tIndentation\n";
var first = win.Send(body);
await using (var android = new Mobile.LanEngine(ms, a, port))
{
    var second = android.Send("Android hors connexion");
    android.Start();
    await Wait(() => win.Peers.Count == 1 && android.Peers.Count == 1, "Decouverte entre assemblies independants");
    await Wait(() => a.Read().Count == 3 && w.Read().Count == 3, "Synchronisation initiale Windows/mobile");
    Check(a.Read().Single(m => m.Id == first.Id).Body == body, "Unicode, espaces et lignes");
    Check(w.Read().Single(m => m.Id == second.Id).AuthorId == ms.Id, "Identite Android preservee");
    var cutoff = DateTimeOffset.UtcNow.AddMonths(-1);
    Check(a.Read(before: cutoff).Single().Id == old.Id && a.Read(since: cutoff).Count == 2, "Historique ancien et mois courant");
    android.Send("Message mobile en ligne");
    await Wait(() => w.Read().Count == 4, "Envoi Android vers Windows");
}
win.Send("Windows pendant absence");
await using (var android = new Mobile.LanEngine(ms, new Mobile.MessageStore(androidPath), port))
{
    android.Send("Android apres redemarrage");
    android.Start();
    await Wait(() => a.Read().Count == 6 && w.Read().Count == 6, "Reconnexion et historique dans les deux sens");
    await Task.Delay(6500);
    Check(a.Read().Count == 6 && w.Read().Count == 6, "Sans doublons apres plusieurs cycles");
    Check(a.Read().Select(m => m.Id).SequenceEqual(w.Read().Select(m => m.Id)), "Memes messages, meme ordre");
}
Console.WriteLine("Validation du protocole commun sur hote terminee.");

static void Check(bool success, string label)
{
    if (!success) throw new InvalidOperationException(label);
    Console.WriteLine("OK " + label);
}
static async Task Wait(Func<bool> condition, string label)
{
    for (int i = 0; i < 150 && !condition(); i++) await Task.Delay(200);
    Check(condition(), label);
}
