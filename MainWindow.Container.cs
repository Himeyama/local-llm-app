using LocalLlm.Gui.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LocalLlm.Gui;

public sealed partial class MainWindow
{
    private readonly SemaphoreSlim containerGate = new(1, 1);
    private readonly HashSet<string> activeContainers = new(StringComparer.Ordinal);
    private readonly HashSet<string> attemptedContainers = new(StringComparer.Ordinal);
    private readonly HashSet<string> selectedContainers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> containerStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ContainerPortForwarding> containerForwards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<int, ContainerPortForwarding>> automaticForwards = new(StringComparer.Ordinal);
    private readonly HashSet<string> automaticMonitors = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> pendingContainerCleanup = new();
    private IReadOnlyDictionary<string, string[]> startupContainerIds = new Dictionary<string, string[]>();
    private ContainerRuntime? preferredContainerRuntime;
    private Task containerStartup = Task.CompletedTask;
    private bool creatingContainer;
    private CancellationTokenSource? containerCreationCancellation;
    private TaskCompletionSource? containerCreationFinished;
    private bool containerShutdownStarted, containerShutdownFinished;

    private ChatWorkspace WorkspaceFor(ChatSession session)
    {
        if (string.IsNullOrEmpty(session.WorkspaceId)) return folderlessChats;
        ChatWorkspace workspace = settings.ChatWorkspaces.FirstOrDefault(w => w.Id == session.WorkspaceId)
            ?? throw new InvalidDataException("ワークスペースが見つかりません。");
        string containerRoot = Path.TrimEndingDirectorySeparator(Path.Combine(Settings.DataDirectory, "container-workspaces")) + Path.DirectorySeparatorChar;
        if ((!workspace.IsContainer && !string.IsNullOrEmpty(workspace.ContainerEngine)) ||
            (!workspace.IsContainer && Path.GetFullPath(workspace.Directory).StartsWith(containerRoot, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("コンテナのワークスペース情報が不完全です。");
        return workspace;
    }

    private ContainerRuntime RuntimeFor(ChatWorkspace workspace)
    {
        if (workspace.ContainerEngine is not ("podman" or "docker")) throw new IOException("コンテナの実行環境が不正です。");
        if (!string.Equals(Path.GetFullPath(workspace.Directory), ContainerRuntime.WorkspaceDirectory(workspace.ContainerId), StringComparison.OrdinalIgnoreCase))
            throw new IOException("コンテナの作業フォルダーが不正です。");
        string path = ContainerRuntime.FindExecutable(workspace.ContainerEngine) ?? throw new IOException($"{workspace.ContainerEngine} が見つかりません。インストールと PATH を確認してください。");
        return new ContainerRuntime(path);
    }

    private async Task DeleteContainerAsync(ChatWorkspace workspace)
    {
        await containerStartup.ConfigureAwait(false);
        await containerGate.WaitAsync().ConfigureAwait(false);
        try {
            ClearAutomaticForwards(workspace.Id);
            if (containerForwards.Remove(workspace.Id, out var forwarding)) forwarding.Dispose();
            await RuntimeFor(workspace).RemoveAsync(workspace.ContainerId, CancellationToken.None).ConfigureAwait(false);
            activeContainers.Remove(workspace.Id);
            attemptedContainers.Remove(workspace.Id);
            ContainerRuntime.DeleteWorkspaceDirectory(workspace.ContainerId);
        }
        finally { containerGate.Release(); }
    }

    private void InitializeContainers()
    {
        preferredContainerRuntime = ContainerRuntime.Detect();
        NewContainerButton.Visibility = preferredContainerRuntime == null ? Visibility.Collapsed : Visibility.Visible;
        startupContainerIds = settings.ChatWorkspaces.Where(w => w.IsContainer && w.ContainerEngine is ("podman" or "docker") && Guid.TryParseExact(w.ContainerId, "N", out _))
            .GroupBy(w => w.ContainerEngine).ToDictionary(group => group.Key, group => group.Select(w => w.ContainerId).ToArray());
        containerStartup = Task.Run(StopPreviousContainersAsync);
        AppWindow.Closing += async (_, args) => {
            if (args.Cancel || containerShutdownFinished) return;
            args.Cancel = true;
            if (containerShutdownStarted) return;
            containerShutdownStarted = true;
            closing = true;
            AppWindow.Hide();
            chatCancellation?.Cancel();
            containerCreationCancellation?.Cancel();
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
            try {
                if (containerCreationFinished != null) await containerCreationFinished.Task.WaitAsync(timeout.Token);
                await StopOnExitAsync(timeout.Token);
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            finally { containerShutdownFinished = true; Close(); }
        };
#if DEBUG
        bool isolatedTest = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LOCAL_LLM_GUI_TEST_DATA_DIRECTORY"));
        string? lifecycleTestId = Environment.GetEnvironmentVariable("LOCAL_LLM_GUI_TEST_LIFECYCLE_WORKSPACE");
        if (isolatedTest && !string.IsNullOrWhiteSpace(lifecycleTestId)) RootLayout.Loaded += async (_, _) => {
            string resultPath = Path.Combine(Settings.DataDirectory, "lifecycle-test-result.txt");
            try {
                ChatWorkspace workspace = settings.ChatWorkspaces.Single(w => w.Id == lifecycleTestId);
                await EnsureContainerRunningAsync(workspace);
                File.WriteAllText(resultPath, "started");
            }
            catch (Exception ex) { File.WriteAllText(resultPath, "error: " + ex.Message); }
            Close();
        };
#endif
    }

    private async Task StopPreviousContainersAsync()
    {
        foreach (string engine in new[] { "podman", "docker" }) {
            if (!startupContainerIds.TryGetValue(engine, out string[]? ids)) continue;
            string? path = ContainerRuntime.FindExecutable(engine);
            if (path == null) { pendingContainerCleanup.TryAdd(engine, 0); continue; }
            try { await new ContainerRuntime(path).StopManagedAsync(ids, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) {
                pendingContainerCleanup.TryAdd(engine, 0);
                if (!closing) DispatcherQueue.TryEnqueue(() => AddLog($"{engine} のコンテナ停止を確認できません: {ex.Message}"));
            }
        }
    }

    private async Task StopOnExitAsync(CancellationToken ct)
    {
        await containerStartup.WaitAsync(ct).ConfigureAwait(false);
        await containerGate.WaitAsync(ct).ConfigureAwait(false);
        try {
            foreach (string id in automaticForwards.Keys.ToArray()) ClearAutomaticForwards(id);
            foreach (var forwarding in containerForwards.Values) forwarding.Dispose();
            containerForwards.Clear();
            foreach (ChatWorkspace workspace in settings.ChatWorkspaces.Where(w => attemptedContainers.Contains(w.Id)).ToList()) {
                ct.ThrowIfCancellationRequested();
                try { await RuntimeFor(workspace).StopManagedAsync([workspace.ContainerId], ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            }
            activeContainers.Clear();
            attemptedContainers.Clear();
        }
        finally { containerGate.Release(); }
    }

    private async Task EnsureContainerRunningAsync(ChatWorkspace workspace, CancellationToken ct = default)
    {
        if (!workspace.IsContainer) return;
        await containerStartup.WaitAsync(ct).ConfigureAwait(false);
        await containerGate.WaitAsync(ct).ConfigureAwait(false);
        try {
            if (closing) throw new OperationCanceledException();
            ContainerRuntime runtime = RuntimeFor(workspace);
            await runtime.EnsureAvailableAsync(ct).ConfigureAwait(false);
            if (!activeContainers.Contains(workspace.Id)) {
                ReportContainerState(workspace.Id, "起動中");
                if (pendingContainerCleanup.ContainsKey(workspace.ContainerEngine)) {
                    await runtime.StopManagedAsync(startupContainerIds.GetValueOrDefault(workspace.ContainerEngine) ?? [], ct).ConfigureAwait(false);
                    pendingContainerCleanup.TryRemove(workspace.ContainerEngine, out _);
                }
                attemptedContainers.Add(workspace.Id);
                await runtime.StartAsync(workspace.ContainerId, ct).ConfigureAwait(false);
                activeContainers.Add(workspace.Id);
                ReportContainerState(workspace.Id, "実行中");
            }
            else await runtime.StartAsync(workspace.ContainerId, ct).ConfigureAwait(false);
            if (automaticMonitors.Add(workspace.Id)) _ = MonitorContainerPortsAsync(workspace, runtime);
            if (!containerForwards.ContainsKey(workspace.Id) && workspace.PortMappings is { Count: > 0 }) {
                var forwarding = new ContainerPortForwarding();
                try { forwarding.Apply(runtime, workspace.ContainerId, workspace.PortMappings); containerForwards.Add(workspace.Id, forwarding); }
                catch (Exception ex) {
                    forwarding.Dispose();
                    DispatcherQueue.TryEnqueue(() => { if (!closing) ShowError("ポート転送を開始できません: " + ex.Message); });
                }
            }
        }
        catch { ReportContainerState(workspace.Id, "エラー"); throw; }
        finally { containerGate.Release(); }
    }

    private void ClearAutomaticForwards(string id)
    {
        if (!automaticForwards.Remove(id, out var forwards)) return;
        foreach (var forward in forwards.Values) forward.Dispose();
    }

    private async Task MonitorContainerPortsAsync(ChatWorkspace workspace, ContainerRuntime runtime)
    {
        try {
            while (!closing) {
                await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                await containerGate.WaitAsync().ConfigureAwait(false);
                try {
                    if (closing || !activeContainers.Contains(workspace.Id)) break;
                    if (!workspace.AutoPortForwarding) { ClearAutomaticForwards(workspace.Id); continue; }
                    string output;
                    try {
                        output = await runtime.RunCheckedAsync(["exec", ContainerRuntime.ContainerName(workspace.ContainerId), "cat", "/proc/net/tcp", "/proc/net/tcp6"], CancellationToken.None, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException) { continue; }
                    var ports = ContainerPortForwarding.ParseListeningPorts(output);
                    var manual = (workspace.PortMappings ?? []).Select(m => m.WindowsPort).ToHashSet();
                    if (!automaticForwards.TryGetValue(workspace.Id, out var forwards)) automaticForwards.Add(workspace.Id, forwards = new());
                    foreach (int port in forwards.Keys.Where(p => !ports.Contains(p) || manual.Contains(p)).ToArray()) { forwards[port].Dispose(); forwards.Remove(port); }
                    foreach (int port in ports.Where(p => !manual.Contains(p) && !forwards.ContainsKey(p))) {
                        var forward = new ContainerPortForwarding();
                        try { forward.Apply(runtime, workspace.ContainerId, [new() { WindowsPort = port, ContainerPort = port }]); forwards.Add(port, forward); }
                        catch (System.Net.Sockets.SocketException) { forward.Dispose(); }
                    }
                }
                finally { containerGate.Release(); }
            }
        }
        finally { await containerGate.WaitAsync().ConfigureAwait(false); try { ClearAutomaticForwards(workspace.Id); automaticMonitors.Remove(workspace.Id); } finally { containerGate.Release(); } }
    }

    private void ReportContainerState(string id, string state) => DispatcherQueue.TryEnqueue(() => {
        if (closing || containerStates.GetValueOrDefault(id) == state) return;
        containerStates[id] = state;
        RefreshSessions();
    });

    private async Task RestartContainerAsync(ChatWorkspace workspace)
    {
        if (chatCancellation != null || handlingChatCommand || !settings.ChatWorkspaces.Contains(workspace)) return;
        foreach (ChatSession member in chatSessions.Where(s => s.WorkspaceId == workspace.Id)) RemoveConsole(member.Id);
        try {
            await RestartContainerCoreAsync(workspace);
            selectedContainers.Add(workspace.Id);
            if (!closing) RestoreConsoleVisibility();
        }
        catch (Exception ex) { ReportContainerState(workspace.Id, "エラー"); if (!closing) ShowError("コンテナを再起動できません: " + ex.Message); }
    }

    private async Task RestartContainerCoreAsync(ChatWorkspace workspace)
    {
        await containerStartup.ConfigureAwait(false);
        await containerGate.WaitAsync().ConfigureAwait(false);
        try {
            if (closing) throw new OperationCanceledException();
            ReportContainerState(workspace.Id, "再起動中");
            ContainerRuntime runtime = RuntimeFor(workspace);
            await runtime.EnsureAvailableAsync(CancellationToken.None).ConfigureAwait(false);
            if (pendingContainerCleanup.ContainsKey(workspace.ContainerEngine)) {
                await runtime.StopManagedAsync(startupContainerIds.GetValueOrDefault(workspace.ContainerEngine) ?? [], CancellationToken.None).ConfigureAwait(false);
                pendingContainerCleanup.TryRemove(workspace.ContainerEngine, out _);
            }
            await runtime.StopManagedAsync([workspace.ContainerId], CancellationToken.None).ConfigureAwait(false);
            activeContainers.Remove(workspace.Id);
            attemptedContainers.Add(workspace.Id);
            await runtime.StartAsync(workspace.ContainerId, CancellationToken.None).ConfigureAwait(false);
            activeContainers.Add(workspace.Id);
            ReportContainerState(workspace.Id, "実行中");
        }
        finally { containerGate.Release(); }
    }

    private async Task ActivateNewContainerChatAsync(ChatWorkspace workspace, ChatSession session)
    {
        try { await EnsureContainerRunningAsync(workspace); if (!closing && currentChat == session) RestoreConsoleVisibility(); }
        catch (Exception ex) { if (!closing) ShowError("コンテナを起動できません: " + ex.Message); }
    }

    private async void OnPortForward(object sender, RoutedEventArgs e)
    {
        if (currentChat == null) return;
        ChatWorkspace workspace = WorkspaceFor(currentChat);
        if (!workspace.IsContainer) return;
        var mappings = (workspace.PortMappings ?? []).ToList();
        CheckBox automatic = new() { Content = "待ち受けポートを自動転送する", IsChecked = workspace.AutoPortForwarding };
        ListView list = new() { MaxHeight = 160, SelectionMode = ListViewSelectionMode.Single };
        TextBox hostPort = new() { Header = "ホストのポート", PlaceholderText = "例: 8080" };
        TextBox containerPort = new() { Header = "コンテナのポート", PlaceholderText = "例: 8080" };
        TextBlock error = new() { TextWrapping = TextWrapping.Wrap };
        void RefreshMappings()
        {
            list.Items.Clear();
            foreach (var mapping in mappings.ToList()) {
                ListViewItem row = new() { Content = $"{mapping.WindowsPort}:{mapping.ContainerPort}" };
                MenuFlyout menu = new();
                MenuFlyoutItem remove = new() { Text = "削除" };
                remove.Click += (_, _) => { mappings.Remove(mapping); RefreshMappings(); };
                menu.Items.Add(remove);
                row.ContextFlyout = menu;
                list.Items.Add(row);
            }
        }
        Microsoft.UI.Xaml.Controls.Button add = new() { Content = "追加", HorizontalAlignment = HorizontalAlignment.Right };
        add.Click += (_, _) => {
            if (!int.TryParse(hostPort.Text.Trim(), out int host) || host is < 1 or > 65535 ||
                !int.TryParse(containerPort.Text.Trim(), out int container) || container is < 1 or > 65535) {
                error.Text = "ポート番号は 1～65535 で入力してください。";
                return;
            }
            if (mappings.Any(m => m.WindowsPort == host)) { error.Text = "ホストのポートは重複できません。"; return; }
            mappings.Add(new() { WindowsPort = host, ContainerPort = container });
            hostPort.Text = containerPort.Text = error.Text = "";
            RefreshMappings();
        };
        RefreshMappings();
        StackPanel content = new() { Spacing = 8 };
        content.Children.Add(automatic); content.Children.Add(list); content.Children.Add(hostPort); content.Children.Add(containerPort); content.Children.Add(add); content.Children.Add(error);
        ContentDialog dialog = new() { XamlRoot = RootLayout.XamlRoot, Title = "ポート転送", Content = content,
            PrimaryButtonText = "適用", CloseButtonText = "キャンセル", DefaultButton = ContentDialogButton.Primary };
        while (!closing && await dialog.ShowAsync() == ContentDialogResult.Primary) {
            if (!string.IsNullOrWhiteSpace(hostPort.Text) || !string.IsNullOrWhiteSpace(containerPort.Text)) {
                error.Text = "入力したポートを「追加」するか、入力欄を空にしてください。";
                continue;
            }
            try {
                await EnsureContainerRunningAsync(workspace);
                await containerGate.WaitAsync();
                try {
                    if (closing || !settings.ChatWorkspaces.Contains(workspace)) return;
                    if (!containerForwards.TryGetValue(workspace.Id, out var forwarding)) containerForwards.Add(workspace.Id, forwarding = new());
                    ClearAutomaticForwards(workspace.Id);
                    var previousAuto = workspace.AutoPortForwarding;
                    var previous = workspace.PortMappings ?? [];
                    forwarding.Apply(RuntimeFor(workspace), workspace.ContainerId, mappings);
                    workspace.PortMappings = mappings;
                    workspace.AutoPortForwarding = automatic.IsChecked == true;
                    try { settings.Save(); }
                    catch { workspace.AutoPortForwarding = previousAuto; workspace.PortMappings = previous; forwarding.Apply(RuntimeFor(workspace), workspace.ContainerId, previous); throw; }
                    UpdateChatStatus();
                }
                finally { containerGate.Release(); }
                return;
            }
            catch (Exception ex) { error.Text = "適用できません: " + ex.Message; }
        }
    }

    private async void OnNewContainer(object sender, RoutedEventArgs e)
    {
        if (creatingContainer || chatCancellation != null || handlingChatCommand || preferredContainerRuntime == null) return;
        TextBox name = new() { Header = "環境名", Text = "コンテナ環境" };
        ContentDialog dialog = new() { XamlRoot = RootLayout.XamlRoot, Title = "コンテナ環境を作成", Content = name,
            PrimaryButtonText = "作成", CloseButtonText = "キャンセル", DefaultButton = ContentDialogButton.Primary };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || closing) return;
        creatingContainer = true; NewContainerButton.IsEnabled = false;
        using CancellationTokenSource creationCancellation = new();
        containerCreationCancellation = creationCancellation;
        containerCreationFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string id = Guid.NewGuid().ToString("N");
        ChatWorkspace workspace = new() { ContainerId = id, ContainerEngine = preferredContainerRuntime.Engine,
            Directory = ContainerRuntime.WorkspaceDirectory(id), DisplayName = string.IsNullOrWhiteSpace(name.Text) ? "コンテナ環境" : name.Text.Trim() };
        try {
            SetChatActivity("Fedora コンテナを作成しています（初回はイメージをダウンロードします）…");
            await containerStartup.WaitAsync(creationCancellation.Token);
            await preferredContainerRuntime.EnsureAvailableAsync(creationCancellation.Token);
            await preferredContainerRuntime.CreateAsync(id, creationCancellation.Token);
            settings.ChatWorkspaces.Add(workspace);
            try { settings.Save(); } catch { settings.ChatWorkspaces.Remove(workspace); throw; }
            selectedContainers.Add(workspace.Id);
            await EnsureContainerRunningAsync(workspace, creationCancellation.Token);
            if (!closing) CreateChat(workspace);
        }
        catch (Exception ex) {
            if (!settings.ChatWorkspaces.Contains(workspace)) {
                try {
                    using CancellationTokenSource cleanupTimeout = new(TimeSpan.FromSeconds(10));
                    await preferredContainerRuntime.RemoveAsync(id, cleanupTimeout.Token);
                    if (Directory.Exists(workspace.Directory)) Directory.Delete(workspace.Directory);
                }
                catch (Exception cleanupError) { System.Diagnostics.Debug.WriteLine(cleanupError); }
            }
            if (!closing && ex is not OperationCanceledException) ShowError("コンテナ環境を作成できません: " + ex.Message);
        }
        finally {
            creatingContainer = false;
            containerCreationCancellation = null;
            containerCreationFinished?.TrySetResult();
            containerCreationFinished = null;
            if (!closing) { NewContainerButton.IsEnabled = true; SetChatActivity(""); RefreshSessions(); }
        }
    }
}
