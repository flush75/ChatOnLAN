using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace ChatOnLAN;

public sealed partial class ChatWindow
{
    private VoiceRoom? voiceRoom;
    private WindowsVoiceAudio? voiceAudio;
    private bool voiceBusy;
    private Border? voicePanelHost;
    private readonly Dictionary<Guid, Border> speakingHalos = new();
    private readonly SolidColorBrush speakingBrush = new(Color.Parse("#5BE780"));
    private readonly DispatcherTimer voiceTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer volumeSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };

    private void InitializeVoiceUi()
    {
        voiceTimer.Tick += (_, _) => UpdateSpeakingHalos();
        voiceTimer.Start();
        volumeSaveTimer.Tick += (_, _) =>
        {
            volumeSaveTimer.Stop();
            SaveVoicePreferences();
        };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.F8 && voiceRoom is { PushToTalk: true } room)
            {
                room.TalkHeld = true;
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) =>
        {
            if (e.Key == Key.F8 && voiceRoom is { PushToTalk: true } room)
            {
                room.TalkHeld = false;
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        Deactivated += (_, _) => { if (voiceRoom is { } room) room.TalkHeld = false; };
    }

    private sealed record VoiceOptions(ComboBox Input, ComboBox Output, CheckBox Ptt, CheckBox Notifications);

    private VoiceOptions AddVoiceSettings(StackPanel panel)
    {
        panel.Children.Add(Label(T("voice_settings"), 18));
        var input = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        var output = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        try
        {
            var inputs = AudioDevices.Inputs(T("audio_default"));
            var outputs = AudioDevices.Outputs(T("audio_default"));
            input.ItemsSource = inputs;
            output.ItemsSource = outputs;
            input.SelectedItem = inputs.FirstOrDefault(d => d.Key == settings.Microphone) ?? inputs[0];
            output.SelectedItem = outputs.FirstOrDefault(d => d.Key == settings.Speakers) ?? outputs[0];
        }
        catch (Exception ex)
        {
            panel.Children.Add(Label($"{T("audio_error")} {ex.Message}", 12));
        }
        var ptt = new CheckBox { Content = T("voice_ptt"), IsChecked = settings.PushToTalk };
        var notifications = new CheckBox { Content = T("voice_notifications"), IsChecked = settings.VoiceNotifications };
        panel.Children.Add(Label(T("audio_input")));
        panel.Children.Add(input);
        panel.Children.Add(Label(T("audio_output")));
        panel.Children.Add(output);
        panel.Children.Add(ptt);
        panel.Children.Add(notifications);
        return new VoiceOptions(input, output, ptt, notifications);
    }

    private async Task ApplyVoiceSettingsAsync(VoiceOptions options)
    {
        string? input = options.Input.SelectedItem is AudioDevice mic ? mic.Key : settings.Microphone;
        string? output = options.Output.SelectedItem is AudioDevice speakers ? speakers.Key : settings.Speakers;
        bool devicesChanged = input != settings.Microphone || output != settings.Speakers;
        settings.Microphone = input;
        settings.Speakers = output;
        settings.PushToTalk = options.Ptt.IsChecked == true;
        settings.VoiceNotifications = options.Notifications.IsChecked == true;

        if (voiceRoom is { } room)
        {
            if (devicesChanged)
            {
                voiceAudio?.Dispose();
                voiceAudio = new WindowsVoiceAudio(room, settings);
                try { WatchAudio(voiceAudio, room); voiceAudio.Start(); }
                catch { await LeaveVoiceAsync(playCue: false); throw; }
            }
            room.PushToTalk = settings.PushToTalk;
        }
    }

    private void RefreshVoicePanel()
    {
        if (voicePanelHost is null) return;
        speakingHalos.Clear();
        var panel = new StackPanel { Spacing = 4 };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 4 };
        var participantsSnapshot = voiceRoom?.Participants;
        int count = participantsSnapshot?.Count ?? engine.Peers.Count(p => p.VoicePort > 0);
        var title = Label($"{T("voice_room")} · {count}", 13);
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        var join = Btn(voiceRoom is null ? "voice_join" : "voice_leave", async () =>
        {
            if (voiceRoom is null) await JoinVoiceAsync();
            else await LeaveVoiceAsync();
        });
        join.IsEnabled = !voiceBusy;
        Grid.SetColumn(join, 1);
        header.Children.Add(join);
        panel.Children.Add(header);

        if (voiceRoom is { } room)
        {
            var controls = new WrapPanel { Orientation = Orientation.Horizontal };
            var mic = Btn(room.Muted ? "voice_unmute" : "voice_mute", () =>
            {
                room.Muted = !room.Muted;
                RefreshVoicePanel();
            });
            var listen = Btn(room.Deafened ? "voice_listen" : "voice_deafen", () =>
            {
                room.Deafened = !room.Deafened;
                if (room.Deafened) remoteAudio.Stop();
                RefreshVoicePanel();
            });
            controls.Children.Add(mic);
            controls.Children.Add(listen);
            if (room.PushToTalk)
            {
                var talk = new Button { Content = T("voice_hold"), IsEnabled = !room.Muted };
                talk.AddHandler(PointerPressedEvent, (_, e) =>
                {
                    if (e.GetCurrentPoint(talk).Properties.IsLeftButtonPressed)
                    {
                        room.TalkHeld = true;
                        e.Pointer.Capture(talk);
                        e.Handled = true;
                    }
                }, RoutingStrategies.Tunnel, handledEventsToo: true);
                talk.AddHandler(PointerReleasedEvent, (_, e) =>
                {
                    room.TalkHeld = false;
                    e.Pointer.Capture(null);
                    e.Handled = true;
                }, RoutingStrategies.Tunnel, handledEventsToo: true);
                talk.PointerCaptureLost += (_, _) => room.TalkHeld = false;
                controls.Children.Add(talk);
            }
            panel.Children.Add(controls);
            var participants = new StackPanel { Spacing = 2 };
            foreach (var participant in participantsSnapshot!)
                participants.Children.Add(ParticipantRow(room, participant));
            panel.Children.Add(new ScrollViewer
            {
                Content = participants,
                MaxHeight = 95,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            });
        }
        voicePanelHost.Child = panel;
        UpdateSpeakingHalos();
    }

    private Control ParticipantRow(VoiceRoom room, VoiceParticipant participant)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,100,42"), ColumnSpacing = 4 };
        bool local = participant.Id == settings.Id;
        var halo = new Border
        {
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(2),
            BorderBrush = Brushes.Transparent,
            Padding = new Thickness(5, 1),
            Child = Label(local ? $"{participant.Nickname} {T("voice_you")}" : participant.Nickname, 12)
        };
        speakingHalos[participant.Id] = halo;
        row.Children.Add(halo);
        if (!local)
        {
            var slider = new Slider { Minimum = 0, Maximum = 2, Value = participant.Volume, VerticalAlignment = VerticalAlignment.Center };
            var percent = Label($"{participant.Volume:P0}", 11);
            percent.VerticalAlignment = VerticalAlignment.Center;
            ToolTip.SetTip(slider, T("voice_volume"));
            AutomationProperties.SetName(slider, $"{T("voice_volume")} {participant.Nickname}");
            slider.PropertyChanged += (_, e) =>
            {
                if (e.Property != RangeBase.ValueProperty) return;
                room.SetVolume(participant.Id, slider.Value);
                percent.Text = $"{slider.Value:P0}";
                volumeSaveTimer.Stop();
                volumeSaveTimer.Start();
            };
            Grid.SetColumn(slider, 1);
            Grid.SetColumn(percent, 2);
            row.Children.Add(slider);
            row.Children.Add(percent);
        }
        return row;
    }

    private void UpdateSpeakingHalos()
    {
        if (voiceRoom is not { } room || voicePanelHost is null) return;
        foreach (var participant in room.Participants)
            if (speakingHalos.TryGetValue(participant.Id, out var halo))
                halo.BorderBrush = participant.Speaking ? speakingBrush : Brushes.Transparent;
    }

    private async Task JoinVoiceAsync()
    {
        if (voiceBusy || voiceRoom is not null || exiting) return;
        voiceBusy = true;
        RefreshVoicePanel();
        VoiceRoom? room = null;
        WindowsVoiceAudio? audio = null;
        try
        {
            room = new VoiceRoom(engine, settings);
            audio = new WindowsVoiceAudio(room, settings);
            room.ParticipantsChanged += OnVoiceParticipantsChanged;
            room.MembershipCue += room.QueueCue;
            WatchAudio(audio, room);
            audio.Start();
            room.Start();
            voiceRoom = room;
            voiceAudio = audio;
            room.QueueCue(true);
        }
        catch (Exception ex)
        {
            try { audio?.Dispose(); } catch { }
            if (room is not null) await room.DisposeAsync();
            Error($"{T("audio_error")} {ex.Message}");
        }
        finally
        {
            voiceBusy = false;
            RefreshVoicePanel();
        }
    }

    private void WatchAudio(WindowsVoiceAudio audio, VoiceRoom joinedRoom)
    {
            audio.Failed += error => Dispatcher.UIThread.Post(async () =>
            {
                if (voiceRoom != joinedRoom || audio != voiceAudio || voiceBusy) return;
                await LeaveVoiceAsync(playCue: false);
                Error($"{T("audio_error")} {error.Message}");
            });
    }

    private void OnVoiceParticipantsChanged() => Dispatcher.UIThread.Post(RefreshVoicePanel);

    private async Task LeaveVoiceAsync(bool playCue = true)
    {
        if (voiceRoom is not { } room || voiceBusy) return;
        voiceBusy = true;
        bool notify = playCue && !room.Deafened && settings.VoiceNotifications;
        room.Muted = true;
        voiceRoom = null;
        var audio = voiceAudio;
        voiceAudio = null;
        room.ParticipantsChanged -= OnVoiceParticipantsChanged;
        room.MembershipCue -= room.QueueCue;
        RefreshVoicePanel();
        try { audio?.Dispose(); }
        catch (Exception ex) { if (!exiting) Error($"{T("audio_error")} {ex.Message}"); }
        finally
        {
            await room.DisposeAsync();
            voiceBusy = false;
            SaveVoicePreferences();
            RefreshVoicePanel();
        }
        if (notify) _ = WindowsVoiceAudio.PlayDepartureAsync(settings.Speakers);
    }

    private void SaveVoicePreferences()
    {
        try { settings.Save(settingsPath); }
        catch (Exception ex) { if (!exiting) Error(ex.Message); }
    }

    private async Task ShutdownVoiceAsync()
    {
        voiceTimer.Stop();
        volumeSaveTimer.Stop();
        await LeaveVoiceAsync(playCue: false);
        SaveVoicePreferences();
    }
}
