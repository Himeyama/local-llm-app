using System.Net;
using System.Text.Json;

namespace LocalLlm.Gui.Services;

public sealed record LlmRequestLog(DateTime Time, string Endpoint, string Body, string Prompt);

public sealed class RequestLogHandler : DelegatingHandler
{
    public static event Action<LlmRequestLog>? Recorded;
    public RequestLogHandler() : base(new HttpClientHandler()) { }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content != null)
        {
            var body = await request.Content.ReadAsStringAsync(cancellationToken);
            var endpoint = request.RequestUri?.GetLeftPart(UriPartial.Path) ?? "";
            var entry = new LlmRequestLog(DateTime.Now, endpoint, body, FindPrompt(body));
            try { Recorded?.Invoke(entry); } catch { /* Logging must not interrupt inference. */ }
        }
        return await base.SendAsync(request, cancellationToken);
    }

    private static string FindPrompt(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            foreach (var collectionName in new[] { "messages", "contents" })
            {
                if (!root.TryGetProperty(collectionName, out var messages) || messages.ValueKind != JsonValueKind.Array) continue;
                var all = messages.EnumerateArray().ToArray();
                foreach (var message in all.Reverse())
                {
                    if (!message.TryGetProperty("role", out var role)) continue;
                    var kind = role.GetString();
                    if (kind is not ("user" or "assistant" or "model" or "tool")) continue;
                    if (kind == "tool") {
                        var name = message.TryGetProperty("name", out var toolName) ? toolName.GetString() : null;
                        if (string.IsNullOrEmpty(name) && message.TryGetProperty("tool_call_id", out var id)) {
                            foreach (var previous in all.Reverse()) {
                                if (!previous.TryGetProperty("tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Array) continue;
                                foreach (var call in calls.EnumerateArray())
                                    if (call.TryGetProperty("id", out var callId) && callId.GetString() == id.GetString() && call.TryGetProperty("function", out var function) && function.TryGetProperty("name", out var functionName)) name = functionName.GetString();
                                if (!string.IsNullOrEmpty(name)) break;
                            }
                        }
                        return "ツール: " + (name ?? "（名前なし）");
                    }
                    if (message.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array) {
                        foreach (var part in parts.EnumerateArray()) {
                            if (part.TryGetProperty("functionResponse", out var response) && response.TryGetProperty("name", out var name)) return "ツール: " + name.GetString();
                        }
                        return (kind == "user" ? "ユーザー: " : "アシスタント: ") + Text(parts);
                    }
                    if (message.TryGetProperty("content", out var content)) return (kind == "user" ? "ユーザー: " : "アシスタント: ") + Text(content);
                }
            }
        }
        catch (JsonException) { }
        return "（プロンプトなし）";
    }
    private static string Text(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? "";
        if (value.ValueKind == JsonValueKind.Array) return string.Join(" ", value.EnumerateArray().Select(Text).Where(s => s.Length > 0));
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("text", out var text)) return Text(text);
        return "";
    }
}
