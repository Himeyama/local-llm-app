using System.Text.Json.Nodes;
using LocalLlm.Gui.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace LocalLlm.Gui;

public sealed partial class MainWindow
{
    McpHttpServer? mcpServer;
    McpTurn? activeMcpTurn;
    readonly Dictionary<string, McpTurn> mcpTurns = new();
    readonly Queue<string> mcpTurnOrder = new();
    bool mcpDialogOpen;

    sealed class McpTurn(string chatId)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string ChatId { get; } = chatId;
        public string Status { get; set; } = "running";
        public string? Answer { get; set; }
        public bool CancellationRequested { get; set; }
        public object Snapshot() => new { turnId = Id, chatId = ChatId, status = Status, answer = Answer };
    }

    async Task ShowMcpAsync()
    {
        if (mcpDialogOpen) return;
        mcpDialogOpen = true;
        try
        {
            TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
            TextBox endpoint = new() { Header = "エンドポイント", Text = McpHttpServer.Endpoint, IsReadOnly = true };
            Button toggle = new();
            Button copy = new() { Content = "接続トークンをコピー" };
            StackPanel actions = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
            actions.Children.Add(toggle);
            actions.Children.Add(copy);
            StackPanel content = new() { Spacing = 12 };
            content.Children.Add(endpoint);
            content.Children.Add(status);
            content.Children.Add(actions);
            void Refresh(string? error = null)
            {
                status.Text = error ?? (mcpServer == null ? "停止中" : "実行中。トークンは停止またはアプリ終了まで有効です。");
                toggle.Content = mcpServer == null ? "MCP を開始" : "MCP を停止";
                copy.IsEnabled = mcpServer != null;
            }
            toggle.Click += async (_, _) => {
                toggle.IsEnabled = copy.IsEnabled = false;
                string? error = null;
                try
                {
                    if (mcpServer is { } server)
                    {
                        mcpServer = null;
                        if (activeMcpTurn != null) CancelMcpTurn(activeMcpTurn);
                        await server.StopAsync();
                        mcpTurns.Clear();
                        mcpTurnOrder.Clear();
                    }
                    else await StartMcpAsync();
                }
                catch (Exception ex) { error = "MCP の状態を変更できません: " + ex.Message; }
                finally { toggle.IsEnabled = true; Refresh(error); }
            };
            copy.Click += (_, _) => {
                if (mcpServer is not { } server) return;
                Execute(() => {
                    DataPackage data = new();
                    data.SetText(server.Token);
                    if (!Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
                        throw new InvalidOperationException("接続トークンをコピーできませんでした。");
                    status.Text = "接続トークンをコピーしました。";
                });
            };
            Refresh();
            ContentDialog dialog = new() {
                XamlRoot = RootLayout.XamlRoot, Title = "アプリ操作 MCP", Content = content, CloseButtonText = "閉じる"
            };
            dialog.Closing += (_, args) => { if (!toggle.IsEnabled && !closing) args.Cancel = true; };
            await dialog.ShowAsync();
        }
        catch (Exception ex) { if (!closing) ShowError(ex.Message); }
        finally { mcpDialogOpen = false; }
    }

    async Task StartMcpAsync()
    {
        McpHttpServer started = await McpHttpServer.StartAsync(CallMcpToolAsync);
        if (closing) await started.StopAsync();
        else mcpServer = started;
    }

    void CloseMcp()
    {
        if (mcpServer is not { } server) return;
        mcpServer = null;
        _ = StopAsync();
        async Task StopAsync()
        {
            try { await server.StopAsync(); }
            catch (Exception ex) { App.Trace(ex.Message); }
        }
    }

    Task<object> CallMcpToolAsync(string name, JsonObject args, CancellationToken cancellationToken)
    {
        TaskCompletionSource<object> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () => {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (closing || mcpServer == null) throw new InvalidOperationException("MCP サーバーは停止しています。");
                completion.TrySetResult(await ExecuteMcpToolAsync(name, args, cancellationToken));
            }
            catch (OperationCanceledException) { completion.TrySetCanceled(); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }))
            completion.TrySetException(new InvalidOperationException("アプリは終了中です。"));
        return completion.Task.WaitAsync(cancellationToken);
    }

    bool McpChatBusy => chatCancellation != null || handlingChatCommand || activeMcpTurn != null;

    async Task<object> ExecuteMcpToolAsync(string name, JsonObject args, CancellationToken cancellationToken)
    {
        string Text(string key) => args[key]?.GetValue<string>() ?? "";
        int offset = args["offset"]?.GetValue<int>() ?? 0;
        ChatSession Session() => FindMcpChat(Text("chatId"));
        switch (name)
        {
            case "app_status":
                return new { page, chatId = currentChat?.Id, chatBusy = McpChatBusy, chatAvailable = ChatAvailable, gitBusy, investigationBusy = investigationCancellation != null };
            case "server_status":
                return McpServerStatus();
            case "server_start":
                if (McpChatBusy || investigationCancellation != null) throw new InvalidOperationException("チャットまたは調査を実行中です。");
                StartServer(new() {
                    ["ModelPath"] = settings.ModelPath, ["MmprojPath"] = settings.MmprojPath, ["ServerExe"] = settings.ServerExe
                }, reportValidationInGui: false);
                return McpServerStatus();
            case "server_stop":
                if (McpChatBusy || investigationCancellation != null) throw new InvalidOperationException("チャットまたは調査を実行中です。");
                if (!runner.IsRunning("llama-server") && ServerActive) throw new InvalidOperationException("GUI が管理しているサーバーだけ停止できます。");
                StopCodexLanProxy();
                runner.Stop("llama-server");
                return McpServerStatus();
            case "settings_get":
                return McpSettings();
            case "settings_update":
                UpdateMcpSettings(args);
                return McpSettings();
            case "chat_list":
                return new {
                    chats = chatSessions.OrderByDescending(chat => chat.UpdatedAt).Skip(offset).Take(50)
                        .Select(chat => new { chatId = chat.Id, title = chat.Title, updatedAt = chat.UpdatedAt, hasWorkspace = chat.Workspace.Length > 0 }).ToArray(),
                    nextOffset = chatSessions.Count - offset > 50 ? offset + 50 : (int?)null
                };
            case "chat_new":
                EnsureMcpChatSelectionAvailable();
                CreateChat(folderlessChats);
                return new { chatId = currentChat?.Id };
            case "chat_select":
                ChatSession selected = Session();
                if (currentChat != selected)
                {
                    EnsureMcpChatSelectionAvailable();
                    SelectChat(selected);
                }
                return new { chatId = selected.Id };
            case "chat_history":
                return McpChatHistory(Session(), offset);
            case "chat_send":
                return StartMcpTurn(Session(), Text("text")).Snapshot();
            case "chat_result":
                return FindMcpTurn(Text("turnId")).Snapshot();
            case "chat_cancel":
                McpTurn turn = FindMcpTurn(Text("turnId"));
                if (turn == activeMcpTurn) CancelMcpTurn(turn);
                return turn.Snapshot();
            case "list_directory":
            case "search_files":
            case "read_file":
                ChatSession session = Session();
                if (session != currentChat || McpChatBusy || gitBusy)
                    throw new InvalidOperationException("作業対象のチャットを選択し、進行中の操作が終わってから実行してください。");
                ChatWorkspace workspace = WorkspaceFor(session);
                if (workspace.IsContainer || string.IsNullOrWhiteSpace(workspace.Directory))
                    throw new InvalidOperationException("ローカル作業フォルダーのあるチャットを選択してください。");
                return await RunWorkToolAsync(new(workspace.Directory, allowWeb: false, allowWrites: false));
            case "web_search":
            case "web_read":
                if (!settings.ChatWebEnabled) throw new InvalidOperationException("GUI の設定でウェブツールは無効です。");
                return await RunWorkToolAsync(new("", allowWeb: true, allowWrites: false));
            default:
                throw new ArgumentException("未対応の MCP ツールです。");
        }

        async Task<string> RunWorkToolAsync(ChatTools tools)
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            return await Task.Run(() => tools.ExecuteAsync(name, args, timeout.Token), timeout.Token);
        }
    }

    object McpServerStatus() => new {
        connected = serverStatus.IsConnected,
        starting = serverStatus.IsStarting,
        managed = runner.IsRunning("llama-server"),
        message = serverStatus.Message,
        lanAccessConfigured = settings.ServerLanAccess
    };

    object McpSettings() => new {
        provider = settings.ChatProvider,
        reasoningEffort = EffectiveChatReasoningEffort,
        showReasoning = settings.ChatShowReasoning,
        webEnabled = settings.ChatWebEnabled,
        guiWritesEnabled = settings.ChatWritesEnabled,
        guiCommandsEnabled = settings.ChatCommandsEnabled,
        lanAccessConfigured = settings.ServerLanAccess
    };

    void UpdateMcpSettings(JsonObject args)
    {
        if (McpChatBusy || chatReasoningDialogOpen) throw new InvalidOperationException("チャットまたは推論設定を操作中です。");
        string? effort = args["reasoningEffort"]?.GetValue<string>();
        if (effort == "high" && !UsesLlamaCppForChat) throw new ArgumentException("このプロバイダーの high レベルには xhigh を指定してください。");
        bool previousVisibility = settings.ChatShowReasoning;
        string previousEffort = settings.ChatReasoningEffort;
        string? previousOverride = settings.LlamaCpp.ChatReasoningOverride;
        try
        {
            settings.ChatShowReasoning = args["showReasoning"]?.GetValue<bool>() ?? previousVisibility;
            if (effort != null)
            {
                if (UsesLlamaCppForChat) settings.LlamaCpp.ChatReasoningOverride = effort;
                else settings.ChatReasoningEffort = effort;
            }
            settings.Save();
        }
        catch
        {
            settings.ChatShowReasoning = previousVisibility;
            settings.ChatReasoningEffort = previousEffort;
            settings.LlamaCpp.ChatReasoningOverride = previousOverride;
            throw;
        }
        ToolTipService.SetToolTip(ChatReasoningButton, "推論レベル: " + ChatContextUsage.ReasoningLabel(EffectiveChatReasoningEffort));
        UpdateReasoningVisibilityButton();
        UpdateChatStatus();
        RenderConversation();
    }

    ChatSession FindMcpChat(string id) => chatSessions.FirstOrDefault(chat => chat.Id == id)
        ?? throw new ArgumentException("チャットが見つかりません。");

    McpTurn FindMcpTurn(string id) => mcpTurns.GetValueOrDefault(id)
        ?? throw new ArgumentException("この MCP 起動中の回答が見つかりません。");

    void EnsureMcpChatSelectionAvailable()
    {
        if (McpChatBusy || gitBusy || selectingSession || attachments.Count > 0)
            throw new InvalidOperationException("操作中、または未送信の添付画像があるため、チャットを変更できません。");
    }

    static object McpChatHistory(ChatSession session, int offset)
    {
        const int pageSize = 20;
        return new {
            chatId = session.Id,
            title = session.Title,
            messages = session.Messages.Skip(offset).Take(pageSize).Select((message, index) => new {
                index = offset + index,
                role = message["role"]?.GetValue<string>(),
                text = MessageText(message),
                incomplete = message["incomplete"]?.GetValue<bool>() ?? false
            }).Where(message => message.role is "user" or "assistant").ToArray(),
            nextOffset = session.Messages.Count - offset > pageSize ? offset + pageSize : (int?)null
        };
    }

    static string MessageText(JsonObject message)
    {
        string text = message["content"] switch {
            JsonValue value when value.TryGetValue(out string? content) => content,
            JsonArray parts => string.Join("\n", parts.OfType<JsonObject>().Where(part => part["type"]?.GetValue<string>() == "text")
                .Select(part => part["text"]?.GetValue<string>())),
            _ => ""
        };
        const int limit = 32_000;
        if (text.Length <= limit) return text;
        int end = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
        return text[..end] + "\n[省略]";
    }

    McpTurn StartMcpTurn(ChatSession session, string text)
    {
        if (session != currentChat || McpChatBusy || gitBusy || investigationCancellation != null ||
            pendingMessages.GetValueOrDefault(session.Id) is { Count: > 0 })
            throw new InvalidOperationException("対象のチャットを選択し、実行中および送信待ちの操作を終えてください。");
        if (!ChatAvailable) throw new InvalidOperationException("チャットのプロバイダーに接続できません。");
        if (ChatGoal.FindActive(session) != null) throw new InvalidOperationException("目標が有効なチャットは GUI から操作してください。");
        text = text.Trim();
        if (text.Length == 0 || text.StartsWith('/')) throw new ArgumentException("空欄やスラッシュコマンドに代えて、送信する本文を指定してください。");
        McpTurn turn = new(session.Id);
        mcpTurns.Add(turn.Id, turn);
        mcpTurnOrder.Enqueue(turn.Id);
        if (mcpTurnOrder.Count > 32) mcpTurns.Remove(mcpTurnOrder.Dequeue());
        activeMcpTurn = turn;
        _ = RunMcpTurnAsync(turn, session, text);
        return turn;
    }

    async Task RunMcpTurnAsync(McpTurn turn, ChatSession session, string text)
    {
        JsonObject message = new() { ["role"] = "user", ["content"] = text };
        Queue<JsonObject> pending = new();
        pending.Enqueue(message);
        try
        {
            bool completed = await GenerateChatTurnAsync(session, message, pending, enableToolCalls: false);
            turn.Status = turn.CancellationRequested ? "cancelled" : completed ? "completed" : "failed";
            if (pending.Count == 0 && session.Messages.LastOrDefault() is { } last && last["role"]?.GetValue<string>() == "assistant")
                turn.Answer = MessageText(last);
        }
        catch (Exception ex)
        {
            turn.Status = "failed";
            if (!closing) ShowError(ex.Message);
        }
        finally
        {
            activeMcpTurn = null;
            if (!closing) UpdateChatControls();
        }
    }

    void CancelMcpTurn(McpTurn turn)
    {
        turn.CancellationRequested = true;
        turn.Status = "cancelling";
        chatCancellation?.Cancel();
    }
}
