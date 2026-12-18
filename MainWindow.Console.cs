using LocalLlm.Gui.Controls;
using LocalLlm.Gui.Services;
using Microsoft.UI.Xaml;

namespace LocalLlm.Gui;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, TerminalView> consoles = new();
    private string? consoleChatId;
    private readonly HashSet<string> failedConsoleRestores = new();
    private TerminalView? CurrentConsole => currentChat != null ? consoles.GetValueOrDefault(currentChat.Id) : null;

    private async void OnToggleConsole(object sender, RoutedEventArgs e)
    {
        if (currentChat == null || string.IsNullOrEmpty(currentChat.Workspace)) { UpdateConsoleButton(); return; }
        var session = currentChat;
        var open = settings.ConsoleExpanded != true;
        settings.ConsoleExpanded = open;
        SaveWorkspacePaneLayout();
        failedConsoleRestores.Remove(session.Id);
        if (!open) { ConsolePanel.Visibility = Visibility.Collapsed; return; }
        if (WorkspaceFor(session) is { IsContainer: true } workspace) selectedContainers.Add(workspace.Id);
        await OpenConsoleAsync(session);
    }

    private void UpdateConsoleButton() => ChatConsoleButton.IsChecked = ConsolePanel.Visibility == Visibility.Visible;

    private void RestoreConsoleVisibility()
    {
        ChatConsoleButton.IsEnabled = !string.IsNullOrEmpty(currentChat?.Workspace);
        if (!ChatConsoleButton.IsEnabled || currentChat == null || settings.ConsoleExpanded != true) { ConsolePanel.Visibility = Visibility.Collapsed; return; }
        if (WorkspaceFor(currentChat) is { IsContainer: true } workspace && !selectedContainers.Contains(workspace.Id)) { ConsolePanel.Visibility = Visibility.Collapsed; return; }
        if (!RootLayout.IsLoaded || failedConsoleRestores.Contains(currentChat.Id)) return;
        if (consoleChatId == currentChat.Id && ConsolePanel.Visibility == Visibility.Visible && CurrentConsole is { IsFaulted: false } existing &&
            string.Equals(existing.Directory, Path.GetFullPath(currentChat.Workspace), StringComparison.OrdinalIgnoreCase)) return;
        _ = OpenConsoleAsync(currentChat);
    }

    private async Task OpenConsoleAsync(ChatSession session)
    {
        if (closing || currentChat != session || string.IsNullOrEmpty(session.Workspace) || settings.ConsoleExpanded != true) return;
        var sessionId = session.Id;
        TerminalView? created = null;
        try {
            ChatWorkspace? workspace = WorkspaceFor(session);
            if (workspace is { IsContainer: true } && !selectedContainers.Contains(workspace.Id)) return;
            if (CurrentConsole is { } existing && (existing.IsFaulted || !string.Equals(existing.Directory, Path.GetFullPath(session.Workspace), StringComparison.OrdinalIgnoreCase)))
                RemoveConsole(sessionId);
            if (CurrentConsole == null) {
                ContainerRuntime? runtime = workspace is { IsContainer: true } ? RuntimeFor(workspace) : null;
                Task ready = runtime != null ? EnsureContainerRunningAsync(workspace!) : Task.CompletedTask;
                created = new TerminalView(session.Workspace, runtime?.Executable, runtime != null ? ContainerRuntime.ContainerName(workspace!.ContainerId) : null, ready);
                created.Failed += error => { if (!closing) ShowError(error); };
                consoles.Add(sessionId, created);
                ConsoleHost.Children.Add(created);
                foreach (var pair in consoles) pair.Value.Visibility = pair.Key == sessionId ? Visibility.Visible : Visibility.Collapsed;
                consoleChatId = sessionId;
                ConsolePanel.Visibility = Visibility.Visible;
                SetConsoleHeight(double.IsFinite(settings.ConsoleHeight) ? settings.ConsoleHeight : 280);
                await Task.WhenAll(created.InitializeAsync(), ready);
            }
            if (closing || currentChat != session || string.IsNullOrEmpty(session.Workspace) || settings.ConsoleExpanded != true) return;
            foreach (var pair in consoles) pair.Value.Visibility = pair.Key == sessionId ? Visibility.Visible : Visibility.Collapsed;
            consoleChatId = sessionId;
            ConsolePanel.Visibility = Visibility.Visible;
            SetConsoleHeight(double.IsFinite(settings.ConsoleHeight) ? settings.ConsoleHeight : 280);
            if (!closing && settings.ConsoleExpanded == true && currentChat?.Id == sessionId && ConsolePanel.Visibility == Visibility.Visible) CurrentConsole?.Activate();
        }
        catch (Exception ex) {
            if (created != null && consoles.TryGetValue(sessionId, out var active) && ReferenceEquals(active, created)) RemoveConsole(sessionId);
            if (!closing) {
                failedConsoleRestores.Add(sessionId);
                if (currentChat == session) ConsolePanel.Visibility = Visibility.Collapsed;
                ShowError("コンソールを開けません: " + ex.Message);
            }
        }
    }

    private void RemoveConsole(string sessionId)
    {
        if (!consoles.Remove(sessionId, out var console)) return;
        console.Dispose();
        ConsoleHost.Children.Remove(console);
    }

    private void CloseConsoles()
    {
        foreach (var console in consoles.Values) console.Dispose();
        consoles.Clear();
        ConsoleHost.Children.Clear();
    }
}
