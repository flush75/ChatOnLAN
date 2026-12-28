using ChatOnLAN;
using System.Net;
using System.Net.Sockets;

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
