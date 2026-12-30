using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using System.Reflection;

namespace ChatOnLAN;

static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        string name = @"Local\ChatOnLAN." + identity.User!.Value;
        RunOnce(name, () => AppBuilder.Configure<ChatApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args),
            () => Dispatcher.UIThread.Post(() =>
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
                    { MainWindow: ChatWindow window }) window.Reveal();
            }));
    }

    internal static void RunOnce(string name, Action run, Action reveal)
    {
        using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, name, out bool first);
        if (!first)
        {
            signal.Set();
            return;
        }
        var registration = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => reveal(), null, Timeout.Infinite, false);
        try { run(); }
        finally { registration.Unregister(null); }
    }
}
public sealed class ChatApp : Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
    }
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.MainWindow ??= new ChatWindow(desktop);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
static class Texts
{
    public static string Resource(string name)
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream(assembly.GetManifestResourceNames().Single(n => n.EndsWith(name)))!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
    private static readonly Dictionary<string,string> values = Resource("TEXTES.md").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
    public static string T(string key) => values[key];
}
public sealed partial class ChatWindow : Window
{
    private readonly Settings settings;
    private readonly string settingsPath;
    private readonly MessageStore store;
    private readonly LanEngine engine;
    private readonly IClassicDesktopStyleApplicationLifetime desktop;
    private readonly TrayIcon tray;
    private readonly RemoteCueAudio remoteAudio = new();
    private readonly List<Message> visibleMessages = new();
    private readonly HashSet<Guid> visibleMessageIds = new();
    private static readonly IComparer<Message> MessageOrder = Comparer<Message>.Create((a, b) =>
    {
        int time = a.SentAt.CompareTo(b.SentAt);
        return time != 0 ? time : a.Id.CompareTo(b.Id);
    });
    private StackPanel root = new() { Margin = new Thickness(14), Spacing = 10 };
    private StackPanel? messages;
    private ScrollViewer? scroll;
    private TextBlock? online;
    private TextBox? input;
    private bool history;
    private DateTimeOffset visibleCutoff;
    private bool inChat;
    private int unread;
    private bool exiting;
    private static string T(string key) => Texts.T(key);
    internal ChatWindow(IClassicDesktopStyleApplicationLifetime desktop)
        : this(desktop, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChatOnLAN"), 45731) { }

    internal ChatWindow(IClassicDesktopStyleApplicationLifetime desktop, string data, int discoveryPort)
    {
        this.desktop = desktop;
        Title = T("title");
        Icon = AppIcon.Create();
        Width = 400; Height = 500; MinWidth = 310; MinHeight = 350;
        Background = new SolidColorBrush(Color.Parse("#161A21"));
        Directory.CreateDirectory(data);
        settingsPath = Path.Combine(data, "settings.json");
        settings = Settings.Load(settingsPath);
        settings.Save(settingsPath);
        store = new MessageStore(Path.Combine(data, "history.db"));
        engine = new LanEngine(settings, store, discoveryPort);
        engine.ChooseDestination = PromptFileAsync;
        engine.UploadProgress += (id, peer, n) => Dispatcher.UIThread.Post(() =>
            SetTransferStatus(id, peer.Id, peer.Nickname + " · " + (n < 0 ? T("fileInterrupted") : $"{n} %")));
        engine.FileReceived += ok => Dispatcher.UIThread.Post(() => FileStatus(ok ? "fileReceived" : "fileFailed"));
        engine.Received += m => Dispatcher.UIThread.Post(() => Incoming(m));
        engine.RemoteCueRequested += () => Dispatcher.UIThread.Post(async () =>
            await remoteAudio.PlayAsync(settings, () => !exiting && voiceRoom?.Deafened != true));
        engine.PeersChanged += () => Dispatcher.UIThread.Post(() => { UpdatePeers(); if (voiceRoom is null) RefreshVoicePanel(); });
        Content = root;
        tray = new TrayIcon { Icon = AppIcon.Create(), ToolTipText = Title, IsVisible = true };
        var menu = new NativeMenu();
        var open = new NativeMenuItem(T("open")); open.Click += (_,_) => Reveal();
        var quit = new NativeMenuItem(T("quit")); quit.Click += (_,_) => Exit();
        menu.Items.Add(open); menu.Items.Add(quit); tray.Menu = menu;
        tray.Clicked += (_,_) => Reveal();
        TrayIcon.SetIcons(Application.Current!, new TrayIcons { tray });
        bool initialized = false;
        Opened += (_,_) =>
        {
            if (initialized) return;
            initialized = true;
            var screen = Screens.Primary;
            if (screen is not null)
            {
                var area = screen.WorkingArea;
                Position = new PixelPoint(area.Right - (int)(Width * screen.Scaling) - 12, area.Bottom - (int)(Height * screen.Scaling) - 12);
            }
            try { engine.Start(); } catch (Exception ex) { Error(ex.Message); }
        };
        Closing += (_,e) => { if (!exiting) { e.Cancel = true; Hide(); } };
        Activated += (_,_) => { if (inChat) ClearUnread(); };
        InitializeVoiceUi();
        ShowSettings();
    }
    private Button Btn(string key, Action action)
    {
        var b = new Button { Content = T(key) };
        b.Click += (_,_) => action(); return b;
    }
    private static TextBlock Label(string text, double size=14) => new() { Text=text, FontSize=size, TextWrapping=TextWrapping.Wrap };
    private void ShowSettings()
    {
        inChat=false; online=null; voicePanelHost=null;
        root = new StackPanel { Margin = new Thickness(14), Spacing = 10 };
        var settingsGrid = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        settingsGrid.Children.Add(new ScrollViewer { Content = root, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        var footer = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(14, 0, 14, 14) };
        Grid.SetRow(footer, 1); settingsGrid.Children.Add(footer); Content = settingsGrid;
        root.Children.Add(Label(T("settings"),24));
        root.Children.Add(Label(T("nickname")));
        var name = new TextBox { Text=settings.Nickname, MaxLength=64 };
        var sound = new CheckBox { Content=T("sound"), IsChecked=settings.Sound };
        var visual = new CheckBox { Content=T("visual"), IsChecked=settings.Visual };
        var startup = new CheckBox { Content=T("startup"), IsChecked=settings.Startup };
        root.Children.Add(name); root.Children.Add(sound); root.Children.Add(visual); root.Children.Add(startup);
        var voiceOptions = AddVoiceSettings(root);
        footer.Children.Add(Btn("save", async () =>
        {
            if (!string.IsNullOrWhiteSpace(name.Text)) settings.Nickname=name.Text.Trim();
            settings.Sound=sound.IsChecked==true; settings.Visual=visual.IsChecked==true; settings.Startup=startup.IsChecked==true;
            if (!settings.Sound) remoteAudio.Stop();
            try { await ApplyVoiceSettingsAsync(voiceOptions); settings.Save(settingsPath); settings.ApplyStartup(); } catch(Exception ex) { Error(ex.Message); }
            ShowChat(false);
        }));
        footer.Children.Add(Btn("about", About));
    }
    internal void ShowChat(bool older)
    {
        inChat=true; history=older; root.Children.Clear();
        var grid = new Grid { RowDefinitions=new RowDefinitions("Auto,Auto,Auto,*,Auto"), Margin=new Thickness(14) };
        Content=grid;
        var tools=new StackPanel { Orientation=Orientation.Horizontal, Spacing=8 };
        var gear=Btn("settings", ShowSettings); gear.Content=T("gear"); ToolTip.SetTip(gear,T("settings"));
        tools.Children.Add(gear); tools.Children.Add(Btn(older?"recent":"history",()=>ShowChat(!older))); tools.Children.Add(Btn("about",About));
        grid.Children.Add(tools);
        var participantLabel = Label("");
        online = participantLabel;
        participantLabel.Cursor = new Cursor(StandardCursorType.Hand);
        participantLabel.PointerPressed += (_, e) => { if (e.GetCurrentPoint(participantLabel).Properties.IsLeftButtonPressed) ShowParticipants(); };
        Grid.SetRow(online,1); grid.Children.Add(online); UpdatePeers();
        voicePanelHost = new Border { Background = new SolidColorBrush(Color.Parse("#202833")), CornerRadius = new CornerRadius(8), Padding = new Thickness(7) };
        Grid.SetRow(voicePanelHost, 2); grid.Children.Add(voicePanelHost); RefreshVoicePanel();
        messages=new StackPanel { Spacing=8, Margin=new Thickness(0,8) };
        scroll=new ScrollViewer { Content=messages, HorizontalScrollBarVisibility=Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll,3); grid.Children.Add(scroll);
        LoadCards(DateTimeOffset.UtcNow.AddMonths(-1));
        if (!older)
        {
            var composer=new Grid { ColumnDefinitions=new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing=8 };
            var attach = Btn("fileClip", SelectAttachment);
            ToolTip.SetTip(attach, T("fileAttach"));
            Avalonia.Automation.AutomationProperties.SetName(attach, T("fileAttach"));
            Grid.SetColumn(attach, 1);
            composer.Children.Add(attach);
            input=new TextBox { AcceptsReturn=true, Watermark=T("placeholder"), TextWrapping=TextWrapping.Wrap, MaxHeight=110, MinHeight=44 };
            input.AddHandler(KeyDownEvent, (_,e) =>
            {
                if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Shift)
                {
                    e.Handled = true;
                    Send();
                }
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            composer.Children.Add(input); var send=Btn("send",Send); Grid.SetColumn(send,2); composer.Children.Add(send);
            preview = new StackPanel();
            var composeArea = new StackPanel { Children = { preview, composer } };
            RefreshPreview();
            Grid.SetRow(composeArea,4); grid.Children.Add(composeArea);
        }
        ClearUnread(); ScrollBottom();
    }
    private Control CreateCard(Message m)
    {
        var block=new StackPanel { Spacing=5 };
        var header=new Grid { ColumnDefinitions=new ColumnDefinitions("*,Auto") };
        var meta = new StackPanel { Spacing = 1 };
        var sender = new WrapPanel { Orientation = Orientation.Horizontal };
        sender.Children.Add(MetaLabel($"{m.Nickname} · "));
        sender.Children.Add(ParticipantIp(m.Ip, m.AuthorId));
        meta.Children.Add(sender);
        meta.Children.Add(MetaLabel($"{m.SentAt.LocalDateTime:g}"));
        header.Children.Add(meta);
        var copy=Btn("copy",async ()=> { if(Clipboard is not null) await Clipboard.SetTextAsync(m.Body); });
        Grid.SetColumn(copy,1); header.Children.Add(copy); block.Children.Add(header);
        block.Children.Add(new SelectableTextBlock { Text=m.Body, TextWrapping=TextWrapping.Wrap });
        if (m.File != null) AddTransferControls(block, m);
        return new Border { Background=new SolidColorBrush(Color.Parse("#252D38")), CornerRadius=new CornerRadius(8), Padding=new Thickness(10), Child=block };
    }
    private void Send()
    {
        if (preparing) return;
        if (selectedPath != null && input != null) { ShareSelection(selectedPath, input); return; }
        if (input?.Text is not { } body || string.IsNullOrWhiteSpace(body)) return;
        try { var message = engine.Send(body); input.Text=""; DisplayMessage(message); } catch(Exception ex) { Error(ex.Message); }
    }
    private static TextBlock MetaLabel(string text)
    {
        var label = Label(text, 12);
        label.Foreground = new SolidColorBrush(Color.Parse("#8ED9CD"));
        return label;
    }

    private TextBlock ParticipantIp(string address, Guid id)
    {
        var label = MetaLabel(address);
        if (id != settings.Id)
        {
            label.Cursor = new Cursor(StandardCursorType.Hand);
            label.PointerPressed += async (_, e) =>
            {
                if (!e.GetCurrentPoint(label).Properties.IsLeftButtonPressed) return;
                e.Handled = true;
                await engine.SendCueAsync(id);
            };
        }
        return label;
    }

    private void ShowParticipants()
    {
        var peers = engine.Peers;
        if (online is null || peers.Count == 0) return;
        var panel = new StackPanel { Spacing = 7 };
        var flyout = new Flyout { Content = new ScrollViewer { Content = panel, MaxHeight = 230 } };
        void Refresh()
        {
            panel.Children.Clear();
            if (engine.Peers.Count == 0) { flyout.Hide(); return; }
            PopulateParticipants(panel, flyout);
        }
        void Changed() => Dispatcher.UIThread.Post(Refresh);
        engine.PeersChanged += Changed;
        flyout.Closed += (_, _) => engine.PeersChanged -= Changed;
        Refresh();
        flyout.ShowAt(online);
    }

    private void PopulateParticipants(StackPanel panel, Flyout flyout)
    {
        foreach (var peer in engine.Peers.OrderBy(p => p.Nickname))
        {
            var row = new WrapPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(MetaLabel($"{peer.Nickname} · "));
            row.Children.Add(ParticipantIp(peer.Address.ToString(), peer.Id));
            if (peer.FileVersion == 1 && peer.EventPort > 0)
                row.Children.Add(Btn("fileSend", async () => { flyout.Hide(); await PickFileAsync(peer); }));
            panel.Children.Add(row);
        }
    }

    private void LoadCards(DateTimeOffset cutoff)
    {
        visibleCutoff = cutoff;
        transferPanels.Clear();
        visibleMessages.Clear();
        visibleMessageIds.Clear();
        messages!.Children.Clear();
        foreach (var message in history ? store.Read(before: cutoff) : store.Read(since: cutoff))
            InsertCard(message);
    }

    private void InsertCard(Message message)
    {
        if (!visibleMessageIds.Add(message.Id)) return;
        int index = visibleMessages.BinarySearch(message, MessageOrder);
        if (index < 0) index = ~index;
        visibleMessages.Insert(index, message);
        messages!.Children.Insert(index, CreateCard(message));
    }

    private void DisplayMessage(Message message)
    {
        if (!inChat || messages is null) return;
        var cutoff = DateTimeOffset.UtcNow.AddMonths(-1);
        if (cutoff < visibleCutoff) LoadCards(cutoff);
        else if (history && cutoff > visibleCutoff)
            foreach (var aged in store.Read(since: visibleCutoff, before: cutoff)) InsertCard(aged);
        visibleCutoff = cutoff;
        if (!history)
        {
            while (visibleMessages.Count > 0 && visibleMessages[0].SentAt < cutoff)
            {
                transferPanels.Remove(visibleMessages[0].Id);
                visibleMessageIds.Remove(visibleMessages[0].Id);
                visibleMessages.RemoveAt(0);
                messages.Children.RemoveAt(0);
            }
        }
        if (history ? message.SentAt >= cutoff : message.SentAt < cutoff) return;
        InsertCard(message);
        if (!history) ScrollBottom();
    }

    private void Incoming(Message m)
    {
        DisplayMessage(m);
        if (!IsActive || !IsVisible || !inChat || history)
        {
            unread++;
            tray.Icon=AppIcon.Create(unread);
            tray.ToolTipText=$"{Title} · {unread} {T("unread")}";
            if(settings.Visual) { Title=$"{T("title")} ({unread})"; if (OperatingSystem.IsWindows() && TryGetPlatformHandle() is { } handle) FlashWindow(handle.Handle, true); }
            if(settings.Sound && OperatingSystem.IsWindows()) MessageBeep(0x40);
        }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool MessageBeep(uint type);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool FlashWindow(IntPtr handle, bool invert);
    private void ClearUnread() { unread=0; Title=T("title"); tray.Icon=AppIcon.Create(); tray.ToolTipText=Title; }
    private void UpdatePeers()
    {
        if(online is null) return;
        online.Text=$"{T("online")} · {engine.Peers.Count+1}";
        ToolTip.SetTip(online,string.Join("\n",engine.Peers.Select(p=>$"{p.Nickname} · {p.Address}")));
    }
    private void ScrollBottom() => Dispatcher.UIThread.Post(()=>scroll?.ScrollToEnd(),DispatcherPriority.Background);
    internal void Reveal()
    {
        if (exiting) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
    private async void Exit() => await ExitAsync();
    internal async Task ExitAsync()
    {
        if (exiting) return;
        exiting=true; remoteAudio.Stop(); tray.Dispose();
        await ShutdownVoiceAsync(); await engine.DisposeAsync(); desktop.Shutdown();
    }
    private void About() => new Window { Icon=AppIcon.Create(), Title=T("about"), Width=420, Height=330, Content=new TextBlock { Text=Texts.Resource("ABOUT.md"), TextWrapping=TextWrapping.Wrap, Margin=new Thickness(20) }, WindowStartupLocation=WindowStartupLocation.CenterOwner }.ShowDialog(this);
    private void Error(string text) => new Window { Icon=AppIcon.Create(), Title=T("error"), Width=320, Height=180, Content=new TextBlock { Text=text, TextWrapping=TextWrapping.Wrap, Margin=new Thickness(20) } }.ShowDialog(this);
}
