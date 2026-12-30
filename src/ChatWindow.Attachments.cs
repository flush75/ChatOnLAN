using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace ChatOnLAN;

public sealed partial class ChatWindow
{
    private string? selectedPath;
    private long selectedSize;
    private bool preparing;
    private StackPanel? preview;
    private readonly Dictionary<Guid, StackPanel> transferPanels = new();
    private readonly Dictionary<Guid, Dictionary<Guid, string>> statuses = new();
    private readonly Dictionary<Guid, CancellationTokenSource> downloads = new();

    private async void SelectAttachment()
    {
        if (preparing) return;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new()
            {
                Title = T("fileAttach"), AllowMultiple = false
            });
            if (files.Count == 0) return;
            var path = files[0].TryGetLocalPath() ?? throw new IOException();
            selectedSize = new FileInfo(path).Length;
            selectedPath = path;
            RefreshPreview();
        }
        catch (Exception) { FileStatus("fileFailed"); }
    }

    private void RefreshPreview(int percent = 0)
    {
        if (preview == null) return;
        preview.Children.Clear();
        if (selectedPath == null) return;
        var row = new DockPanel();
        Control action = preparing ? Label(string.Format(T("filePreparing"), percent)) :
            Btn("fileRemove", () => { selectedPath = null; RefreshPreview(); });
        DockPanel.SetDock(action, Dock.Right);
        row.Children.Add(action);
        row.Children.Add(Label(string.Format(T("fileSummary"), Path.GetFileName(selectedPath), selectedSize)));
        preview.Children.Add(row);
    }

    private async void ShareSelection(string path, TextBox editor)
    {
        preparing = true;
        editor.IsReadOnly = true;
        RefreshPreview();
        var caption = editor.Text ?? "";
        try
        {
            var message = await engine.ShareAsync(path, caption,
                n => Dispatcher.UIThread.Post(() => { if (preparing) RefreshPreview(n); }));
            selectedPath = null;
            editor.Text = "";
            DisplayMessage(message);
        }
        catch (Exception) { FileStatus("fileFailed"); }
        finally
        {
            preparing = false;
            editor.IsReadOnly = false;
            RefreshPreview();
        }
    }

    private void AddTransferControls(StackPanel card, Message message)
    {
        var panel = new StackPanel { Spacing = 4 };
        transferPanels[message.Id] = panel;
        card.Children.Add(panel);
        RenderTransfer(message);
    }

    private void SetTransferStatus(Guid id, Guid participant, string text)
    {
        if (!statuses.TryGetValue(id, out var entries)) statuses[id] = entries = new();
        entries[participant] = text;
        if (!transferPanels.TryGetValue(id, out var panel)) return;
        if (panel.Children.OfType<TextBlock>().FirstOrDefault(t => Equals(t.Tag, participant)) is { } label)
            label.Text = text;
        else if (visibleMessages.FirstOrDefault(m => m.Id == id) is { } message)
            RenderTransfer(message);
    }

    private void RenderTransfer(Message message)
    {
        var id = message.Id;
        if (!transferPanels.TryGetValue(id, out var panel)) return;
        panel.Children.Clear();
        if (message.AuthorId == settings.Id)
            panel.Children.Add(Label(File.Exists(store.ContentPath(id)) ? T("fileShared") : T("fileInterrupted")));
        else if (downloads.TryGetValue(id, out var active))
            panel.Children.Add(Btn("fileCancel", active.Cancel));
        else
            panel.Children.Add(Btn("fileDownload", () => Download(message)));
        if (statuses.TryGetValue(id, out var entries))
            foreach (var (participant, text) in entries)
            {
                var label = Label(text);
                label.Tag = participant;
                panel.Children.Add(label);
            }
    }

    private async void Download(Message message)
    {
        var id = message.Id;
        using var cancel = new CancellationTokenSource();
        if (!downloads.TryAdd(id, cancel)) return;
        void Status(string text) => SetTransferStatus(id, settings.Id, text);
        try
        {
            var target = await StorageProvider.SaveFilePickerAsync(new()
            {
                Title = T("fileSave"), SuggestedFileName = message.File!.Name
            });
            if (target?.TryGetLocalPath() is not { } path) return;
            RenderTransfer(message);
            Status("0 %");
            bool saved = await engine.DownloadAsync(message, path,
                n => Dispatcher.UIThread.Post(() =>
                {
                    if (downloads.GetValueOrDefault(id) == cancel) Status($"{Math.Min(n, 99)} %");
                }), cancel.Token);
            Status(saved ? "100 % · " + T("fileReceived") :
                cancel.IsCancellationRequested ? T("fileCancelled") : T("fileUnavailable"));
        }
        catch (Exception) { Status(T("fileUnavailable")); }
        finally
        {
            downloads.Remove(id);
            RenderTransfer(message);
        }
    }
}
