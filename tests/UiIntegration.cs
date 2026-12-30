using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.LogicalTree;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using ChatOnLAN;

internal static class UiIntegration
{
    internal static async Task Run()
    {
        if (!OperatingSystem.IsWindows()) return;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ChatOnLAN.Program.RunOnce(TestApp.Signal,
                    () => AppBuilder.Configure<TestApp>().UsePlatformDetect().StartWithClassicDesktopLifetime([]),
                    () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        ((ChatWindow)((IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!).MainWindow!).Reveal()));
                if (TestApp.Failure is { } failure) completed.TrySetException(failure);
                else completed.TrySetResult();
            }
            catch (Exception ex) { completed.TrySetException(ex); }
        }) { IsBackground = true, Name = "ChatOnLAN UI integration" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(25));
    }

    private sealed class TestApp : Application
    {
        internal static readonly string Signal = "ChatOnLAN-test-" + Guid.NewGuid();
        internal static Exception? Failure;
        public TestApp() { }

        public override void Initialize()
        {
            RequestedThemeVariant = ThemeVariant.Dark;
            Styles.Add(new FluentTheme());
        }

        public override void OnFrameworkInitializationCompleted()
        {
            var desktop = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            string directory = Path.Combine(Path.GetTempPath(), "ChatOnLAN-ui-" + Guid.NewGuid());
            Directory.CreateDirectory(directory);
            new Settings { Sound = false, Visual = false, Nickname = "UI test" }.Save(Path.Combine(directory, "settings.json"));
            int port;
            using (var socket = new UdpClient(0)) port = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
            var window = new ChatWindow(desktop, directory, port)
            {
                Opacity = 0,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            desktop.MainWindow = window;
            window.Opened += ExerciseOnce;
            async void ExerciseOnce(object? sender, EventArgs args)
            {
                window.Opened -= ExerciseOnce;
                try { await Exercise(window, directory, port); }
                catch (Exception ex) { Failure = ex; }
                finally
                {
                    try { await window.ExitAsync(); }
                    catch (Exception ex) { Failure ??= ex; desktop.Shutdown(1); }
                }
            };
            base.OnFrameworkInitializationCompleted();
        }

        private static async Task Exercise(ChatWindow window, string directory, int port)
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
            window.ShowChat(false);
            window.Hide();
            var children = Enumerable.Range(0, 4).Select(_ => System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Integration.exe"),
                    "--signal " + Signal) { UseShellExecute = false, CreateNoWindow = true })!).ToArray();
            foreach (var child in children)
            {
                using (child)
                {
                    await child.WaitForExitAsync();
                    Check(child.ExitCode == 0, "relance secondaire redirigee");
                }
            }
            await Wait(() => window.IsVisible, "fenetre masquee restauree", 2);
            var desktop = (IClassicDesktopStyleApplicationLifetime)Current!.ApplicationLifetime!;
            Check(desktop.Windows.OfType<ChatWindow>().Single() == window, "une seule fenetre de chat");
            var expectedIcon = AppIcon.Create();
            Check(ReferenceEquals(window.Icon, expectedIcon), "icone de la fenetre chargee");

            var senderStore = new MessageStore(Path.Combine(directory, "sender.db"));
            await using var sender = new LanEngine(new Settings { Nickname = "UI sender", Sound = false }, senderStore, port);
            sender.Start();
            await Wait(() => sender.Peers.Count == 1, "decouverte du destinataire Avalonia", 5);

            const string firstBody = "Affichage immediat dans Avalonia\n\tavant toute saisie";
            sender.Send(firstBody);
            await Wait(() => window.GetLogicalDescendants().OfType<SelectableTextBlock>().Any(label => label.Text == firstBody),
                "message affiche dans les controles Avalonia sans envoi du destinataire", 2);

            var composer = window.GetLogicalDescendants().OfType<TextBox>().Single(box => box.AcceptsReturn);
            composer.Text = "ligne 1";
            composer.CaretIndex = composer.Text.Length;
            void Enter(KeyModifiers modifiers) => composer.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, KeyModifiers = modifiers
            });
            Enter(KeyModifiers.None);
            Check(composer.Text?.Replace("\r", "") == "ligne 1\n", "Entree insere une ligne");
            composer.Text += "ligne 2";
            var exact = composer.Text;
            Enter(KeyModifiers.Shift);
            await Wait(() => composer.Text == "" && senderStore.Read().Any(m => m.Body == exact),
                "Maj Entree envoie le contenu exact", 3);

            Check(window.GetLogicalDescendants().OfType<Button>().Any(b => Equals(b.Content, Texts.T("fileClip"))),
                "trombone dans la zone de saisie");
            var source = Path.Combine(directory, "test.txt");
            File.WriteAllText(source, "test");
            var shared = await sender.ShareAsync(source, "");
            await Wait(() => window.GetLogicalDescendants().OfType<Button>().Any(b => Equals(b.Content, Texts.T("fileDownload"))) &&
                window.GetLogicalDescendants().OfType<SelectableTextBlock>().Any(label => label.Text == shared.Body),
                "carte fichier avec telechargement", 3);

            // Reset the existing unread count, then ensure the hidden-window path creates
            // an icon with the supplied artwork plus the original unread badge.
            window.ShowChat(false);
            window.Hide();
            const string secondBody = "Message recu pendant que la fenetre est masquee";
            sender.Send(secondBody);
            await Wait(() => window.GetLogicalDescendants().OfType<SelectableTextBlock>().Any(label => label.Text == secondBody),
                "vue actualisee meme lorsque la fenetre est masquee", 2);
            var tray = TrayIcon.GetIcons(Current!)!.Single();
            Check(ReferenceEquals(tray.Icon, AppIcon.Create(1)) && !ReferenceEquals(tray.Icon, expectedIcon),
                "icone de notification avec compteur sur artwork fourni");
            Check(window.GetLogicalDescendants().OfType<SelectableTextBlock>().Count(label =>
                label.Text == firstBody || label.Text == secondBody) == 2, "cartes affichees sans doublons");
        }

        private static async Task Wait(Func<bool> condition, string name, int seconds)
        {
            var start = Environment.TickCount64;
            while (!condition() && Environment.TickCount64 - start < seconds * 1000) await Task.Delay(20);
            Check(condition(), name);
        }

        private static void Check(bool success, string name)
        {
            if (!success) throw new InvalidOperationException(name);
            Console.WriteLine("OK " + name);
        }
    }
}
