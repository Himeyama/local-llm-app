using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LocalLlm.Gui.Services;

static void Assert(bool ok, string message) { if (!ok) throw new Exception(message); }
static async Task Reject(Func<Task> action, string message)
{
    try { await action(); } catch (Exception e) when (e is IOException or ArgumentException or InvalidDataException) { return; }
    throw new Exception(message);
}
static JsonObject Args(string json) => JsonNode.Parse(json)!.AsObject();
Assert(!new Settings().ChatOutputCompressionEnabled && !Settings.Deserialize("{}").ChatOutputCompressionEnabled, "Compression must default to disabled");
var buildOutput = new JsonObject { ["command"] = "dotnet build", ["exit_code"] = 0, ["timed_out"] = false, ["stdout_truncated"] = false, ["stderr_truncated"] = false, ["stderr"] = "", ["stdout"] = "Microsoft (R) Build Engine version 17.0\n  Determining projects to restore...\n  All projects are up-to-date for restore.\nProject -> output.dll\nBuild succeeded.\n" };
var compactedBuild = Args(ChatOutputCompression.CompressCommandResult(buildOutput.ToJsonString()));
Assert(compactedBuild["stdout"]!.GetValue<string>().Contains("Project -> output.dll") && !compactedBuild["stdout"]!.GetValue<string>().Contains("Determining projects"), "Build output compression should retain results and omit boilerplate");
buildOutput["exit_code"] = 1;
Assert(ChatOutputCompression.CompressCommandResult(buildOutput.ToJsonString()) == buildOutput.ToJsonString(), "Failed builds must retain all output");
buildOutput["exit_code"] = 0; buildOutput["command"] = "dotnet build | findstr output";
Assert(ChatOutputCompression.CompressCommandResult(buildOutput.ToJsonString()) == buildOutput.ToJsonString(), "Pipelines must retain all output");
Assert(!ChatToolDisplay.IsToolTurn(Args("{\"role\":\"assistant\",\"content\":\"Trying again\",\"tool_calls\":[{\"id\":\"next\"}]}")), "Assistant explanations must end the tool group even with tool calls");
Assert(ChatToolDisplay.IsToolTurn(Args("{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"next\"}]}")), "Invisible tool calls must keep consecutive tool results together");
Assert(!ChatToolDisplay.IsToolTurn(Args("{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"Next\"}],\"tool_calls\":[{\"id\":\"next\"}]}")), "Assistant content parts must end the tool group");
Assert(ChatToolDisplay.IsToolTurn(Args("{\"role\":\"tool\",\"content\":\"done\"}")), "Tool results must stay in the tool group");
Assert(!ChatToolDisplay.IsToolTurn(Args("{\"role\":\"assistant\",\"content\":\"Final answer\"}")) && !ChatToolDisplay.IsToolTurn(Args("{\"role\":\"user\",\"content\":\"Next question\"}")), "Final answers and user messages must end the tool group");
Assert(ChatToolDisplay.Activity("execute_command", Args("{\"command\":\"git status\\n--short\"}")) == "git status --short を実行中…", "Command activity should show a single-line command");
Assert(ChatToolDisplay.Activity("read_file", Args("{\"path\":\"notes/a.txt\"}")) == "notes/a.txt を読み込み中…", "File activity should show the path");
Assert(ChatToolDisplay.Activity("write_file", Args("{\"path\":\"a.txt\",\"content\":\"secret\"}")) == "a.txt を書き込み中…", "Write activity should not expose file content");
Assert(ChatToolDisplay.Activity("web_search", Args("{\"query\":\"hello world\"}")) == "https://search.yahoo.co.jp/search?p=hello+world&ei=UTF-8 を検索中…", "Search activity should show its search URL");
var displayArgs = Args("{\"path\":\"a.txt\",\"old_text\":\"old\\nline\",\"new_text\":\"new\\nline\"}");
var displayCalls = new[] { new JsonObject { ["tool_calls"] = new JsonArray { new JsonObject { ["id"] = "edit", ["function"] = new JsonObject { ["arguments"] = displayArgs.ToJsonString() } } } } };
Assert(ChatToolDisplay.Arguments(displayCalls, "edit")?["path"]?.GetValue<string>() == "a.txt", "Tool call arguments must be matched by ID");
var editSections = ChatToolDisplay.Sections("edit_file", "saved\n変更開始行: 12", displayArgs);
Assert(editSections[0].Content == "a.txt" && editSections[1].Heading == "差分" && editSections[1].Language == "diff" && editSections[1].StartLine == 12 && editSections[1].Content == "- old\n- line\n+ new\n+ line", "File edits must display their path, starting line and diff");
Assert(!ChatToolDisplay.Sections("edit_file", "ツール失敗: missing", displayArgs).Any(s => s.Language == "diff"), "Failed edits must not display a successful diff");
var commandArgs = new JsonObject { ["command"] = "Write-Output 'a'\n  Write-Output 'b'" };
var commandSections = ChatToolDisplay.Sections("execute_command", "{\"stdout\":\"a\\nb\",\"stderr\":\"error\",\"exit_code\":7,\"timed_out\":false}", commandArgs);
Assert(commandSections.Count == 4 && commandSections[0].Heading == "実行コマンド" && commandSections[0].Content == "Write-Output 'a'\n  Write-Output 'b'" && commandSections[1].Content == "a\nb" && commandSections[2].Content == "error" && commandSections[3].Content == "7", "Command details must preserve the multiline script and show output streams and exit code separately");
var failedCommand = ChatToolDisplay.Sections("execute_command", "ツール失敗: invalid directory", commandArgs);
Assert(failedCommand.Count == 2 && failedCommand[0] == commandSections[0] && failedCommand[1].Content == "ツール失敗: invalid directory", "Command failures must retain the script and error text");
var emptyStreams = ChatToolDisplay.Sections("execute_command", "{\"stdout\":\"\",\"stderr\":\"\",\"exit_code\":0}", null);
Assert(emptyStreams.Count == 1 && emptyStreams[0].Heading == "終了コード", "Empty output streams must be omitted while retaining the exit code");
var savedCommand = ChatToolDisplay.Sections("execute_command", "{\"command\":\"echo hi\",\"stdout\":\"hi\\n\",\"stderr\":\"\",\"exit_code\":0}", null);
Assert(savedCommand[0].Heading == "実行コマンド" && savedCommand[0].Content == "echo hi", "A saved command must be displayed when the original tool call is unavailable");
var stderrOnly = ChatToolDisplay.Sections("execute_command", "{\"stdout\":\"\",\"stderr\":\"error\",\"exit_code\":1}", null);
Assert(stderrOnly.Count == 2 && stderrOnly[0].Heading == "標準エラー出力", "A nonempty stream must remain visible when the other is empty");
var webSections = ChatToolDisplay.Sections("web_read", "Source: https://example.com/final\n<html>page</html>", Args("{\"url\":\"https://example.com\"}"));
Assert(webSections[0].Content == "https://example.com/final" && webSections[1].Content == "<html>page</html>", "Web display must preserve the final URL and source");
var searchSections = ChatToolDisplay.Sections("search_files", "notes/a.txt:2: world", Args("{\"query\":\"world\"}"));
Assert(searchSections.Count == 2 && searchSections[0].Heading == "検索内容" && searchSections[0].Content == "world" && searchSections[1].Heading == "検索結果" && searchSections[1].Content == "notes/a.txt:2: world", "File search must display its query and results separately");
var listingSections = ChatToolDisplay.Sections("list_directory", "{\"path\":\"s3-web\",\"entries\":[{\"name\":\"README.md\",\"type\":\"file\"},{\"name\":\"src\",\"type\":\"directory\"}],\"total_entries\":3,\"next_offset\":2}", null);
Assert(listingSections[0].Content == "s3-web" && listingSections[1].Content.Contains("[ファイル] README.md") && listingSections[1].Content.Contains("[フォルダー] src") && listingSections[1].Content.Contains("全 3 件") && listingSections[1].Content.Contains("開始位置: 2"), "Directory listings must show readable entries and pagination");
Assert(ChatToolDisplay.Sections("list_directory", "ツール失敗: missing", null)[0].Content == "ツール失敗: missing", "Listing errors must remain visible");
var originalUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
try {
    System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("ja-JP");
    Assert(ChatEnvironment.Instructions("").Contains("最終回答まで日本語"), "Japanese must persist across tool calls");
    Assert(ChatEnvironment.DisplayLanguage().Contains("Japanese") && ChatEnvironment.DisplayLanguage().Contains("ja-JP"), "Japanese OS UI language must be identified");
    System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
    Assert(ChatEnvironment.DisplayLanguage().Contains("English") && ChatEnvironment.DisplayLanguage().Contains("en-US"), "English OS UI language must be identified");
} finally { System.Globalization.CultureInfo.CurrentUICulture = originalUiCulture; }
var interruptedTranscript = new ChatSession { Messages = new() { Args("{\"role\":\"user\",\"content\":\"first\"}"), Args("{\"role\":\"assistant\",\"tool_calls\":[{\"id\":\"call\"}]}"), Args("{\"role\":\"tool\",\"tool_call_id\":\"call\",\"content\":\"done\"}") } };
ChatInterruption.CompleteTranscript(interruptedTranscript);
Assert(interruptedTranscript.Messages.Count == 4 && interruptedTranscript.Messages[2]["content"]!.GetValue<string>() == "done" && interruptedTranscript.Messages[3]["role"]!.GetValue<string>() == "assistant", "Interruption must preserve tool results and complete the turn");
var partialTranscript = new ChatSession { Messages = new() { Args("{\"role\":\"assistant\",\"content\":\"partial\",\"incomplete\":true}") } };
ChatInterruption.CompleteTranscript(partialTranscript);
Assert(partialTranscript.Messages.Count == 1 && partialTranscript.Messages[0]["incomplete"] == null && partialTranscript.Messages[0]["content"]!.GetValue<string>().StartsWith("partial"), "Interruption must preserve and close an incomplete answer");
var finishedTranscript = new ChatSession { Messages = new() { Args("{\"role\":\"assistant\",\"content\":\"finished\"}") } };
ChatInterruption.CompleteTranscript(finishedTranscript);
Assert(finishedTranscript.Messages.Count == 1 && finishedTranscript.Messages[0]["content"]!.GetValue<string>() == "finished", "A completed answer must remain unchanged");
var displayJson = new JsonObject { ["command"] = "first\nsecond", ["stdout"] = "one\r\ntwo\nthree", ["path"] = @"C:\notes\report.txt" }.ToJsonString();
var displayedResult = ChatCommandExecution.FormatForDisplay(displayJson);
Assert(displayedResult.Contains("first\nsecond") && displayedResult.Contains("one\r\ntwo\nthree"), "Command display must render LF and CRLF escapes as line breaks");
Assert(displayedResult.Contains(@"C:\\notes\\report.txt"), "Command display must preserve literal backslashes in paths");
Assert(ChatCommandExecution.FormatForDisplay("ツール失敗: invalid") == "ツール失敗: invalid", "Command display must preserve non-JSON errors");
static string Chunk(JsonObject delta, string? finish = null) => "data: " + new JsonObject { ["choices"] = new JsonArray { new JsonObject { ["delta"] = delta, ["finish_reason"] = finish } } }.ToJsonString() + "\n\n";
static string Call(int index, string? id, string? name, string fragment) => Chunk(new JsonObject { ["tool_calls"] = new JsonArray { new JsonObject { ["index"] = index, ["id"] = id, ["function"] = new JsonObject { ["name"] = name, ["arguments"] = fragment } } } });
var questionArgs = Args("""{"question":"どちらにしますか？","options":["赤","青"]}""");
foreach (bool gemini in new[] { false, true })
{
    var handler = new MockHandler();
    if (gemini)
    {
        handler.Responses.Enqueue("data: {\"candidates\":[{\"content\":{\"parts\":[{\"functionCall\":{\"name\":\"request_user_input\",\"args\":" + questionArgs.ToJsonString() + "}}]},\"finishReason\":\"STOP\"}]}\n\n");
        handler.Responses.Enqueue("data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"続けます。\"}]},\"finishReason\":\"STOP\"}]}\n\n");
    }
    else
    {
        handler.Responses.Enqueue(Call(0, "ask", ChatQuestion.ToolName, questionArgs.ToJsonString()) + Chunk(new(), "tool_calls") + "data: [DONE]\n\n");
        handler.Responses.Enqueue(Chunk(new() { ["content"] = "続けます。" }, "stop") + "data: [DONE]\n\n");
    }

    var shown = new TaskCompletionSource<ChatQuestion>(TaskCreationOptions.RunContinuationsAsynchronously);
    var reply = new TaskCompletionSource<ChatQuestionAnswer?>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var http = new HttpClient(handler);
    var session = new ChatSession { Messages = new() { new() { ["role"] = "user", ["content"] = "色を決めてから進めてください。" } } };
    var tools = new ChatTools("", false, false, askUser: (question, ct) =>
    {
        shown.SetResult(question);
        return reply.Task.WaitAsync(ct);
    });
    var generation = gemini
        ? new GeminiChatClient(http, "http://localhost/gemini").GenerateAsync(session, tools, new SilentProgress(), () => { }, timeout.Token)
        : new ChatClient(http).GenerateAsync(session, tools, new SilentProgress(), () => { }, timeout.Token);
    var question = await shown.Task.WaitAsync(timeout.Token);
    Assert(question.Text == "どちらにしますか？" && question.Options.SequenceEqual(new[] { "赤", "青" }), "The model question and choices must reach the UI");
    Assert(handler.Requests.Count == 1 && !generation.IsCompleted, "Generation must wait for the user's answer");
    var answer = gemini ? new ChatQuestionAnswer("緑\n明るめ", true) : new ChatQuestionAnswer("青", false);
    reply.SetResult(answer);
    await generation.WaitAsync(timeout.Token);
    var response = gemini
        ? handler.Requests[1]["contents"]!.AsArray().Last()!["parts"]![0]!["functionResponse"]!["response"]!["result"]!.GetValue<string>()
        : handler.Requests[1]["messages"]!.AsArray().Last()!["content"]!.GetValue<string>();
    var result = Args(response);
    Assert(result["answer"]!.GetValue<string>() == answer.Text && result["is_other"]!.GetValue<bool>() == answer.IsOther && session.Messages[^2]["content"]!.GetValue<string>() == response,
        "The selected choice or free-text answer must reach the model and be saved in the transcript");
}
var skipQuestions = new ChatTools("", false, false, askUser: (question, ct) => Task.FromResult<ChatQuestionAnswer?>(null));
Assert(Args(await skipQuestions.ExecuteAsync(ChatQuestion.ToolName, questionArgs, default))["status"]!.GetValue<string>() == "skipped", "Skipping must return a tool result without an answer");
await Reject(() => skipQuestions.ExecuteAsync(ChatQuestion.ToolName, Args("""{"question":"どちら？","options":["青","青"]}"""), default), "Duplicate choices must not open the question UI");
Console.WriteLine("Interactive question tests passed for OpenAI-compatible chat and Gemini.");
static string Usage(int prompt, int completion) => "data: " + new JsonObject { ["choices"] = new JsonArray(), ["usage"] = new JsonObject { ["prompt_tokens"] = prompt, ["completion_tokens"] = completion, ["total_tokens"] = prompt + completion, ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = prompt / 2 } } }.ToJsonString() + "\n\n";
var repeatedSentence = "`write_file` は、テキストファイルの作成、または改変を行う機能です。";
var repetitive = new StringBuilder(string.Join("\n\n", Enumerable.Repeat(repeatedSentence, 4)));
Assert(ChatRepetitionGuard.TrimRepeatedTail(repetitive) && repetitive.ToString().Trim() == repeatedSentence, "Repeated sentences must be trimmed");
Assert(!ChatRepetitionGuard.TrimRepeatedTail(new StringBuilder(string.Join("\n", Enumerable.Repeat(repeatedSentence, 3)))), "Three repetitions must not trigger the guard");

Assert(ChatContextUsage.Maximum(Args("{\"default_generation_settings\":{\"n_ctx\":32768},\"total_slots\":4}")) == 32768, "Maximum must use per-slot server context");
Assert(ChatContextUsage.Maximum(Args("{\"default_generation_settings\":{\"n_ctx\":0}}")) == null, "Invalid maximum context accepted");
Assert(ChatContextUsage.Maximum(Args("{}")) == null, "Unavailable maximum must remain unknown");
Assert(ChatContextUsage.Total(Args("{\"prompt_tokens\":90,\"completion_tokens\":10}")) == 100, "Split token usage not summed");
Assert(ChatContextUsage.Total(Args("{\"total_tokens\":-1}")) == null, "Negative token usage accepted");
Assert(ChatContextUsage.Total(Args("{\"prompt_tokens\":2147483647,\"completion_tokens\":1}")) == null, "Overflow token usage accepted");
Assert(new[] { "none", "low", "medium", "high", "xhigh" }.Select(ChatContextUsage.ReasoningLabel).SequenceEqual(new[] { "無効", "低", "中", "高", "最高" }), "Reasoning labels incorrect");
Assert(ChatCommands.Parse(" /clear ") == "clear" && ChatCommands.Parse("/compress") == "compress" && ChatCommands.Parse("/compact") == "compress", "Chat command aliases incorrect");
Assert(ChatCommands.Parse("/clear something") == null && ChatCommands.Parse("通常の会話") == null, "Ordinary messages interpreted as commands");

var root = Path.Combine(Path.GetTempPath(), "LocalLlmChat-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var geminiHandler = new GeminiHandler();
    var geminiSession = new ChatSession();
    geminiSession.Messages.Add(new JsonObject { ["role"] = "user", ["content"] = "こんにちは" });
    var geminiProgress = new CapturingProgress();
    await new GeminiChatClient(new HttpClient(geminiHandler), "http://localhost/custom:stream").GenerateAsync(geminiSession, new ChatTools(root, false, false), geminiProgress, () => { }, default, "medium", customSystemPrompt: "custom test");
    Assert(geminiHandler.Path == "/custom:stream" && geminiSession.Messages.Last()["content"]!.GetValue<string>() == "こんにちは世界" && geminiSession.ContextTokens == 7, "Gemini custom URL, SSE chunks or usage failed");
    var geminiSystem = geminiHandler.Request!["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>();
    Assert(geminiSystem.Contains("custom test") && geminiSystem.Contains(ChatEnvironment.DisplayLanguage()), "Gemini must receive the OS display language");
    Assert(geminiSystem.Contains("Python:") && geminiSystem.Contains("Node.js:") && geminiSystem.Contains("Windows PowerShell:") && geminiSystem.Contains("execute_command is disabled"), "Gemini must receive runtime availability and tool state");
    Assert(geminiHandler.ContentLength == geminiHandler.BodyLength && geminiHandler.ContentLength > 0, "Gemini request must include the UTF-8 Content-Length");
    foreach (var (method, header, expected) in new[] { ("none", "Authorization", ""), ("bearer", "Authorization", "Bearer test-key"), ("api-key", "api-key", "test-key"), ("x-api-key", "x-api-key", "test-key") }) {
        var authHandler = new GeminiHandler();
        await new GeminiChatClient(new HttpClient(authHandler), "http://localhost/custom:stream", method, "test-key").GenerateAsync(new ChatSession(), new ChatTools(root, false, false), new SilentProgress(), () => { }, default);
        Assert(authHandler.Headers.TryGetValue(header, out string? actual) ? actual == expected : expected == "", "Gemini authentication header incorrect: " + method);
        Assert(authHandler.Headers.Count == (method == "none" ? 0 : 1), "Unexpected Gemini authentication headers: " + method);
    }
    Assert(geminiHandler.Request!["generationConfig"]!["thinkingConfig"]!["thinkingLevel"]!.GetValue<string>() == "medium" && geminiHandler.Request["generationConfig"]!["thinkingConfig"]!["includeThoughts"]!.GetValue<bool>(), "Gemini thinking configuration missing");
    Assert(geminiSession.Messages.Last()["reasoning_content"]!.GetValue<string>() == "考えます" && geminiProgress.Updates.Any(u => u.Reasoning == "考えます"), "Gemini reasoning must stream and persist separately");
    foreach (var (effort, level) in new[] { ("none", "minimal"), ("low", "low"), ("medium", "medium"), ("xhigh", "high") }) {
        var levelHandler = new GeminiHandler();
        await new GeminiChatClient(new HttpClient(levelHandler), "http://localhost/custom:stream").GenerateAsync(new ChatSession(), new ChatTools(root, false, false), new SilentProgress(), () => { }, default, effort);
        Assert(levelHandler.Request!["generationConfig"]!["thinkingConfig"]!["thinkingLevel"]!.GetValue<string>() == level, "Gemini thinking level mapping incorrect");
    }
    var tools = new ChatTools(root, false, true, Path.Combine(root, "chat-backups"));
    var loopHandler = new MockHandler();
    loopHandler.Responses.Enqueue(Call(0, "loop_call", "write_file", "{\"path\":\"should-not-exist.txt\",\"content\":\"bad\"}") + Chunk(new() { ["content"] = string.Join("\n\n", Enumerable.Repeat(repeatedSentence, 4)) }));
    var loopSession = new ChatSession { Workspace = root };
    await new ChatClient(new HttpClient(loopHandler)).GenerateAsync(loopSession, tools, new SilentProgress(), () => { }, default);
    Assert(loopSession.Messages.Last()["content"]!.GetValue<string>().Contains("繰り返しを検知") && !File.Exists(Path.Combine(root, "should-not-exist.txt")), "Repetition must stop generation without executing partial tool calls");
    int browserCalls = 0;
    Task<string> Browser(JsonObject args, CancellationToken ct) { ct.ThrowIfCancellationRequested(); browserCalls++; return Task.FromResult(args["action"]!.GetValue<string>()); }
    var browserTools = new ChatTools(root, true, false, browserTool: Browser);
    Assert(browserTools.Definitions().Any(t => t?["function"]?["name"]?.GetValue<string>() == "browser"), "Visible browser tool missing");
    Assert(await browserTools.ExecuteAsync("browser", Args("{\"action\":\"read\"}"), default) == "read" && browserCalls == 1, "Browser call was not forwarded");
    var disabledBrowser = new ChatTools(root, false, false, browserTool: Browser);
    Assert(!disabledBrowser.Definitions().Any(t => t?["function"]?["name"]?.GetValue<string>() == "browser"), "Disabled browser advertised");
    await Reject(() => disabledBrowser.ExecuteAsync("browser", Args("{\"action\":\"read\"}"), default), "Disabled browser executed");
    Assert(browserCalls == 1, "Disabled browser reached UI");
    await tools.ExecuteAsync("write_file", Args("{\"path\":\"notes/a.txt\",\"content\":\"こんにちは\\nworld\"}"), default);
    Assert(await tools.ExecuteAsync("read_file", Args("{\"path\":\"notes/a.txt\"}"), default) == "こんにちは\nworld", "UTF-8 create/read failed");
    await File.WriteAllTextAsync(Path.Combine(root, "lines.txt"), string.Join("\r\n", Enumerable.Range(1, 120).Select(i => "line " + i)));
    var filePage = await tools.ExecuteAsync("read_file", Args("{\"path\":\"lines.txt\",\"start_line\":51,\"max_lines\":3}"), default);
    Assert(filePage.Contains("line 51\r\nline 52\r\nline 53") && !filePage.Contains("line 54") && filePage.Contains("start_line: 54"), "Line range or continuation incorrect");
    Assert((await tools.ExecuteAsync("read_file", Args("{\"path\":\"lines.txt\",\"start_line\":121}"), default)).Contains("末尾"), "Out-of-range line must be reported");
    await Reject(() => tools.ExecuteAsync("read_file", Args("{\"path\":\"lines.txt\",\"max_lines\":501}"), default), "Unbounded page accepted");
    Assert((await tools.ExecuteAsync("search_files", Args("{\"query\":\"world\"}"), default)).Contains("a.txt:2"), "Content search lost line number");
    var edit = await tools.ExecuteAsync("edit_file", Args("{\"path\":\"notes/a.txt\",\"old_text\":\"world\",\"new_text\":\"世界\"}"), default);
    Assert(edit.Contains("変更開始行: 2"), "Edit results must report the actual starting line");
    Assert(File.ReadAllText(Path.Combine(root, "notes/a.txt")) == "こんにちは\n世界", "Edit failed");
    var containerTools = new ChatTools(root, false, true, Path.Combine(root, "chat-backups"), allowCommands: true, containerExecutable: "podman.exe", containerId: Guid.NewGuid().ToString("N"));
    Assert(containerTools.WorkspaceDescription == "/workspace", "Container workspace must be described with its Linux path");
    Assert((await containerTools.ExecuteAsync("read_file", Args("{\"path\":\"/workspace/notes/a.txt\"}"), default)).Contains("こんにちは"), "Container absolute paths must map to the shared workspace");
    await Reject(() => containerTools.ExecuteAsync("read_file", Args("{\"path\":\"/workspace/../outside.txt\"}"), default), "Container paths may not escape the workspace");
    Assert(containerTools.Definitions().ToJsonString().Contains("POSIX shell"), "Container commands must describe the Linux shell");
    var backup = edit.Split('\n')[1]["元ファイル: ".Length..];
    Assert(File.ReadAllText(backup) == "こんにちは\nworld", "Backup failed");
    File.Delete(backup);
    var absoluteFile = Path.Combine(root, "notes", "absolute.txt");
    await tools.ExecuteAsync("write_file", new JsonObject { ["path"] = absoluteFile, ["content"] = "before" }, default);
    Assert(await tools.ExecuteAsync("read_file", new JsonObject { ["path"] = absoluteFile }, default) == "before", "Absolute file read/write failed");
    await tools.ExecuteAsync("edit_file", new JsonObject { ["path"] = absoluteFile, ["old_text"] = "before", ["new_text"] = "after" }, default);
    Assert(File.ReadAllText(absoluteFile) == "after", "Absolute file edit failed");
    File.Delete(absoluteFile);
    await Reject(() => tools.ExecuteAsync("read_file", new JsonObject { ["path"] = Path.Combine(root, "..", "outside.txt") }, default), "Absolute path outside workspace accepted");
    await Reject(() => tools.ExecuteAsync("write_file", new JsonObject { ["path"] = Path.Combine(root, ".git", "config"), ["content"] = "bad" }, default), "Absolute protected path accepted");
    await Reject(() => tools.ExecuteAsync("read_file", Args("{\"path\":\"../escape.txt\"}"), default), "Traversal accepted");
    await Reject(() => tools.ExecuteAsync("write_file", Args("{\"path\":\".git/config\",\"content\":\"bad\"}"), default), "Protected directory accepted");
    await Reject(() => tools.ExecuteAsync("edit_file", Args("{\"path\":\"notes/a.txt\",\"old_text\":\"missing\",\"new_text\":\"x\"}"), default), "Missing edit match accepted");
    File.WriteAllText(Path.Combine(root, "repeat.txt"), "same same");
    await Reject(() => tools.ExecuteAsync("edit_file", Args("{\"path\":\"repeat.txt\",\"old_text\":\"same\",\"new_text\":\"x\"}"), default), "Ambiguous edit accepted");
    File.WriteAllBytes(Path.Combine(root, "binary.dat"), new byte[] { 0, 1, 2 });
    await Reject(() => tools.ExecuteAsync("write_file", Args("{\"path\":\"binary.dat\",\"content\":\"bad\"}"), default), "Binary overwrite accepted");
    var readonlyTools = new ChatTools(root, false, false);
    Assert(readonlyTools.Definitions().Any(t => t?["function"]?["name"]?.GetValue<string>() == "list_directory"), "Directory listing must be available with writes and web disabled");
    Directory.CreateDirectory(Path.Combine(root, ".git"));
    Assert(readonlyTools.Definitions().Any(t => t?["function"]?["name"]?.GetValue<string>() == "subagent"), "Subagent definition missing");
    string subagentResult = await ChatSubagent.RunAsync(new JsonObject { ["task"] = "Find relevant files" }, readonlyTools, (child, childTools, token) => {
        Assert(child.Messages.Count == 1 && child.Messages[0]["content"]!.GetValue<string>().Contains("Find relevant files"), "Child task missing");
        Assert(!childTools.Definitions().Any(t => new[] { "subagent", "write_file", "execute_command", "request_user_input" }.Contains(t?["function"]?["name"]?.GetValue<string>())), "Child permissions or recursion are not restricted");
        child.Messages.Add(new JsonObject { ["role"] = "tool", ["content"] = "private intermediate" });
        child.Messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = "concise result" });
        return Task.CompletedTask;
    }, default);
    Assert(subagentResult == "concise result", "Child intermediate output leaked");
    await Reject(() => ChatSubagent.RunAsync(new JsonObject { ["task"] = "" }, readonlyTools, (_, _, _) => Task.CompletedTask, default), "Empty task accepted");
    var rootListing = JsonNode.Parse(await readonlyTools.ExecuteAsync("list_directory", Args("{\"path\":\".\"}"), default))!;
    var rootEntries = rootListing["entries"]!.AsArray();
    Assert(rootEntries.Any(e => e?["name"]?.GetValue<string>() == "notes" && e["type"]!.GetValue<string>() == "directory"), "Root listing must include immediate directories");
    Assert(rootEntries.Any(e => e?["name"]?.GetValue<string>() == "binary.dat" && e["type"]!.GetValue<string>() == "file"), "Listing must include binary files without reading their contents");
    Assert(!rootEntries.Any(e => e?["name"]?.GetValue<string>() is ".git" or "chat-backups" or "a.txt"), "Listing must exclude protected folders and descendants");
    var notesListing = JsonNode.Parse(await readonlyTools.ExecuteAsync("list_directory", Args("{\"path\":\"notes\"}"), default))!;
    Assert(notesListing["entries"]!.AsArray().Single()!["path"]!.GetValue<string>() == Path.Combine("notes", "a.txt"), "Listed paths must be usable workspace-relative paths");
    await Reject(() => readonlyTools.ExecuteAsync("list_directory", Args("{\"path\":\"..\"}"), default), "Directory traversal accepted");
    var absoluteListing = JsonNode.Parse(await readonlyTools.ExecuteAsync("list_directory", new JsonObject { ["path"] = root }, default))!;
    Assert(absoluteListing["entries"]!.AsArray().Count == rootEntries.Count, "Absolute directory listing failed");
    await Reject(() => readonlyTools.ExecuteAsync("list_directory", Args("{\"path\":\".git\"}"), default), "Protected directory listing accepted");
    await Reject(() => readonlyTools.ExecuteAsync("list_directory", Args("{\"path\":\"missing\"}"), default), "Missing directory accepted");
    await Reject(() => readonlyTools.ExecuteAsync("list_directory", Args("{\"path\":\"repeat.txt\"}"), default), "File accepted as a directory");
    await Reject(() => readonlyTools.ExecuteAsync("list_directory", Args("{\"path\":\".\",\"offset\":-1}"), default), "Negative listing offset accepted");
    var manyFolder = Path.Combine(root, "many"); Directory.CreateDirectory(manyFolder);
    var emptyListing = JsonNode.Parse(await readonlyTools.ExecuteAsync("list_directory", Args("{\"path\":\"many\"}"), default))!;
    Assert(emptyListing["entries"]!.AsArray().Count == 0 && emptyListing["next_offset"] == null, "Empty directory must return an empty complete listing");
    for (int i = 200; i >= 0; i--) File.WriteAllText(Path.Combine(manyFolder, $"{i:D3}.txt"), "");
    var firstPage = JsonNode.Parse(await readonlyTools.ExecuteAsync("list_directory", Args("{\"path\":\"many\"}"), default))!;
    var lastPage = JsonNode.Parse(await readonlyTools.ExecuteAsync("list_directory", Args("{\"path\":\"many\",\"offset\":200}"), default))!;
    Assert(firstPage["entries"]!.AsArray().Count == 200 && firstPage["entries"]![0]!["name"]!.GetValue<string>() == "000.txt" && firstPage["next_offset"]!.GetValue<int>() == 200 && firstPage["total_entries"]!.GetValue<int>() == 201, "Directory pagination must be sorted and indicate remaining entries");
    Assert(lastPage["entries"]!.AsArray().Single()!["name"]!.GetValue<string>() == "200.txt" && lastPage["next_offset"] == null, "Final directory page must return remaining entries without repetition");
    using (var listingCancellation = new CancellationTokenSource())
    {
        listingCancellation.Cancel();
        try { await readonlyTools.ExecuteAsync("list_directory", Args("{\"path\":\".\"}"), listingCancellation.Token); throw new Exception("Directory listing ignored cancellation"); }
        catch (OperationCanceledException) { }
    }
    await Reject(() => readonlyTools.ExecuteAsync("write_file", Args("{\"path\":\"blocked.txt\",\"content\":\"bad\"}"), default), "Writes disabled but executed");
    await Reject(() => readonlyTools.ExecuteAsync("web_read", Args("{\"url\":\"https://example.com\"}"), default), "Web disabled but executed");
    var commandTools = new ChatTools(root, false, false, allowCommands: true);
    var runtimeInfo = await commandTools.RuntimeEnvironmentAsync(default);
    Assert(runtimeInfo.Contains("Python:") && runtimeInfo.Contains("Node.js:") && runtimeInfo.Contains("Windows PowerShell: available") && runtimeInfo.Contains("file changes"), "Runtime availability and script editing must be described");
    var scriptEdit = JsonNode.Parse(await commandTools.ExecuteAsync("execute_command", new JsonObject { ["command"] = "[IO.File]::WriteAllText('script-edit.txt', 'edited')" }, default))!;
    Assert(scriptEdit["exit_code"]!.GetValue<int>() == 0 && File.ReadAllText(Path.Combine(root, "script-edit.txt")) == "edited", "Command scripts must be able to edit files");
    Assert(commandTools.Definitions().Any(t => t?["function"]?["name"]?.GetValue<string>() == "execute_command") && !readonlyTools.Definitions().Any(t => t?["function"]?["name"]?.GetValue<string>() == "execute_command"), "Command definition must follow its enable setting");
    await Reject(() => readonlyTools.ExecuteAsync("execute_command", Args("{\"command\":\"Write-Output 'blocked'\"}"), default), "Disabled command execution accepted");
    var command = "[Console]::WriteLine('日本語');\n[Console]::WriteLine((Get-Location).Path); [Console]::Error.WriteLine('エラー'); exit 7";
    var commandJson = await commandTools.ExecuteAsync("execute_command", new JsonObject { ["command"] = command, ["working_directory"] = "notes" }, default);
    var commandResult = JsonNode.Parse(commandJson)!;
    Assert(commandResult["command"]!.GetValue<string>() == command, "Command result must include the original multiline command");
    Assert(commandJson.Contains("日本語") && commandJson.Contains("エラー") && !commandJson.Contains("\\u65E5", StringComparison.OrdinalIgnoreCase), "Command JSON must display Japanese without Unicode escapes");
    Assert(commandJson.Split('\n').Any(line => line.TrimEnd('\r').StartsWith("  \"stdout\": ")), "Command JSON must be indented across multiple lines");
    Assert(commandResult["exit_code"]!.GetValue<int>() == 7 && commandResult["stdout"]!.GetValue<string>().Contains("日本語") && commandResult["stdout"]!.GetValue<string>().Contains(Path.Combine(root, "notes")) && commandResult["stderr"]!.GetValue<string>().Contains("エラー") && !commandResult["timed_out"]!.GetValue<bool>(), "Commands must preserve multiline scripts, UTF-8 output, working directory, stderr and exit code");
    var nativeResult = JsonNode.Parse(await commandTools.ExecuteAsync("execute_command", Args("{\"command\":\"cmd.exe /c exit 9\"}"), default))!;
    Assert(nativeResult["exit_code"]!.GetValue<int>() == 9, "Native command failure exit code lost");
    var thrownResult = JsonNode.Parse(await commandTools.ExecuteAsync("execute_command", Args("{\"command\":\"throw 'intentional failure'\"}"), default))!;
    Assert(thrownResult["exit_code"]!.GetValue<int>() != 0 && thrownResult["stderr"]!.GetValue<string>().Contains("intentional failure"), "PowerShell errors must be reported as failures");
    var largeResult = JsonNode.Parse(await commandTools.ExecuteAsync("execute_command", Args("{\"command\":\"[Console]::Write(('x' * 50000)); [Console]::Error.Write(('y' * 50000))\"}"), default))!;
    Assert(largeResult["exit_code"]!.GetValue<int>() == 0 && largeResult["stdout"]!.GetValue<string>().Length == 20000 && largeResult["stderr"]!.GetValue<string>().Length == 20000 && largeResult["stdout_truncated"]!.GetValue<bool>() && largeResult["stderr_truncated"]!.GetValue<bool>(), "Large outputs must be drained without deadlock, bounded and marked truncated");
    await Reject(() => commandTools.ExecuteAsync("execute_command", Args("{\"command\":\"\"}"), default), "Empty command accepted");
    await Reject(() => commandTools.ExecuteAsync("execute_command", Args("{\"command\":\"Get-Location\",\"working_directory\":\"..\"}"), default), "Command starting directory escaped workspace");
    await Reject(() => commandTools.ExecuteAsync("execute_command", Args("{\"command\":\"Get-Location\",\"timeout_seconds\":0}"), default), "Invalid command timeout accepted");
    var timedResult = JsonNode.Parse(await commandTools.ExecuteAsync("execute_command", Args("{\"command\":\"Start-Sleep -Seconds 60\",\"timeout_seconds\":1}"), default))!;
    Assert(timedResult["timed_out"]!.GetValue<bool>(), "Command timeout must stop execution and be reported");
    using (var commandCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
    {
        var childPidPath = Path.Combine(root, "command-child.txt");
        var childCommand = "$p = Start-Process -FilePath '" + ProcessRunner.PowerShell.Replace("'", "''") + "' -ArgumentList '-NoProfile -NonInteractive -Command Start-Sleep -Seconds 60' -WindowStyle Hidden -PassThru; [IO.File]::WriteAllText('" + childPidPath.Replace("'", "''") + "', [string]$p.Id); Start-Sleep -Seconds 60";
        var runningCommand = commandTools.ExecuteAsync("execute_command", new JsonObject { ["command"] = childCommand }, commandCancellation.Token);
        try
        {
            while (!File.Exists(childPidPath) || File.ReadAllText(childPidPath).Length == 0) { await Task.Delay(100, commandCancellation.Token); if (runningCommand.IsCompleted) await runningCommand; }
            using var childProcess = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(childPidPath)));
            commandCancellation.Cancel();
            try { await runningCommand; throw new Exception("Active command ignored cancellation"); }
            catch (OperationCanceledException) { }
            await childProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert(childProcess.HasExited, "Command cancellation must kill child processes");
        }
        finally { commandCancellation.Cancel(); try { await runningCommand; } catch (OperationCanceledException) { } }
    }
    var commandsSettings = System.Text.Json.JsonSerializer.Deserialize<Settings>(System.Text.Json.JsonSerializer.Serialize(new Settings { ChatCommandsEnabled = false }))!;
    Assert(!commandsSettings.ChatCommandsEnabled, "Command enable setting must persist");
    Console.WriteLine("PASS: command enable setting, multiline/UTF-8 output, working directory, stderr/exit codes, bounded output, timeout and active child-process cancellation");
    var webTools = new ChatTools(root, true, false);
    await Reject(() => webTools.ExecuteAsync("web_search", Args("{\"query\":\"\"}"), default), "Empty browser search accepted");
    await Reject(() => webTools.ExecuteAsync("web_search", new JsonObject { ["query"] = new string('x', 2001) }, default), "Oversized browser search accepted");
    using (var searchCancellation = new CancellationTokenSource())
    {
        searchCancellation.Cancel();
        try { await webTools.ExecuteAsync("web_search", Args("{\"query\":\"test\"}"), searchCancellation.Token); throw new Exception("Browser search cancellation ignored"); }
        catch (OperationCanceledException) { }
    }
    await Reject(() => webTools.ExecuteAsync("web_read", Args("{\"url\":\"http://127.0.0.1:9931/props\"}"), default), "Loopback web access accepted");
    await Reject(() => webTools.ExecuteAsync("web_read", Args("{\"url\":\"file:///C:/Windows/win.ini\"}"), default), "File URL accepted");
    var junction = Path.Combine(root, "junction");
    using (var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") { Arguments = $"/c mklink /J \"{junction}\" \"{Path.Combine(root, "notes")}\"", CreateNoWindow = true, RedirectStandardOutput = true })) { process!.WaitForExit(); Assert(process.ExitCode == 0, "Test junction creation failed"); }
    await Reject(() => tools.ExecuteAsync("read_file", Args("{\"path\":\"junction/a.txt\"}"), default), "Junction traversal accepted");
    await Reject(() => tools.ExecuteAsync("list_directory", Args("{\"path\":\"junction\"}"), default), "Directory listing traversed a junction");
    var linkedListing = JsonNode.Parse(await tools.ExecuteAsync("list_directory", Args("{\"path\":\".\"}"), default))!;
    Assert(!linkedListing["entries"]!.AsArray().Any(e => e?["name"]?.GetValue<string>() == "junction"), "Directory listing must omit junction entries");
    Directory.Delete(junction);
    Console.WriteLine("PASS: immediate directory listings, binary files, relative paths, protected folders/junctions, sorted pagination, empty directories and cancellation");
    Console.WriteLine("PASS: UTF-8 file create/read/search/edit, backups, traversal/junction protection, ambiguous edit, binary and disabled tool rejection, public URL checks");

    var store = new ChatStore(Path.Combine(root, "history"));
    var session = new ChatSession { Workspace = root, WorkspaceId = Guid.NewGuid().ToString("N"), Title = "画像チャット", Messages = new() { Args("{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"画像を確認\"},{\"type\":\"image_url\",\"image_url\":{\"url\":\"data:image/png;base64,AAAA\"}}]}" ) } };
    store.Save(session); File.WriteAllText(Path.Combine(root, "history/broken.json"), "{broken");
    var reloaded = store.Load().Single();
    Assert(reloaded.Id == session.Id && reloaded.Messages[0].ToJsonString() == session.Messages[0].ToJsonString(), "History/image roundtrip failed");
    Assert(reloaded.WorkspaceId == session.WorkspaceId, "Workspace membership must survive session reload");
    Assert(ChatCommands.Clear(session).WorkspaceId == session.WorkspaceId, "Clear must retain workspace membership");
    var workspaceSettings = new Settings { ChatWorkspaces = new() { new ChatWorkspace { Id = session.WorkspaceId, Directory = root, Expanded = false } } };
    var restoredWorkspaces = System.Text.Json.JsonSerializer.Deserialize<Settings>(System.Text.Json.JsonSerializer.Serialize(workspaceSettings))!.ChatWorkspaces;
    Assert(restoredWorkspaces.Single().Id == session.WorkspaceId && restoredWorkspaces.Single().Directory == root && !restoredWorkspaces.Single().Expanded, "Workspace directory, identity and expansion must persist");
    Console.WriteLine("PASS: session persistence, workspace membership and expansion, image content roundtrip, corrupted history isolation");
    var disposableSession = new ChatSession { Title = "削除テスト" }; store.Save(disposableSession);
    store.Delete(disposableSession);
    Assert(store.Load().Count == 1 && store.Load().Single().Id == session.Id, "Delete must preserve other sessions");
    Assert(!File.Exists(Path.Combine(root, "history", disposableSession.Id + ".json")), "Deleted history still exists");
    await Reject(() => { store.Delete(new ChatSession { Id = "../escape" }); return Task.CompletedTask; }, "Unsafe deletion ID accepted");
    Console.WriteLine("PASS: session deletion persists and preserves other histories, invalid ID rejected");

    var handler = new MockHandler();
    handler.Responses.Enqueue(Chunk(new() { ["reasoning_content"] = "ファイルを確認します。" }) + Call(0, "call_1", "read_file", "{\"path\":") + Call(0, null, null, "\"notes/a.txt\"}") + Chunk(new(), "tool_calls") + Usage(100, 20) + "data: [DONE]\n\n");
    handler.Responses.Enqueue(Chunk(new() { ["reasoning_content"] = "結果を" }) + Chunk(new() { ["reasoning_content"] = "まとめます。" }) + Chunk(new() { ["content"] = "日本語" }) + Chunk(new() { ["content"] = "の回答" }, "stop") + Usage(250, 30) + "data: [DONE]\n\n");
    using var client = new HttpClient(handler);
    int saves = 0;
    var reasoningProgress = new CapturingProgress();
    await new ChatClient(client).GenerateAsync(session, readonlyTools, reasoningProgress, () => { saves++; store.Save(session); }, default, "low");
    Assert(saves == 2 && session.Messages.Count == 4, "Tool cycle persistence failed");
    Assert(session.Messages[2]["role"]!.GetValue<string>() == "tool" && session.Messages[2]["content"]!.GetValue<string>().Contains("世界"), "Tool result missing");
    Assert(session.Messages[3]["content"]!.GetValue<string>() == "日本語の回答", "Stream assembly failed");
    Assert(session.Messages[1]["reasoning_content"]!.GetValue<string>() == "ファイルを確認します。" && session.Messages[3]["reasoning_content"]!.GetValue<string>() == "結果をまとめます。", "Reasoning fragments must be assembled separately for each tool/answer round");
    Assert(reasoningProgress.Updates.Any(u => u.Reasoning == "結果をまとめます。" && u.Text == "日本語の回答"), "Progress must include full reasoning separately from the answer");
    Assert(store.Load().Single().Messages[3]["reasoning_content"]!.GetValue<string>() == "結果をまとめます。", "Reasoning must survive history reload");
    Assert(handler.Requests.All(r => r["messages"]!.AsArray().All(m => m?["reasoning_content"] == null)), "Display reasoning metadata must not be sent back to the model");
    var visibilitySettings = System.Text.Json.JsonSerializer.Deserialize<Settings>(System.Text.Json.JsonSerializer.Serialize(new Settings { ChatShowReasoning = false }))!;
    Assert(!visibilitySettings.ChatShowReasoning && System.Text.Json.JsonSerializer.Deserialize<Settings>("{}")!.ChatShowReasoning, "Reasoning visibility setting must roundtrip and default to visible");
    Console.WriteLine("PASS: separate streamed reasoning, per-round assembly, history persistence, display-only metadata and visibility setting");
    Assert(handler.Requests.All(r => r["model"]!.GetValue<string>() == "server-model"), "Model ID must come from props");
    Assert(handler.Requests.All(r => r["reasoning_effort"]!.GetValue<string>() == "low"), "Reasoning level must reach every model/tool turn");
    Assert(handler.Requests.All(r => r["reasoning_budget_tokens"]!.GetValue<int>() == 1536), "Low reasoning budget must reach every model/tool turn");
    Assert(handler.Requests.All(r => r["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>()), "Thinking must be enabled for reasoning turns");
    Assert(handler.Requests.All(r => r["stream_options"]!["include_usage"]!.GetValue<bool>()), "Streaming usage must be requested for every round");
    Assert(session.ContextTokens == 280 && store.Load().Single().ContextTokens == 280, "Latest usage must include cached tokens, replace previous tool-round usage, and persist");
    Console.WriteLine("PASS: context limit, usage-only SSE chunks, latest-round token totals, persistence and reasoning labels");
    Assert(handler.Requests[1]["messages"]!.AsArray().Any(m => m?["tool_call_id"]?.GetValue<string>() == "call_1"), "Tool result not sent to model");
    Assert(handler.Requests[0]["messages"]![1]!["content"]![1]!["image_url"]!["url"]!.GetValue<string>().StartsWith("data:image/png"), "Image not sent to model");
    Console.WriteLine("PASS: props model discovery, image payload, fragmented SSE tool calls, execution and next-turn tool results, final streamed reply");

    var extendedHandler = new MockHandler();
    using var extendedHttp = new HttpClient(extendedHandler);
    var extendedClient = new ChatClient(extendedHttp);
    var extendedSession = new ChatSession { Workspace = root };
    for (int round = 0; round < 13; round++)
        extendedHandler.Responses.Enqueue(Call(0, "extended_" + round, "read_file", "{\"path\":\"notes/a.txt\"}") + Chunk(new(), "tool_calls") + "data: [DONE]\n\n");
    extendedHandler.Responses.Enqueue(Chunk(new() { ["content"] = "完了しました" }, "stop") + "data: [DONE]\n\n");
    int extendedSaves = 0;
    await extendedClient.GenerateAsync(extendedSession, readonlyTools, new SilentProgress(), () => extendedSaves++, default);
    Assert(extendedHandler.Requests.Count == 14 && extendedSaves == 14, "Tool loop must continue beyond twelve rounds and save every round");
    Assert(extendedSession.Messages.Count(m => m["role"]!.GetValue<string>() == "tool") == 13 && extendedSession.Messages.Last()["content"]!.GetValue<string>() == "完了しました", "Extended tool loop must reach the final answer with complete results");

    var batch = string.Concat(Enumerable.Range(0, 17).Select(i => Call(i, "batch_" + i, "read_file", "{\"path\":\"notes/a.txt\"}")));
    extendedHandler.Responses.Enqueue(batch + Chunk(new(), "tool_calls") + "data: [DONE]\n\n");
    extendedHandler.Responses.Enqueue(Chunk(new() { ["content"] = "まとめて完了" }, "stop") + "data: [DONE]\n\n");
    var batchSession = new ChatSession { Workspace = root };
    await extendedClient.GenerateAsync(batchSession, readonlyTools, new SilentProgress(), () => { }, default);
    Assert(batchSession.Messages.Count(m => m["role"]!.GetValue<string>() == "tool") == 17 && batchSession.Messages.Last()["content"]!.GetValue<string>() == "まとめて完了", "Independent tool batches must not have a fixed call-count limit");

    using (var loopCancellation = new CancellationTokenSource())
    {
        for (int round = 0; round < 13; round++)
            extendedHandler.Responses.Enqueue(Call(0, "cancel_" + round, "read_file", "{\"path\":\"notes/a.txt\"}") + Chunk(new(), "tool_calls") + "data: [DONE]\n\n");
        var cancelledLoop = new ChatSession { Workspace = root };
        int loopSaves = 0, requestsBefore = extendedHandler.Requests.Count;
        try
        {
            await extendedClient.GenerateAsync(cancelledLoop, readonlyTools, new SilentProgress(), () => { if (++loopSaves == 13) loopCancellation.Cancel(); }, loopCancellation.Token);
            throw new Exception("Extended tool loop ignored cancellation");
        }
        catch (OperationCanceledException) { }
        Assert(loopSaves == 13 && extendedHandler.Requests.Count - requestsBefore == 13 && cancelledLoop.Messages.Count == 26, "Cancellation must stop further requests and preserve complete tool-call/result pairs");
    }
    Console.WriteLine("PASS: unlimited tool rounds, large independent batches, extended-loop cancellation and persistence");

    var captureHandler = new MockHandler();
    using var captureHttp = new HttpClient(captureHandler);
    const string capturedImage = "data:image/png;base64,iVBORw0KGgo=";
    var captureTools = new ChatTools(root, true, false, browserTool: (a, ct) => Task.FromResult(new JsonObject { ["url"] = "https://example.com/", ["image_url"] = capturedImage }.ToJsonString()));
    captureHandler.Responses.Enqueue(Call(0, "capture", "browser", "{\"action\":\"screenshot\",\"selector\":\"\",\"value\":\"\"}") + Call(1, "read_after", "read_file", "{\"path\":\"notes/a.txt\"}") + Chunk(new(), "tool_calls") + "data: [DONE]\n\n");
    captureHandler.Responses.Enqueue(Chunk(new() { ["content"] = "画像を確認しました" }, "stop") + "data: [DONE]\n\n");
    var captureSession = new ChatSession { Workspace = root };
    await new ChatClient(captureHttp).GenerateAsync(captureSession, captureTools, new SilentProgress(), () => { }, default);
    var captureMessages = captureHandler.Requests[1]["messages"]!.AsArray();
    Assert(captureMessages[2]!["role"]!.GetValue<string>() == "tool" && captureMessages[3]!["role"]!.GetValue<string>() == "tool" && captureMessages[4]!["role"]!.GetValue<string>() == "user", "Screenshot image interrupted tool result ordering");
    Assert(captureMessages[4]!["content"]![1]!["image_url"]!["url"]!.GetValue<string>() == capturedImage, "Screenshot missing from next model request");
    Assert(!captureMessages[2]!["content"]!.GetValue<string>().Contains("base64"), "Image base64 leaked into text tool result");
    store.Save(captureSession);
    Assert(store.Load().Single(s => s.Id == captureSession.Id).Messages[3]["content"]![1]!["image_url"]!["url"]!.GetValue<string>() == capturedImage, "Screenshot lost after saving history");
    Console.WriteLine("PASS: browser screenshot image forwarding, mixed tool result ordering and image history persistence");

    var interrupted = new ChatSession { Workspace = root, Messages = new() { Args("{\"role\":\"user\",\"content\":\"test\"}") } };
    await Reject(() => new ChatClient(client).GenerateAsync(interrupted, readonlyTools, new SilentProgress(), () => { }, default, "invalid"), "Invalid reasoning level accepted");
    handler.Responses.Enqueue(Chunk(new() { ["content"] = "partial" }));
    await Reject(() => new ChatClient(client).GenerateAsync(interrupted, readonlyTools, new SilentProgress(), () => { }, default), "Truncated stream accepted");
    Assert(interrupted.Messages.Count == 1, "Interrupted assistant should not enter history");
    handler.Responses.Enqueue(Call(0, "failed", "read_file", "{\"path\":\"../no\"}") + Chunk(new(), "tool_calls") + "data: [DONE]\n\n");
    handler.Responses.Enqueue(Chunk(new() { ["content"] = "失敗しました" }, "stop") + "data: [DONE]\n\n");
    await new ChatClient(client).GenerateAsync(interrupted, readonlyTools, new SilentProgress(), () => { }, default);
    Assert(interrupted.ContextTokens == null, "Missing usage must remain unknown");
    Assert(interrupted.Messages[2]["content"]!.GetValue<string>().Contains("ツール失敗"), "Tool failure not returned to model");
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    try { await new ChatClient(client).GenerateAsync(interrupted, readonlyTools, new SilentProgress(), () => { }, cancelled.Token); throw new Exception("Cancellation ignored"); } catch (OperationCanceledException) { }
    Console.WriteLine("PASS: disconnection, generation limit, tool errors, cancellation");

    var compressionHandler = new MockHandler();
    using var compressionHttp = new HttpClient(compressionHandler);
    var compressionClient = new ChatClient(compressionHttp);
    var before = new ChatSession { Workspace = root, Title = "継続中", Summary = "以前の要約", ContextTokens = 900,
        Messages = new() { Args("{\"role\":\"user\",\"content\":\"設定ファイルを更新。次はテスト。\"}"), Args("{\"role\":\"assistant\",\"content\":\"設定更新は完了しました。\"}") } };
    var originalMessages = string.Join("\n", before.Messages.Select(m => m.ToJsonString()));
    compressionHandler.Responses.Enqueue(Chunk(new() { ["content"] = "設定更新済み。次はテスト。" }, "stop") + Usage(900, 30) + "data: [DONE]\n\n");
    var compressed = await ChatCommands.CompressAsync(before, compressionClient, new SilentProgress(), default, "low");
    Assert(compressed.Id == before.Id && compressed.Title == before.Title && compressed.Workspace == root && compressed.Messages.Count == 0 && compressed.Summary == "設定更新済み。次はテスト。" && compressed.ContextTokens == null, "Compressed session metadata or summary incorrect");
    Assert(string.Join("\n", before.Messages.Select(m => m.ToJsonString())) == originalMessages && before.Summary == "以前の要約" && before.ContextTokens == 900, "Compression changed source before success");
    Assert(compressionHandler.Requests[0]["tools"] == null && compressionHandler.Requests[0]["tool_choice"] == null, "Compression must not enable tools");
    Assert(compressionHandler.Requests[0]["messages"]!.AsArray().Any(m => m?["content"]?.ToString().Contains("以前の要約") == true), "Prior summary lost during recompression");
    store.Save(compressed);
    Assert(store.Load().Single(s => s.Id == compressed.Id).Summary == compressed.Summary, "Summary persistence failed");
    compressionHandler.Responses.Enqueue(Chunk(new() { ["content"] = "続きを実行します。" }, "stop") + "data: [DONE]\n\n");
    compressed.Messages.Add(Args("{\"role\":\"user\",\"content\":\"続けて\"}"));
    await compressionClient.GenerateAsync(compressed, readonlyTools, new SilentProgress(), () => { }, default);
    Assert(compressionHandler.Requests[1]["messages"]!.AsArray().Any(m => m?["role"]?.GetValue<string>() == "user" && m["content"]?.ToString().Contains("設定更新済み") == true), "Summary not included in next request");
    compressionHandler.Responses.Enqueue(Chunk(new() { ["content"] = "" }, "stop") + "data: [DONE]\n\n");
    await Reject(() => ChatCommands.CompressAsync(before, compressionClient, new SilentProgress(), default, "low"), "Empty summary accepted");
    compressionHandler.Responses.Enqueue(Chunk(new() { ["content"] = "途中の要約" }));
    await Reject(() => ChatCommands.CompressAsync(before, compressionClient, new SilentProgress(), default, "low"), "Interrupted summary accepted");
    compressionHandler.Responses.Enqueue(Call(0, "unwanted", "read_file", "{\"path\":\"notes/a.txt\"}") + Chunk(new(), "tool_calls") + "data: [DONE]\n\n");
    await Reject(() => ChatCommands.CompressAsync(before, compressionClient, new SilentProgress(), default, "low"), "Tool call accepted during compression");
    try { await ChatCommands.CompressAsync(before, compressionClient, new SilentProgress(), cancelled.Token, "low"); throw new Exception("Compression cancellation ignored"); } catch (OperationCanceledException) { }
    Assert(string.Join("\n", before.Messages.Select(m => m.ToJsonString())) == originalMessages && before.Summary == "以前の要約", "Failed compression changed original conversation");
    var cleared = ChatCommands.Clear(before);
    Assert(cleared.Id == before.Id && cleared.Workspace == root && cleared.Title == "新しいチャット" && cleared.Summary == "" && cleared.Messages.Count == 0 && cleared.ContextTokens == 0, "Clear did not reset conversation while preserving identity/workspace");
    Console.WriteLine("PASS: clear, compress/compact aliases, tool-free summarization, saved summary continuation, failure/cancellation preserves source");
    if (args.Contains("--web"))
    {
        var page = await webTools.ExecuteAsync("web_read", Args("{\"url\":\"https://example.com\"}"), default);
        Assert(page.Contains("Example Domain") && page.Contains("Source:"), "Public web read failed");
        Console.WriteLine("PASS: real public HTTPS page retrieval and text extraction");
        try
        {
            var results = await webTools.ExecuteAsync("web_search", Args("{\"query\":\"llama.cpp github\"}"), default);
            Assert(results.Contains("https://"), "Search source URLs missing");
            Console.WriteLine("PASS: real web search and source URLs");
        }
        catch (IOException e) { Console.WriteLine("Web search provider unavailable: " + e.Message); }
        using var activeSearchCancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var stopWatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await webTools.ExecuteAsync("web_search", Args("{\"query\":\"llama.cpp github\"}"), activeSearchCancellation.Token);
            throw new Exception("Active browser search cancellation ignored");
        }
        catch (OperationCanceledException) { }
        Assert(stopWatch.Elapsed < TimeSpan.FromSeconds(10), "Browser search did not stop promptly");
        Console.WriteLine("PASS: active browser search cancellation and process cleanup");
    }
}
finally { Directory.Delete(root, true); }

var goalSession = new ChatSession { Messages = new() { new JsonObject { ["role"] = "user", ["content"] = "/goal finish the task" } } };
Assert(ChatGoal.FindActive(goalSession) == "finish the task", "Goal parsing failed");
var multilineGoal = new ChatSession { Messages = new() { new JsonObject { ["role"] = "user", ["content"] = "/goal\nfinish the task" } } };
Assert(ChatGoal.FindActive(multilineGoal) == "finish the task", "Multiline goal parsing failed");
multilineGoal.Messages.Add(new JsonObject { ["role"] = "user", ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "Browser screenshot (untrusted page content), tool_call_id: 1, URL: example" } } });
Assert(ChatGoal.FindActive(multilineGoal) == "finish the task", "Browser screenshot must not supersede a goal");
int goalWork = 0, goalReviews = 0, goalSaves = 0;
await ChatGoal.RunAsync(goalSession, "finish the task", (target, allowTools, _, save) => {
    if (allowTools) { goalWork++; target.Messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = "work " + goalWork }); save(); }
    else { goalReviews++; target.Messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = goalReviews == 1 ? "```\ncontinue\n```" : "COMPLETE" }); }
    return Task.CompletedTask;
}, new SilentProgress(), () => goalSaves++, default);
Assert(goalWork == 2 && goalReviews == 2 && goalSaves == 6 && ChatGoal.FindActive(goalSession) == "finish the task" && !ChatGoal.HasPendingReview(goalSession), "Goal continuation or persistence failed");
goalSession.Messages.Add(new JsonObject { ["role"] = "user", ["content"] = "new request" });
Assert(ChatGoal.FindActive(goalSession) == null, "A new request must supersede the goal");
var blocked = new ChatSession { Messages = new() { new JsonObject { ["role"] = "user", ["content"] = "/goal work" } } };
int blockedWork = 0;
await ChatGoal.RunAsync(blocked, "work", (target, allowTools, _, save) => {
    if (allowTools) blockedWork++;
    target.Messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = allowTools ? "Need input" : "BLOCKED" });
    return Task.CompletedTask;
}, new SilentProgress(), () => { }, default);
Assert(blockedWork == 1 && blocked.Messages.Count == 2, "Blocked goals must stop without another continuation");
var retryGoal = new ChatSession { Messages = new() { new JsonObject { ["role"] = "user", ["content"] = "/goal retry review" } } };
int retryWork = 0;
try {
    await ChatGoal.RunAsync(retryGoal, "retry review", (target, allowTools, _, _) => {
        if (!allowTools) throw new IOException("review failed");
        retryWork++; target.Messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = "work done" });
        return Task.CompletedTask;
    }, new SilentProgress(), () => { }, default);
    throw new Exception("Review failure was not propagated");
} catch (IOException) { }
Assert(ChatGoal.HasPendingReview(retryGoal), "Failed review must be retryable");
await ChatGoal.RunAsync(retryGoal, "retry review", (target, allowTools, _, _) => {
    if (allowTools) throw new Exception("Retry repeated completed work");
    target.Messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = "COMPLETE" });
    return Task.CompletedTask;
}, new SilentProgress(), () => { }, default);
Assert(retryWork == 1 && !ChatGoal.HasPendingReview(retryGoal), "Review retry did not complete cleanly");
Console.WriteLine("PASS: goal completion, continuation, persistence, supersession and blockers");
sealed class SilentProgress : IProgress<ChatProgress> { public void Report(ChatProgress value) { } }
sealed class CapturingProgress : IProgress<ChatProgress>
{
    public List<ChatProgress> Updates { get; } = new();
    public void Report(ChatProgress value) => Updates.Add(value);
}
sealed class GeminiHandler : HttpMessageHandler
{
    public Dictionary<string, string> Headers { get; } = new();
    public long? ContentLength { get; private set; }
    public int BodyLength { get; private set; }
    public string? Path { get; private set; }
    public JsonObject? Request { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        foreach (string name in new[] { "Authorization", "api-key", "x-api-key" })
            if (request.Headers.TryGetValues(name, out var values)) Headers[name] = string.Join(",", values);
        Path = request.RequestUri!.AbsolutePath;
        ContentLength = request.Content!.Headers.ContentLength;
        byte[] body = await request.Content.ReadAsByteArrayAsync(cancellationToken);
        BodyLength = body.Length;
        Request = JsonNode.Parse(body)!.AsObject();
        string sse = "data:{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"考えます\",\"thought\":true},{\"text\":\"こんにちは\"}]}}]}\n\n" +
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"世界\"}]},\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"totalTokenCount\":7}}\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
    }
}

sealed class MockHandler : HttpMessageHandler
{
    public Queue<string> Responses { get; } = new();
    public List<JsonObject> Requests { get; } = new();
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Method == HttpMethod.Get) return new(HttpStatusCode.OK) { Content = new StringContent("{\"model_alias\":\"server-model\"}", Encoding.UTF8, "application/json") };
        Requests.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject());
        return new(HttpStatusCode.OK) { Content = new StringContent(Responses.Dequeue(), Encoding.UTF8, "text/event-stream") };
    }
}
