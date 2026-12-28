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
    [STAThread] public static void Main(string[] args) => AppBuilder.Configure<ChatApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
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
            desktop.MainWindow = new ChatWindow(desktop);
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
public sealed class ChatWindow : Window
{
    private readonly Settings settings;
    private readonly string settingsPath;
    private readonly MessageStore store;
    private readonly LanEngine engine;
    private readonly IClassicDesktopStyleApplicationLifetime desktop;
    private readonly TrayIcon tray;
    private readonly StackPanel root = new() { Margin = new Thickness(14), Spacing = 10 };
    private StackPanel? messages;
    private ScrollViewer? scroll;
    private TextBlock? online;
    private TextBox? input;
    private bool history;
    private bool inChat;
    private int unread;
    private bool exiting;
    private static string T(string key) => Texts.T(key);
    public ChatWindow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        this.desktop = desktop;
        Title = T("title");
        Width = 400; Height = 500; MinWidth = 310; MinHeight = 350;
        Background = new SolidColorBrush(Color.Parse("#161A21"));
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChatOnLAN");
        Directory.CreateDirectory(data);
        settingsPath = Path.Combine(data, "settings.json");
        settings = Settings.Load(settingsPath);
        settings.Save(settingsPath);
        store = new MessageStore(Path.Combine(data, "history.db"));
        engine = new LanEngine(settings, store);
        engine.Received += m => Dispatcher.UIThread.Post(() => Incoming(m));
        engine.PeersChanged += () => Dispatcher.UIThread.Post(UpdatePeers);
        Content = root;
        tray = new TrayIcon { Icon = MakeIcon(0), ToolTipText = Title, IsVisible = true };
        var menu = new NativeMenu();
        var open = new NativeMenuItem(T("open")); open.Click += (_,_) => Reveal();
        var quit = new NativeMenuItem(T("quit")); quit.Click += (_,_) => Exit();
        menu.Items.Add(open); menu.Items.Add(quit); tray.Menu = menu;
        tray.Clicked += (_,_) => Reveal();
        TrayIcon.SetIcons(Application.Current!, new TrayIcons { tray });
        Opened += (_,_) =>
        {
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
        ShowSettings();
    }
    private static WindowIcon MakeIcon(int count)
    {
        // ICO containing a 32-bit DIB, drawn without platform-specific graphics APIs.
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)1);
        w.Write((byte)32); w.Write((byte)32); w.Write((byte)0); w.Write((byte)0);
        w.Write((ushort)1); w.Write((ushort)32); w.Write(40 + 4096 + 128); w.Write(22);
        w.Write(40); w.Write(32); w.Write(64); w.Write((ushort)1); w.Write((ushort)32);
        for (int i=0;i<6;i++) w.Write(0);
        string[] digits = ["111101101101111","010110010010111","111001111100111","111001111001111","101101111001001","111100111001111","111100111101111","111001001001001","111101111101111","111101111001111"];
        var label = Math.Min(count,99).ToString();
        for (int y=31;y>=0;y--) for(int x=0;x<32;x++)
        {
            bool bubble = x>=3 && x<=28 && y>=5 && y<=25 || x>=7 && x<=12 && y>=25 && y<=29;
            bool badge = count>0 && x>=10 && y<=15;
            bool white = false;
            if (badge)
            {
                int dx=x-(label.Length==1?18:13), dy=y-3;
                if(dx>=0 && dy>=0 && dy<10 && dx/8<label.Length && dx%8<6)
                    white=digits[label[dx/8]-'0'][(dy/2)*3+(dx%8)/2]=='1';
            }
            w.Write(white ? 0xffffffffu : badge ? 0xffdc4655u : bubble ? 0xff42b8a8u : 0u);
        }
        w.Write(new byte[128]); stream.Position=0; return new WindowIcon(stream);
    }
    private Button Btn(string key, Action action)
    {
        var b = new Button { Content = T(key) };
        b.Click += (_,_) => action(); return b;
    }
    private static TextBlock Label(string text, double size=14) => new() { Text=text, FontSize=size, TextWrapping=TextWrapping.Wrap };
    private void ShowSettings()
    {
        inChat=false; online=null; root.Children.Clear();
        root.Children.Add(Label(T("settings"),24));
        root.Children.Add(Label(T("nickname")));
        var name = new TextBox { Text=settings.Nickname, MaxLength=64 };
        var sound = new CheckBox { Content=T("sound"), IsChecked=settings.Sound };
        var visual = new CheckBox { Content=T("visual"), IsChecked=settings.Visual };
        var startup = new CheckBox { Content=T("startup"), IsChecked=settings.Startup };
        root.Children.Add(name); root.Children.Add(sound); root.Children.Add(visual); root.Children.Add(startup);
        root.Children.Add(Btn("save", () =>
        {
            if (!string.IsNullOrWhiteSpace(name.Text)) settings.Nickname=name.Text.Trim();
            settings.Sound=sound.IsChecked==true; settings.Visual=visual.IsChecked==true; settings.Startup=startup.IsChecked==true;
            try { settings.Save(settingsPath); settings.ApplyStartup(); } catch(Exception ex) { Error(ex.Message); }
            ShowChat(false);
        }));
        root.Children.Add(Btn("about", About));
    }
    private void ShowChat(bool older)
    {
        inChat=true; history=older; root.Children.Clear();
        var grid = new Grid { RowDefinitions=new RowDefinitions("Auto,Auto,*,Auto"), Margin=new Thickness(14) };
        Content=grid;
        var tools=new StackPanel { Orientation=Orientation.Horizontal, Spacing=8 };
        var gear=Btn("settings", () => { Content=root; ShowSettings(); }); gear.Content=T("gear"); ToolTip.SetTip(gear,T("settings"));
        tools.Children.Add(gear); tools.Children.Add(Btn(older?"recent":"history",()=>ShowChat(!older))); tools.Children.Add(Btn("about",About));
        grid.Children.Add(tools);
        online=Label(""); Grid.SetRow(online,1); grid.Children.Add(online); UpdatePeers();
        messages=new StackPanel { Spacing=8, Margin=new Thickness(0,8) };
        scroll=new ScrollViewer { Content=messages, HorizontalScrollBarVisibility=Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll,2); grid.Children.Add(scroll);
        var cutoff=DateTimeOffset.UtcNow.AddMonths(-1);
        foreach(var m in older?store.Read(before:cutoff):store.Read(since:cutoff)) AddCard(m);
        if (!older)
        {
            var composer=new Grid { ColumnDefinitions=new ColumnDefinitions("*,Auto"), ColumnSpacing=8 };
            input=new TextBox { AcceptsReturn=true, Watermark=T("placeholder"), TextWrapping=TextWrapping.Wrap, MaxHeight=110, MinHeight=44 };
            input.KeyDown += (_,e) => { if(e.Key==Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)) { e.Handled=true; Send(); } };
            composer.Children.Add(input); var send=Btn("send",Send); Grid.SetColumn(send,1); composer.Children.Add(send);
            Grid.SetRow(composer,3); grid.Children.Add(composer);
        }
        ClearUnread(); ScrollBottom();
    }
    private void AddCard(Message m)
    {
        var block=new StackPanel { Spacing=5 };
        var header=new Grid { ColumnDefinitions=new ColumnDefinitions("*,Auto") };
        var meta=Label($"{m.Nickname} · {m.Ip}\n{m.SentAt.LocalDateTime:g}",12);
        meta.Foreground=new SolidColorBrush(Color.Parse("#8ED9CD"));
        header.Children.Add(meta);
        var copy=Btn("copy",async ()=> { if(Clipboard is not null) await Clipboard.SetTextAsync(m.Body); });
        Grid.SetColumn(copy,1); header.Children.Add(copy); block.Children.Add(header);
        block.Children.Add(new SelectableTextBlock { Text=m.Body, TextWrapping=TextWrapping.Wrap });
        messages!.Children.Add(new Border { Background=new SolidColorBrush(Color.Parse("#252D38")), CornerRadius=new CornerRadius(8), Padding=new Thickness(10), Child=block });
    }
    private void Send()
    {
        if (input?.Text is not { } body || string.IsNullOrWhiteSpace(body)) return;
        try { engine.Send(body); input.Text=""; RefreshMessages(); } catch(Exception ex) { Error(ex.Message); }
    }
    private void RefreshMessages()
    {
        if (!inChat || messages is null) return;
        messages.Children.Clear();
        var cutoff=DateTimeOffset.UtcNow.AddMonths(-1);
        foreach(var m in history?store.Read(before:cutoff):store.Read(since:cutoff)) AddCard(m);
        if(!history) ScrollBottom();
    }
    private void Incoming(Message m)
    {
        RefreshMessages();
        if (!IsActive || !IsVisible || !inChat || history)
        {
            unread++;
            tray.Icon=MakeIcon(unread);
            tray.ToolTipText=$"{Title} · {unread} {T("unread")}";
            if(settings.Visual) { Title=$"{T("title")} ({unread})"; if (OperatingSystem.IsWindows() && TryGetPlatformHandle() is { } handle) FlashWindow(handle.Handle, true); }
            if(settings.Sound && OperatingSystem.IsWindows()) MessageBeep(0x40);
        }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool MessageBeep(uint type);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool FlashWindow(IntPtr handle, bool invert);
    private void ClearUnread() { unread=0; Title=T("title"); tray.Icon=MakeIcon(0); tray.ToolTipText=Title; }
    private void UpdatePeers()
    {
        if(online is null) return;
        online.Text=$"{T("online")} · {engine.Peers.Count+1}";
        ToolTip.SetTip(online,string.Join("\n",engine.Peers.Select(p=>$"{p.Nickname} · {p.Address}")));
    }
    private void ScrollBottom() => Dispatcher.UIThread.Post(()=>scroll?.ScrollToEnd(),DispatcherPriority.Background);
    private void Reveal() { Show(); WindowState=WindowState.Normal; Activate(); }
    private async void Exit() { exiting=true; tray.Dispose(); await engine.DisposeAsync(); desktop.Shutdown(); }
    private void About() => new Window { Title=T("about"), Width=320, Height=220, Content=new TextBlock { Text=Texts.Resource("ABOUT.md"), TextWrapping=TextWrapping.Wrap, Margin=new Thickness(20) }, WindowStartupLocation=WindowStartupLocation.CenterOwner }.ShowDialog(this);
    private void Error(string text) => new Window { Title=T("error"), Width=320, Height=180, Content=new TextBlock { Text=text, TextWrapping=TextWrapping.Wrap, Margin=new Thickness(20) } }.ShowDialog(this);
}


