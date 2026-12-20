using System.Text.Json.Nodes;

namespace LocalLlm.Gui.Services;

public static class ChatToolDisplay
{
    public record Section(string Heading, string Content, string? Language = null, int? StartLine = null);

    public static JsonObject? Arguments(IEnumerable<JsonObject> messages, string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        foreach (var message in messages)
            if (message["tool_calls"] is JsonArray calls)
                foreach (var call in calls)
                    if (call?["id"]?.GetValue<string>() == id)
                    {
                        try { return JsonNode.Parse(call["function"]?["arguments"]?.GetValue<string>() ?? "") as JsonObject; }
                        catch (System.Text.Json.JsonException) { return null; }
                    }
        return null;
    }

    public static IReadOnlyList<Section> Sections(string name, string result, JsonObject? args)
    {
        string? Arg(string key) => args?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        bool failed = result.StartsWith("ツール失敗:", StringComparison.Ordinal) || result.StartsWith("ツールは中断", StringComparison.Ordinal);
        if (name == ChatQuestion.ToolName)
        {
            var sections = new List<Section>();
            if (Arg("question") is { } question) sections.Add(new("質問", question));
            try
            {
                if (!failed && JsonNode.Parse(result) is JsonObject reply)
                {
                    var answer = reply["status"]?.ToString() == "skipped" ? "スキップしました。" : reply["answer"]?.ToString();
                    if (answer != null) { sections.Add(new("回答", answer)); return sections; }
                }
            }
            catch (System.Text.Json.JsonException) { }
            sections.Add(new("結果", result));
            return sections;
        }
        if (name == "subagent") return new[] { new Section("調査内容", Arg("task") ?? ""), new Section("調査結果", result) };
        if (name == "execute_command")
        {
            List<Section> sections = [];
            if (Arg("command") is { Length: > 0 } script) sections.Add(new("実行コマンド", script));
            try
            {
                if (JsonNode.Parse(result) is JsonObject command && command.ContainsKey("stdout") && command.ContainsKey("stderr") && command.ContainsKey("exit_code"))
                {
                    string Field(string key) => command[key]?.ToString() ?? "";
                    if (sections.Count == 0 && Field("command") is { Length: > 0 } savedScript) sections.Add(new("実行コマンド", savedScript));
                    var stdout = Field("stdout"); var stderr = Field("stderr");
                    if (stdout.Length > 0) sections.Add(new("標準出力", stdout));
                    if (stderr.Length > 0) sections.Add(new("標準エラー出力", stderr));
                    sections.Add(new("終了コード", Field("exit_code")));
                    foreach (var key in new[] { "timed_out", "stdout_truncated", "stderr_truncated" })
                        if (command[key]?.ToString().Equals("true", StringComparison.OrdinalIgnoreCase) == true) sections.Add(new("状態", key + ": true"));
                    return sections;
                }
            }
            catch (System.Text.Json.JsonException) { }
            sections.Add(new("内容", result));
            return sections;
        }
        if (name is "read_file" or "write_file" or "edit_file")
        {
            var sections = new List<Section>();
            if (Arg("path") is { } path) sections.Add(new("ファイルパス", path));
            if (failed || name == "read_file") sections.Add(new("内容", result));
            else if (name == "write_file" && Arg("content") is { } content) { sections.Add(new("内容", content)); sections.Add(new("結果", result)); }
            else if (name == "edit_file" && Arg("old_text") is { } old && Arg("new_text") is { } replacement)
            {
                static IEnumerable<string> Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(line => line);
                var diff = string.Join("\n", Lines(old).Select(line => "- " + line).Concat(Lines(replacement).Select(line => "+ " + line)));
                int? startLine = null;
                var marker = "\n変更開始行: ";
                int markerIndex = result.LastIndexOf(marker, StringComparison.Ordinal);
                if (markerIndex >= 0 && int.TryParse(result[(markerIndex + marker.Length)..], out int parsedLine) && parsedLine > 0)
                { startLine = parsedLine; result = result[..markerIndex]; }
                sections.Add(new("差分", diff, "diff", startLine)); sections.Add(new("結果", result));
            }
            else sections.Add(new("結果", result));
            return sections;
        }
        if (name == "web_read")
        {
            var url = Arg("url"); var content = result;
            if (result.StartsWith("Source: ", StringComparison.Ordinal) && result.IndexOf('\n') is int newline && newline >= 0)
            { url = result[8..newline]; content = result[(newline + 1)..]; }
            var sections = new List<Section>();
            if (url != null) sections.Add(new("URL", url));
            sections.Add(new("内容", content)); return sections;
        }
        if (name == "list_directory")
        {
            try
            {
                if (JsonNode.Parse(result) is JsonObject listing && listing["path"] is JsonValue pathValue && pathValue.TryGetValue<string>(out var path) &&
                    listing["entries"] is JsonArray entries && listing["total_entries"] is JsonValue totalValue && totalValue.TryGetValue<int>(out var total) &&
                    entries.All(entry => entry is JsonObject obj && obj["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out _) && obj["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out _)))
                {
                    var lines = entries.Select(entry => (entry!["type"]!.GetValue<string>() switch { "directory" => "[フォルダー] ", "file" => "[ファイル] ", var type => "[" + type + "] " }) + entry["name"]!.GetValue<string>()).ToList();
                    if (lines.Count == 0) lines.Add("（項目はありません）");
                    lines.Add(""); lines.Add($"表示: {entries.Count} 件 / 全 {total} 件");
                    if (listing["next_offset"] is JsonValue next && next.TryGetValue<int>(out var offset)) lines.Add($"続きあり（次の開始位置: {offset}）");
                    return new[] { new Section("フォルダー", path), new Section("一覧", string.Join("\n", lines)) };
                }
            }
            catch (System.Text.Json.JsonException) { }
        }
        if (name == "search_files") return new[] { new Section("検索内容", Arg("query") ?? "（取得できません）"), new Section("検索結果", result) };
        if (name == "web_search") result = ChatBrowserSearch.FormatForDisplay(result);
        return new[] { new Section("内容", result) };
    }

    public static bool IsToolTurn(JsonObject message) => message["role"]?.GetValue<string>() == "tool" ||
        (message["role"]?.GetValue<string>() == "assistant" && message["tool_calls"] is JsonArray { Count: > 0 } &&
         (message["content"] == null || message["content"] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length == 0 || message["content"] is JsonArray { Count: 0 }));

    public static string Activity(string name, JsonObject arguments)
    {
        if (name == "subagent") return "サブエージェントが調査しています…";
        if (name == ChatQuestion.ToolName) return "質問への回答を待っています…";
        string? Value(string key) => arguments[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var target = name switch
        {
            "execute_command" => Value("command"),
            "list_directory" or "read_file" or "write_file" or "edit_file" => Value("path"),
            "web_search" when Value("query") is { Length: > 0 } query => "https://search.yahoo.co.jp/search?p=" + Uri.EscapeDataString(query.Trim()).Replace("%20", "+").Replace("~", "%7E").Replace("%2A", "*") + "&ei=UTF-8",
            "web_read" => Value("url"),
            "browser" => Value("url") ?? Value("value"),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(target)) return "実行中…: " + name;
        target = string.Join(" ", target.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return target + (name switch { "web_search" => " を検索中…", "list_directory" or "read_file" => " を読み込み中…", "write_file" or "edit_file" => " を書き込み中…", _ => " を実行中…" });
    }
}
