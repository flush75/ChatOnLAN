using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace ChatOnLAN;

public sealed partial class ChatWindow
{
    private async Task PickFileAsync(Peer peer)
    {
        try
        {
            var selection = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = T("fileSend"), AllowMultiple = false
            });
            if (selection.Count == 0) return;
            var path = selection[0].TryGetLocalPath();
            bool sent = path != null && await engine.SendFileAsync(peer.Id, path);
            FileStatus(sent ? "fileSent" : "fileFailed");
        }
        catch (Exception) { FileStatus("fileFailed"); }
    }

    private void FileStatus(string key)
    {
        if (exiting) return;
        new Window
        {
            Title = T("fileTitle"), Width = 380, Height = 160,
            Content = new Border { Padding = new Thickness(18), Child = Label(T(key)) },
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        }.ShowDialog(this);
    }

    private Task<string?> PromptFileAsync(Peer peer, string name, long length, CancellationToken token) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (token.IsCancellationRequested || exiting) return null;
            if (!IsVisible) Reveal();
            var dialog = new Window
            {
                Title = T("fileTitle"), Width = 440, Height = 300,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            var panel = new DockPanel { Margin = new Thickness(16) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            buttons.Children.Add(Btn("fileReject", () => dialog.Close(false)));
            buttons.Children.Add(Btn("fileAccept", () => dialog.Close(true)));
            DockPanel.SetDock(buttons, Dock.Bottom);
            panel.Children.Add(buttons);
            panel.Children.Add(new ScrollViewer { Content = Label(string.Format(T("fileOffer"),
                peer.Nickname, peer.Address, name, length)) });
            dialog.Content = panel;
            using var registration = token.Register(() => Dispatcher.UIThread.Post(() =>
            {
                if (dialog.IsVisible) dialog.Close(false);
            }));
            if (!await dialog.ShowDialog<bool>(this) || token.IsCancellationRequested) return null;
            var destination = await StorageProvider.SaveFilePickerAsync(new()
            {
                Title = T("fileSave"), SuggestedFileName = name
            });
            return destination?.TryGetLocalPath();
        });
}
