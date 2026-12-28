using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using static ChatOnLAN.AndroidApp.Texts;

namespace ChatOnLAN.AndroidApp;

[Activity(Label = "ChatOnLAN", MainLauncher = true, Exported = true,
    LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden,
    WindowSoftInputMode = SoftInput.AdjustResize)]
public sealed class MainActivity : Activity
{
    private static readonly Color Background = Color.Rgb(22, 26, 33);
    private static readonly Color Card = Color.Rgb(37, 45, 56);
    private static readonly Color Accent = Color.Rgb(142, 217, 205);
    private ChatSession session = null!;
    private LinearLayout root = null!;
    private LinearLayout? messages;
    private ScrollView? scroll;
    private TextView? presence;
    private EditText? composer;
    private bool inChat;
    private bool history;
    private bool resumed;
    private string draft = "";
    private DateTimeOffset? cutoff;
    private readonly HashSet<Guid> displayed = new();

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        session = ChatSession.Get(this);
        inChat = savedInstanceState?.GetBoolean("chat") ?? Intent?.GetBooleanExtra("open_chat", false) ?? false;
        history = savedInstanceState?.GetBoolean("history") ?? false;
        draft = savedInstanceState?.GetString("draft") ?? "";
        session.Changed += OnChanged;
        StartForegroundService(new Intent(this, typeof(ChatService)));
        if (inChat) ShowChat(history); else ShowSettings();
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu &&
            CheckSelfPermission("android.permission.POST_NOTIFICATIONS") != Permission.Granted)
            RequestPermissions(["android.permission.POST_NOTIFICATIONS"], 1);
    }
    protected override void OnSaveInstanceState(Bundle outState)
    {
        outState.PutBoolean("chat", inChat);
        outState.PutBoolean("history", history);
        outState.PutString("draft", composer?.Text ?? draft);
        base.OnSaveInstanceState(outState);
    }
    protected override void OnResume()
    {
        base.OnResume();
        resumed = true;
        SetReading();
        if (inChat) RefreshMessages();
    }
    protected override void OnPause()
    {
        resumed = false;
        session.Reading = false;
        base.OnPause();
    }
    protected override void OnDestroy()
    {
        session.Changed -= OnChanged;
        base.OnDestroy();
    }
    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (intent?.GetBooleanExtra("open_chat", false) == true && (!inChat || history)) ShowChat(false);
    }
    private void SetReading()
    {
        session.Reading = resumed && inChat && !history;
        if (session.Reading)
        {
            session.MarkRead();
            StartForegroundService(new Intent(this, typeof(ChatService)).SetAction(ChatService.ReadAction));
        }
    }
    private int Dp(int n) => (int)(n * Resources!.DisplayMetrics!.Density + 0.5f);
    private LinearLayout Column() => new(this) { Orientation = Orientation.Vertical };
    private LinearLayout Row()
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        return row;
    }
    private TextView Label(string text, int size = 14)
    {
        var label = new TextView(this) { Text = text, TextSize = size };
        label.SetTextColor(Color.White);
        return label;
    }
    private Button Btn(string key, Action action)
    {
        var button = new Button(this) { Text = T(key) };
        button.SetAllCaps(false);
        button.Click += (_, _) => action();
        return button;
    }
    private void Reset()
    {
        root = Column();
        root.SetBackgroundColor(Background);
        root.SetPadding(Dp(12), Dp(8), Dp(12), Dp(8));
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
            root.SetOnApplyWindowInsetsListener(new ChatInsets(Dp(12), Dp(8)));
        else root.SetFitsSystemWindows(true);
        SetContentView(root);
        root.RequestApplyInsets();
        messages = null;
        presence = null;
        composer = null;
    }
    private void RememberDraft()
    {
        if (composer is not null) draft = composer.Text ?? "";
    }
    private void ShowSettings()
    {
        RememberDraft();
        inChat = false;
        SetReading();
        Reset();
        var panel = Column();
        var settingsScroll = new ScrollView(this) { FillViewport = true };
        settingsScroll.AddView(panel);
        root.AddView(settingsScroll, new LinearLayout.LayoutParams(-1, -1));
        panel.AddView(Label(T("settings"), 24));
        panel.AddView(Label(T("nickname")));
        var name = new EditText(this) { Text = session.Settings.Nickname };
        name.SetSingleLine(true);
        name.SetFilters([new InputFilterLengthFilter(64)]);
        panel.AddView(name);
        var sound = new Switch(this) { Text = T("sound"), Checked = session.Settings.Sound };
        var visual = new Switch(this) { Text = T("visual"), Checked = session.Settings.Visual };
        var startup = new Switch(this) { Text = T("startup_android"), Checked = session.Settings.Startup };
        panel.AddView(sound); panel.AddView(visual); panel.AddView(startup);
        panel.AddView(Btn("save", () =>
        {
            if (!string.IsNullOrWhiteSpace(name.Text)) session.Settings.Nickname = name.Text.Trim();
            session.Settings.Sound = sound.Checked;
            session.Settings.Visual = visual.Checked;
            session.Settings.Startup = startup.Checked;
            session.Save();
            if (!visual.Checked)
                ((NotificationManager)GetSystemService(NotificationService)!).Cancel(102);
            StartForegroundService(new Intent(this, typeof(ChatService)));
            HideKeyboard(name);
            ShowChat(false);
        }));
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && CheckSelfPermission("android.permission.POST_NOTIFICATIONS") != Permission.Granted)
        {
            panel.AddView(Label(T("notification_permission")));
            panel.AddView(Btn("notification_settings", () => StartActivity(new Intent(global::Android.Provider.Settings.ActionAppNotificationSettings).PutExtra(global::Android.Provider.Settings.ExtraAppPackage, PackageName))));
        }
        panel.AddView(Btn("about", About));
        panel.AddView(Btn("quit", Quit));
    }
    private void ShowChat(bool older)
    {
        RememberDraft();
        inChat = true;
        history = older;
        cutoff = DateTimeOffset.UtcNow.AddMonths(-1);
        displayed.Clear();
        Reset();
        var top = Row();
        top.AddView(Btn("gear", ShowSettings));
        top.AddView(Btn(older ? "recent" : "history", () => ShowChat(!older)), new LinearLayout.LayoutParams(0, -2, 1));
        top.AddView(Btn("about", About));
        root.AddView(top);
        presence = Label("", 13);
        presence.SetTextColor(Accent);
        presence.Click += (_, _) => ShowPeers();
        root.AddView(presence);

        messages = Column();
        scroll = new ScrollView(this) { FillViewport = true };
        scroll.AddView(messages);
        root.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1));
        if (!older)
        {
            var bottom = Row();
            composer = new EditText(this)
            {
                Hint = T("placeholder"),
                Text = draft,
                InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine | InputTypes.TextFlagCapSentences,
                ImeOptions = ImeAction.None,
                Gravity = GravityFlags.Top
            };
            composer.SetMaxLines(4);
            composer.SetMinLines(1);
            composer.KeyPress += (_, e) =>
            {
                if (e.KeyCode == Keycode.Enter && e.Event?.IsShiftPressed != true && e.Event?.Device?.IsVirtual != true)
                {
                    if (e.Event?.Action == KeyEventActions.Down) Send();
                    e.Handled = true;
                }
                else e.Handled = false;
            };
            bottom.AddView(composer, new LinearLayout.LayoutParams(0, -2, 1));
            bottom.AddView(Btn("send", Send));
            root.AddView(bottom);
        }
        SetReading();
        RefreshMessages();
        root.FocusableInTouchMode = true;
        root.RequestFocus();
    }
    private void Send()
    {
        var body = composer?.Text;
        if (string.IsNullOrWhiteSpace(body)) return;
        session.Send(body);
        draft = "";
        if (composer is not null) composer.Text = "";
        RefreshMessages();
    }
    private void OnChanged() => RunOnUiThread(() =>
    {
        if (!IsDestroyed && inChat) RefreshMessages();
    });
    private void RefreshMessages()
    {
        if (presence is null || messages is null || cutoff is null) return;
        presence.Text = $"{T("online")} · {(session.Engine?.Peers.Count ?? 0) + 1}  ·  {T("peers")}";
        var rows = history ? session.Store.Read(before: cutoff) : session.Store.Read(since: cutoff);
        if (rows.Count == displayed.Count && rows.All(m => displayed.Contains(m.Id))) return;
        messages.RemoveAllViews();
        displayed.Clear();
        foreach (var message in rows)
        {
            displayed.Add(message.Id);
            AddCard(message);
        }
        if (!history) scroll?.Post(() => scroll?.ScrollTo(0, messages?.Height ?? 0));
    }
    private void AddCard(Message message)
    {
        var card = Column();
        card.SetPadding(Dp(10), Dp(6), Dp(10), Dp(10));
        var background = new global::Android.Graphics.Drawables.GradientDrawable();
        background.SetColor(Card);
        background.SetCornerRadius(Dp(8));
        card.Background = background;
        var header = Row();
        var metadata = Label($"{message.Nickname} · {message.Ip}\n{message.SentAt.LocalDateTime:g}", 12);
        metadata.SetTextColor(Accent);
        header.AddView(metadata, new LinearLayout.LayoutParams(0, -2, 1));
        header.AddView(Btn("copy", () =>
        {
            var clipboard = (global::Android.Content.ClipboardManager)GetSystemService(ClipboardService)!;
            clipboard.PrimaryClip = ClipData.NewPlainText(T("title"), message.Body);
        }));
        card.AddView(header);
        var body = Label(message.Body, 15);
        body.SetTextIsSelectable(true);
        card.AddView(body);
        var layout = new LinearLayout.LayoutParams(-1, -2);
        layout.BottomMargin = Dp(8);
        messages!.AddView(card, layout);
    }
    private void ShowPeers()
    {
        var peers = session.Engine?.Peers.Select(p => $"{p.Nickname} · {p.Address}") ?? [];
        using var builder = new AlertDialog.Builder(this);
        builder.SetTitle(T("peers"));
        builder.SetMessage(string.Join("\n", peers.DefaultIfEmpty(T("no_peers"))));
        builder.SetPositiveButton(T("close"), (_, _) => { });
        builder.Show();
    }
    private void About()
    {
        using var builder = new AlertDialog.Builder(this);
        builder.SetTitle(T("about"));
        builder.SetMessage(Texts.Resource("ABOUT.md"));
        builder.SetPositiveButton(T("close"), (_, _) => { });
        builder.Show();
    }
    private void HideKeyboard(View view)
    {
        var keyboard = (InputMethodManager)GetSystemService(InputMethodService)!;
        keyboard.HideSoftInputFromWindow(view.WindowToken, HideSoftInputFlags.None);
    }
    private sealed class ChatInsets(int horizontal, int vertical) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View view, WindowInsets insets)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var area = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
                view.SetPadding(area.Left + horizontal, area.Top + vertical, area.Right + horizontal, area.Bottom + vertical);
            }
            return insets;
        }
    }
    private void Quit()
    {
        session.Reading = false;
        StopService(new Intent(this, typeof(ChatService)));
        FinishAndRemoveTask();
    }
}
