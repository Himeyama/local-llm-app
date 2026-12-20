using System.Text.Json.Nodes;

namespace LocalLlm.Gui.Services;

public static class ChatSubagent
{
    public static async Task<string> RunAsync(JsonObject args, ChatTools tools, Func<ChatSession, ChatTools, CancellationToken, Task> generate, CancellationToken ct)
    {
        if (!tools.EnableSubagent) throw new InvalidOperationException("サブエージェントの再帰呼び出しはできません。");
        string task = args["task"]?.GetValue<string>()?.Trim() ?? "";
        if (task.Length == 0 || task.Length > 12000) throw new ArgumentException("調査内容は 1〜12000 文字で指定してください。");
        var session = new ChatSession { Messages = new() { new JsonObject { ["role"] = "user", ["content"] = task + "\n\n調査結果を簡潔に報告し、根拠となるパスや出典、未確認事項を示してください。" } } };
        await generate(session, tools.CreateSubagentTools(), ct);
        ct.ThrowIfCancellationRequested();
        string result = session.Messages.LastOrDefault(m => m["role"]?.GetValue<string>() == "assistant" && m["tool_calls"] == null)?["content"]?.GetValue<string>() ?? "";
        if (string.IsNullOrWhiteSpace(result)) throw new IOException("サブエージェントから報告を取得できませんでした。");
        return result.Length <= 12000 ? result : result[..12000] + "\n[報告は長さの上限で切り詰められました]";
    }
}
