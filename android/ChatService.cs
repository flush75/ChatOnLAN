using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.Net.Wifi;
using Android.OS;
using static ChatOnLAN.AndroidApp.Texts;

namespace ChatOnLAN.AndroidApp;

internal sealed class ChatSession
{
    private static readonly object Gate = new();
    private static ChatSession? instance;
    internal static ChatSession Get(Context context)
    {
        lock (Gate) return instance ??= new ChatSession(context.ApplicationContext!);
    }

    private readonly string settingsPath;
    private readonly ISharedPreferences preferences;
    internal Settings Settings { get; }
    internal MessageStore Store { get; }
    internal LanEngine? Engine { get; private set; }
    private volatile bool reading;
    internal bool Reading { get => reading; set => reading = value; }
    internal int Unread { get; private set; }
    internal event Action? Changed;
    internal event Action<Message>? Incoming;

    private ChatSession(Context context)
    {
        var folder = context.FilesDir!.AbsolutePath;
        settingsPath = Path.Combine(folder, "settings.json");
        Settings = Settings.Load(settingsPath);
        if (!File.Exists(settingsPath)) Settings.Nickname = Build.Model ?? "Android";
        Settings.Save(settingsPath);
        Store = new MessageStore(Path.Combine(folder, "history.db"));
        preferences = context.GetSharedPreferences("chat", FileCreationMode.Private)!;
        Unread = preferences.GetInt("unread", 0);
    }
    internal void Save() => Settings.Save(settingsPath);
    internal void Start()
    {
        lock (Gate)
        {
            if (Engine is not null) return;
            var engine = new LanEngine(Settings, Store);
            engine.Received += OnReceived;
            engine.PeersChanged += OnPeers;
            try { engine.Start(); Engine = engine; }
            catch { engine.DisposeAsync().AsTask().GetAwaiter().GetResult(); throw; }
        }
        Changed?.Invoke();
    }
    internal async Task Stop()
    {
        LanEngine? engine;
        lock (Gate)
        {
            engine = Engine;
            Engine = null;
            if (engine is not null)
            {
                engine.Received -= OnReceived;
                engine.PeersChanged -= OnPeers;
            }
        }
        if (engine is not null) await engine.DisposeAsync();
        Changed?.Invoke();
    }
    private void OnPeers() => Changed?.Invoke();
    private void OnReceived(Message message)
    {
        lock (Gate)
        {
            if (!Reading)
            {
                Unread++;
                preferences.Edit()!.PutInt("unread", Unread)!.Apply();
            }
        }
        Incoming?.Invoke(message);
        Changed?.Invoke();
    }
    internal void MarkRead()
    {
        lock (Gate)
        {
            Unread = 0;
            preferences.Edit()!.PutInt("unread", 0)!.Apply();
        }
    }
    internal void Send(string body)
    {
        lock (Gate)
        {
            if (Engine is not null) Engine.Send(body);
            else Store.Add(new Message(Guid.NewGuid(), Settings.Id, Settings.Nickname,
                LanEngine.Interfaces().FirstOrDefault().Address?.ToString() ?? "127.0.0.1",
                DateTimeOffset.UtcNow, body));
        }
        Changed?.Invoke();
    }
}

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeConnectedDevice)]
public sealed class ChatService : Service
{
    private const int ServiceId = 101;
    private const int MessageId = 102;
    private const string ServiceChannel = "lan-service";
    private const string VisualChannel = "lan-messages";
    private ChatSession? session;
    private NotificationManager? notifications;
    private WifiManager.MulticastLock? multicastLock;
    private PowerManager.WakeLock? wakeLock;
    private ToneGenerator? tone;
    private readonly Handler handler = new(Looper.MainLooper!);
    private bool destroyed;
    internal const string StopAction = "com.chatonlan.app.STOP";
    internal const string ReadAction = "com.chatonlan.app.READ";

    public override IBinder? OnBind(Intent? intent) => null;
    public override void OnCreate()
    {
        base.OnCreate();
        session = ChatSession.Get(this);
        notifications = (NotificationManager)GetSystemService(NotificationService)!;
        var serviceChannel = new NotificationChannel(ServiceChannel, T("service"), NotificationImportance.Low);
        serviceChannel.SetSound(null, null);
        serviceChannel.SetShowBadge(false);
        notifications.CreateNotificationChannel(serviceChannel);
        var visual = new NotificationChannel(VisualChannel, T("visual"), NotificationImportance.High);
        visual.SetSound(null, null);
        visual.EnableVibration(false);
        visual.SetShowBadge(true);
        notifications.CreateNotificationChannel(visual);
        session.Incoming += OnIncoming;
        session.Changed += OnChanged;
    }
    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == StopAction)
        {
            StopSelf();
            return StartCommandResult.NotSticky;
        }
        StartForeground(ServiceId, ServiceNotification());
        if (intent?.Action == ReadAction)
        {
            notifications?.Cancel(MessageId);
        }
        if (multicastLock is null)
        {
            var wifi = (WifiManager)GetSystemService(WifiService)!;
            multicastLock = wifi.CreateMulticastLock("ChatOnLAN.discovery")!;
            multicastLock.SetReferenceCounted(false);
            multicastLock.Acquire();
        }
        if (wakeLock is null)
        {
            var power = (PowerManager)GetSystemService(PowerService)!;
            wakeLock = power.NewWakeLock(WakeLockFlags.Partial, "ChatOnLAN:receive");
            wakeLock!.SetReferenceCounted(false);
            wakeLock.Acquire();
        }
        StartNetwork();
        return StartCommandResult.Sticky;
    }
    private void StartNetwork()
    {
        if (destroyed || session?.Engine is not null) return;
        try { session?.Start(); }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException)
        {
            handler.PostDelayed(StartNetwork, 5000);
        }
    }
    private PendingIntent OpenIntent()
    {
        var intent = new Intent(this, typeof(MainActivity));
        intent.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        intent.PutExtra("open_chat", true);
        return PendingIntent.GetActivity(this, 0, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
    }
    private Notification ServiceNotification()
    {
        var stop = new Intent(this, typeof(ChatService)).SetAction(StopAction);
        var stopIntent = PendingIntent.GetService(this, 1, stop, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
        return new Notification.Builder(this, ServiceChannel)
            .SetSmallIcon(global::Android.Resource.Drawable.IcDialogEmail)
            .SetContentTitle(T("title"))
            .SetContentText(session?.Unread > 0 ? $"{session.Unread} {T("unread")}" : T("service_running"))
            .SetOngoing(true).SetOnlyAlertOnce(true).SetContentIntent(OpenIntent())
            .AddAction(new Notification.Action.Builder(null, T("quit"), stopIntent).Build())
            .Build();
    }
    private void OnChanged() => handler.Post(() =>
    {
        if (!destroyed) notifications?.Notify(ServiceId, ServiceNotification());
    });
    private void OnIncoming(Message message)
    {
        bool reading = session?.Reading == true;
        handler.Post(() =>
        {
            if (destroyed || reading || session is null) return;
            if (session.Settings.Sound)
            {
                try
                {
                    tone ??= new ToneGenerator(global::Android.Media.Stream.Notification, 80);
                    tone.StartTone(Tone.PropBeep, 250);
                }
                catch (Java.Lang.RuntimeException) { }
            }
            if (session.Settings.Visual)
            {
                var notification = new Notification.Builder(this, VisualChannel)
                    .SetSmallIcon(global::Android.Resource.Drawable.IcDialogEmail)
                    .SetContentTitle($"{T("title")} · {session.Unread} {T("unread")}")
                    .SetContentText($"{message.Nickname}: {message.Body}")
                    .SetNumber(session.Unread).SetAutoCancel(true)
                    .SetContentIntent(OpenIntent()).Build();
                notifications?.Notify(MessageId, notification);
            }
        });
    }
    public override void OnDestroy()
    {
        destroyed = true;
        handler.RemoveCallbacksAndMessages(null);
        if (session is not null)
        {
            session.Incoming -= OnIncoming;
            session.Changed -= OnChanged;
            _ = session.Stop();
        }
        if (multicastLock?.IsHeld == true) multicastLock.Release();
        if (wakeLock?.IsHeld == true) wakeLock.Release();
        tone?.Release();
        notifications?.Cancel(MessageId);
        StopForeground(StopForegroundFlags.Remove);
        base.OnDestroy();
    }
}

[BroadcastReceiver(Enabled = true, Exported = false)]
[IntentFilter([Intent.ActionBootCompleted])]
public sealed class BootReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent?.Action != Intent.ActionBootCompleted) return;
        if (ChatSession.Get(context).Settings.Startup)
            context.StartForegroundService(new Intent(context, typeof(ChatService)));
    }
}
