using System.Collections.Concurrent;
using System.Diagnostics;
using LocalLlm.Gui.Services;

static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
static async Task Wait(Func<bool> condition)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    while (!condition()) await Task.Delay(50, timeout.Token);
}

foreach (var scale in new[] { 1.0, 1.25, 1.5, 2.0, 3.0 })
{
    var spacious = WindowSizing.InitialClientSize(scale, 7680, 4320);
    Assert(spacious == ((int)Math.Round(1380 * scale), (int)Math.Round(900 * scale)), "Initial size must scale in DIPs");
    var constrained = WindowSizing.InitialClientSize(scale, 1920, 1080);
    Assert(constrained.Width <= 1728 && constrained.Height <= 972, "High-DPI window must fit working area");
}
Assert(WindowSizing.InitialClientSize(2, 1280, 720) == (1152, 648), "Small monitor should not enforce an oversized minimum");
Console.WriteLine("PASS: 100/125/150/200/300% DPI sizing and small-display working area limits");

var startup = new ServerStartupStatus();
startup.Begin();
var firstFrame = startup.Spinner;
startup.Tick();
Assert(startup.IsStarting && startup.Spinner != firstFrame, "Startup spinner must animate");
startup.ObserveLog("llama_model_loader: loaded meta data");
startup.ObserveLog("load_tensors: loading model tensors");
Assert(startup.Message.Contains("読み込"), "Model loading phase missing");
startup.ObserveLog("load_tensors: offloading 64 layers to GPU");
Assert(startup.Message.Contains("GPU"), "GPU phase missing");
startup.ObserveLog("llama_context: constructing llama_context");
startup.ObserveLog("common_init_from_params: warming up the model with an empty run");
Assert(startup.Message.Contains("ウォームアップ"), "Warmup phase missing");
startup.ObserveLog("load_tensors: delayed worker log");
startup.SetConnection(false);
Assert(startup.IsStarting && startup.Message.Contains("ウォームアップ"), "Loading status must survive delayed logs and unavailable health probes");
startup.ObserveLog("server is listening on http://127.0.0.1:9931");
Assert(startup.IsStarting, "Listening log alone must not imply API readiness");
startup.SetConnection(true, "test-model");
Assert(!startup.IsStarting && startup.Spinner == "" && startup.Message.Contains("test-model"), "Successful probe must stop spinner and show model");
startup.Begin(); startup.Finish(1);
Assert(!startup.IsStarting && startup.Spinner == "" && startup.Message.Contains("1"), "Failed process must stop spinner");
Assert(startup.FailureAdvice == "", "Unrecognized failure must keep the generic advice");
startup.Begin();
startup.ObserveLog("E mtmd_get_memory_usage: error: load_hparams: unknown projector type: muse-glimmer-1.5");
startup.ObserveLog("W llama_init_from_model: context type MTP requested but model doesn't contain MTP layers");
startup.ObserveLog("E srv server_run_i: exiting due to model loading error");
startup.Finish(1);
Assert(startup.FailureAdvice.Contains("画像入力用 mmproj") && startup.FailureAdvice.Contains("MTP 先読みトークン数"),
    "Recognized startup errors must give both settings to change");
startup.Begin();
startup.ObserveLog("E mtmd_init_from_file: error: load_hparams: unknown projector type: muse-glimmer-1.5");
startup.Finish(1);
Assert(startup.FailureAdvice.Contains("画像入力用 mmproj") && !startup.FailureAdvice.Contains("MTP"),
    "Projector-only failures must not repeat the previous launch's MTP advice");
startup.Begin(); startup.Failed();
Assert(!startup.IsStarting && startup.Message.Contains("失敗"), "Launch exception must stop spinner");
startup.Begin(); startup.Finish(0);
Assert(!startup.IsStarting && startup.Message.Contains("停止"), "Stopped process must stop spinner");
startup.Begin(); startup.Finish(-1, stopRequested: true);
Assert(!startup.IsStarting && !startup.IsConnected && startup.Spinner == "" && startup.Message == "未接続", "Requested server stop must not show an exit error");
Console.WriteLine("PASS: startup spinner, loading phases, delayed logs, readiness, failure and stop");

var readyLanHealth = "{\"status\":\"ok\",\"visionPassthrough\":true,\"toolCompatibility\":1,\"upstream\":\"http://127.0.0.1:9931\",\"listenHost\":\"0.0.0.0\",\"listenPort\":8087}";
Assert(CodexLanConnection.IsReady(readyLanHealth), "Correct LAN proxy must be accepted");
Assert(!CodexLanConnection.IsReady(readyLanHealth.Replace("0.0.0.0", "127.0.0.1")), "Loopback-only proxy cannot be reported as LAN-ready");
Assert(!CodexLanConnection.IsReady(readyLanHealth.Replace("9931", "9999")), "Proxy for another backend cannot be reported as ready");
Assert(!CodexLanConnection.IsReady("{}") && !CodexLanConnection.IsReady("invalid") && !CodexLanConnection.IsReady(null), "Missing or malformed health must fail closed");
var lanCommand = CodexLanConnection.BashCommand("http://172.29.96.1:8087/v1", "Qwen3.8-27B-Uncensored-Q4_K_M", 131072);
Assert(lanCommand.Contains("http://172.29.96.1:8087/v1") && !lanCommand.Contains(":9931") && lanCommand.Contains("model_context_window=131072") && lanCommand.Contains("responses"), "Copied command must use the compatibility endpoint and actual context size");
Assert(lanCommand.Contains("--sandbox danger-full-access"), "Copied Codex command must disable the sandbox as configured for CLI startup");
Console.WriteLine("PASS: LAN health checks and remote Codex command");

var root = Path.Combine(Path.GetTempPath(), "LocalLlmGui-tests-" + Guid.NewGuid());
Directory.CreateDirectory(root);
try
{
    var script = Path.Combine(root, "引数 ' space.ps1");
    var result = Path.Combine(root, "result.txt");
    var tricky = "空白 ' quote ` $HOME ; $(Get-Process)";
    File.WriteAllText(script, "param([int]$ContextSize,[string]$ModelPath,[switch]$Capture)\n[IO.File]::WriteAllText('" + result.Replace("'", "''") + "', \"$ContextSize|$ModelPath|$Capture\")");
    using var runner = new ProcessRunner();
    var logs = new ConcurrentQueue<string>(); runner.Log += logs.Enqueue;
    var exits = new ConcurrentQueue<(string Name, int Code, bool StopRequested)>();
    runner.Exited += (name, code, stopRequested) => exits.Enqueue((name, code, stopRequested));
    runner.Start("args", ProcessRunner.PowerShell, root, ProcessRunner.ScriptArguments(script, new Dictionary<string, string?> { ["ContextSize"] = "131072", ["ModelPath"] = tricky, ["Capture"] = null }));
    await Wait(() => logs.Any(s => s.Contains("[args] 終了コード")));
    Assert(File.ReadAllText(result) == "131072|" + tricky + "|True", "PowerShell named parameter / quoting regression");
    Assert(logs.Any(s => s.Contains("終了コード 0")), "Script should succeed");
    Console.WriteLine("PASS: PowerShell named parameters, Unicode, spaces, quotes, literal metacharacters");

    logs.Clear();
    var japaneseScript = Path.Combine(root, "日本語ログ.ps1");
    File.WriteAllText(japaneseScript, "Write-Progress -Activity 'モデル読み込み' -Status '準備中'\nWrite-Host '日本語の起動メッセージ'\n[Console]::Error.WriteLine('日本語のエラー')\nWrite-Error '起動できません'", new System.Text.UTF8Encoding(true));
    runner.Start("japanese", ProcessRunner.PowerShell, root, ProcessRunner.ScriptArguments(japaneseScript, new Dictionary<string, string?>()));
    await Wait(() => logs.Any(s => s.Contains("[japanese] 終了コード")));
    Assert(logs.Any(s => s.Contains("日本語の起動メッセージ")) && logs.Any(s => s.Contains("日本語のエラー")) && logs.Any(s => s.Contains("起動できません")), "Japanese stdout/stderr must remain readable");
    Assert(!logs.Any(s => s.Contains("CLIXML") || s.Contains("<Objs") || s.Contains("_x000D_") || s.Contains("モデル読み込み")), "Background PowerShell must emit plain text without progress metadata");
    Assert(logs.Any(s => s.Contains("[japanese] 終了コード 1")), "PowerShell failure exit code must be preserved");
    Console.WriteLine("PASS: Japanese host/error output, plain text, progress suppression and failure exit code");

    logs.Clear();
    var repository = new DirectoryInfo(AppContext.BaseDirectory);
    while (repository != null && !File.Exists(Path.Combine(repository.FullName, "LocalLlm.Gui.csproj"))) repository = repository.Parent;
    Assert(repository != null, "Server launcher source missing");
    Assert(Settings.ResolveRoot(repository!.FullName) == repository.FullName, "GUI root must resolve locally");
    var isolated = Path.Combine(root, "standalone");
    Directory.CreateDirectory(isolated);
    File.WriteAllText(Path.Combine(root, "Start-LlamaServer.ps1"), "parent trap");
    Assert(Settings.ResolveRoot(isolated) == isolated, "Published GUI must not search parent launchers");
    var oldSettings = System.Text.Json.JsonSerializer.Deserialize<Settings>("{\"RepositoryRoot\":\"C:/external\",\"Threads\":8}")!;
    Assert(oldSettings.RepositoryRoot != "C:/external" && oldSettings.Threads == 8, "Legacy external root must be ignored without losing preferences");
    Assert(!oldSettings.ServerLanAccess, "Existing settings must default to loopback access");
    Assert(new Settings().ModelPath == "" && new Settings().MmprojPath == "", "New model settings must be empty");
    Assert(Settings.UnquotePath("  \"C:\\models\\my model.gguf\"  ") == @"C:\models\my model.gguf", "Explorer path quotes must be removed");
    Assert(Settings.UnquotePath(@"C:\models\my model.gguf") == @"C:\models\my model.gguf" && Settings.UnquotePath("\"unterminated") == "\"unterminated", "Unquoted and malformed paths must remain intact");
    Assert(oldSettings.ExplorerSectionExpanded && oldSettings.ChatSectionExpanded && oldSettings.GitSectionExpanded, "Legacy settings must keep sections open");
    var panes = System.Text.Json.JsonSerializer.Deserialize<Settings>(System.Text.Json.JsonSerializer.Serialize(new Settings {
        ExplorerPaneHeight = 375, GitPaneHeight = 225, ExplorerSectionExpanded = false, ChatSectionExpanded = false, GitSectionExpanded = false
    }))!;
    Assert(panes.ExplorerPaneHeight == 375 && panes.GitPaneHeight == 225 && !panes.ExplorerSectionExpanded && !panes.ChatSectionExpanded && !panes.GitSectionExpanded,
        "Shared pane boundaries and expansion preferences must survive serialization");
    var lanSettings = System.Text.Json.JsonSerializer.Deserialize<Settings>(System.Text.Json.JsonSerializer.Serialize(new Settings { ServerLanAccess = true }))!;
    Assert(lanSettings.ServerLanAccess, "LAN access preference must survive serialization");
    var llamaDefaults = new Settings().LlamaCpp;
    Assert(llamaDefaults.ContextSize == 65536 && llamaDefaults.MtpDraftTokens == 2 && llamaDefaults.MicroBatchSize == 2048
        && LlamaCppSettings.DefaultChatReasoningEffort == "high", "The llama.cpp profile must default to the benchmark settings");
    var oldReasoning = Settings.Deserialize("""{"LlamaCpp":{"ReasoningEffort":"low"}}""");
    Assert(oldReasoning.LlamaCpp.ChatReasoningOverride == "low", "The previous server GUI choice must carry over to chat");
    var explicitChat = Settings.Deserialize("""{"LlamaCpp":{"ReasoningEffort":"low","ChatReasoningOverride":"xhigh"}}""");
    Assert(explicitChat.LlamaCpp.ChatReasoningOverride == "xhigh", "An explicit chat choice must take precedence");
    var oldLlama = Settings.Deserialize("""{"ServerExe":"llama-server.exe","ContextSize":262144,"MtpDraftTokens":0}""");
    Assert(oldLlama.LlamaCpp.ContextSize == 262144 && oldLlama.LlamaCpp.MtpDraftTokens == 0, "Existing llama.cpp context and MTP choices must survive migration");
    var oldNative = Settings.Deserialize("""{"ContextSize":262144,"MtpDraftTokens":0}""");
    Assert(oldNative.ContextSize == 262144 && oldNative.LlamaCpp.ContextSize == 65536 && oldNative.LlamaCpp.MtpDraftTokens == 2,
        "Native settings must not carry over to the llama.cpp profile");
    Console.WriteLine("PASS: independent root resolution and legacy settings migration");
    var serverLauncher = Path.Combine(root, "Start-LlamaServer.ps1");
    File.Copy(Path.Combine(repository!.FullName, "Start-LlamaServer.ps1"), serverLauncher, true);
    File.WriteAllText(Path.Combine(root, "model.gguf"), "");
    File.WriteAllText(Path.Combine(root, "mmproj.gguf"), "");
    var fakeServer = Path.Combine(root, "fake server.cmd");
    File.WriteAllText(fakeServer, "@echo off\r\necho MOCK-SERVER-OK %*\r\nexit /b 0\r\n", System.Text.Encoding.ASCII);
    var harness = Path.Combine(root, "server-harness.ps1");
    File.WriteAllText(harness, "function Get-Command { throw 'External executable lookup is forbidden' }\nfunction Get-NetTCPConnection {}\n& $PSScriptRoot\\Start-LlamaServer.ps1 -ModelPath model.gguf -MmprojPath mmproj.gguf -ServerExe 'fake server.cmd'", new System.Text.UTF8Encoding(true));
    runner.Start("launcher", ProcessRunner.PowerShell, root, ProcessRunner.ScriptArguments(harness, new Dictionary<string, string?>()));
    await Wait(() => logs.Any(s => s.Contains("[launcher] 終了コード")));
    Assert(logs.Any(s => s.Contains("ROCm llama-server を起動します")), "Windows PowerShell must decode the real launcher as UTF-8");
    Assert(logs.Any(s => s.Contains("MOCK-SERVER-OK") && s.Contains("--host 127.0.0.1") && s.Contains("--alias model")
        && s.Contains("-c 65536 -np 1 -b 2048 -ub 2048 -fa on -ctk f16 -ctv f16 --cache-prompt --jinja")
        && s.Contains("--reasoning-effort high --reasoning-format deepseek") && s.Contains("--spec-type draft-mtp --spec-draft-n-max 2")),
        "Default executable resolution and the benchmark parameters must reach the mock server");
    Assert(logs.Any(s => s.Contains("[launcher] 終了コード 0")), "Real launcher must succeed with a mock executable");
    Console.WriteLine("PASS: real server launcher in Windows PowerShell with mocked executable; no model loaded");
    logs.Clear();
    var textHarness = Path.Combine(root, "text-harness.ps1");
    File.WriteAllText(textHarness, File.ReadAllText(harness).Replace("-MmprojPath mmproj.gguf", "-MmprojPath ''")
        + " -ContextSize 98304 -MicroBatchSize 1024 -KeyCacheType q8_0 -ValueCacheType q8_0 -CachePrompt off -UseJinja off -MtpDraftTokens 0 -ReasoningEffort low", new System.Text.UTF8Encoding(true));
    runner.Start("text-launcher", ProcessRunner.PowerShell, root, ProcessRunner.ScriptArguments(textHarness, new Dictionary<string, string?>()));
    await Wait(() => logs.Any(s => s.Contains("[text-launcher] 終了コード")));
    Assert(logs.Any(s => s.Contains("MOCK-SERVER-OK") && !s.Contains("--mmproj") && !s.Contains("--spec-type")
        && s.Contains("-c 98304 -np 1 -b 2048 -ub 1024 -fa on -ctk q8_0 -ctv q8_0 --no-cache-prompt --no-jinja")
        && s.Contains("--reasoning-effort low")) && logs.Any(s => s.Contains("[text-launcher] 終了コード 0")),
        "Custom values must reach the text-only server and disable MTP");
    logs.Clear();
    var lanHarness = Path.Combine(root, "lan-harness.ps1");
    File.WriteAllText(lanHarness, File.ReadAllText(harness) + " -LanAccess:$LanAccess", new System.Text.UTF8Encoding(true));
    // Pass the switch through the same argument builder used by the GUI.
    File.WriteAllText(lanHarness, "param([switch]$LanAccess)\n" + File.ReadAllText(lanHarness), new System.Text.UTF8Encoding(true));
    runner.Start("lan-launcher", ProcessRunner.PowerShell, root, ProcessRunner.ScriptArguments(lanHarness, new Dictionary<string, string?> { ["LanAccess"] = null }));
    await Wait(() => logs.Any(s => s.Contains("[lan-launcher] 終了コード")));
    Assert(logs.Any(s => s.Contains("MOCK-SERVER-OK") && s.Contains("--host 0.0.0.0") && s.Contains("--port 9931")), "LAN switch must bind to all IPv4 interfaces on the existing port");
    Assert(logs.Any(s => s.Contains("[lan-launcher] 終了コード 0")), "LAN launcher must succeed with a mock executable");
    Console.WriteLine("PASS: LAN launcher switch and persisted preference; no model loaded");
    logs.Clear();
    var absoluteHarness = File.ReadAllText(harness).Replace("-ModelPath model.gguf -MmprojPath mmproj.gguf -ServerExe 'fake server.cmd'",
        "-ModelPath (Join-Path $PSScriptRoot 'model.gguf') -MmprojPath (Join-Path $PSScriptRoot 'mmproj.gguf') -ServerExe (Join-Path $PSScriptRoot 'fake server.cmd')");
    File.WriteAllText(harness, absoluteHarness, new System.Text.UTF8Encoding(true));
    runner.Start("absolute-launcher", ProcessRunner.PowerShell, root, ProcessRunner.ScriptArguments(harness, new Dictionary<string, string?>()));
    await Wait(() => logs.Any(s => s.Contains("[absolute-launcher] 終了コード")));
    Assert(logs.Any(s => s.Contains("MOCK-SERVER-OK") && s.Contains(Path.Combine(root, "model.gguf"))) && logs.Any(s => s.Contains("[absolute-launcher] 終了コード 0")), "Absolute asset paths must reach the server without joining the repository prefix");
    Console.WriteLine("PASS: absolute model, mmproj and executable paths; no model loaded");

    var freePort = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    freePort.Start();
    var proxyPort = ((System.Net.IPEndPoint)freePort.LocalEndpoint).Port;
    freePort.Stop();
    runner.Start("lan-proxy", ProcessRunner.PowerShell, repository.FullName,
        ProcessRunner.ScriptArguments(Path.Combine(repository.FullName, "Cli", "Start-CodexLanProxy.ps1"), new Dictionary<string, string?> { ["Port"] = proxyPort.ToString() }));
    await Wait(() => logs.Any(s => s.Contains($"http://0.0.0.0:{proxyPort}")) || exits.Any(e => e.Name == "lan-proxy"));
    Assert(runner.IsRunning("lan-proxy"), "App-managed LAN proxy must start successfully");
    using (var proxyClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) })
    {
        var health = await proxyClient.GetStringAsync($"http://127.0.0.1:{proxyPort}/health");
        using var healthDocument = System.Text.Json.JsonDocument.Parse(health);
        Assert(healthDocument.RootElement.GetProperty("listenHost").GetString() == "0.0.0.0"
            && healthDocument.RootElement.GetProperty("upstream").GetString() == "http://127.0.0.1:9931", "Launcher must expose LAN and retain the local backend");
    }
    runner.Stop("lan-proxy");
    await Wait(() => exits.Any(e => e.Name == "lan-proxy" && e.StopRequested));
    freePort = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, proxyPort);
    freePort.Start(); freePort.Stop();
    Console.WriteLine("PASS: app-managed Node proxy LAN binding, health and process-tree shutdown");


    logs.Clear();
    runner.Start("exit", ProcessRunner.PowerShell, root, new[] { "-NoProfile", "-Command", "[Console]::Error.WriteLine('intentional error'); exit 7" });
    await Wait(() => logs.Any(s => s.Contains("[exit] 終了コード")));
    Assert(logs.Any(s => s.Contains("intentional error")) && logs.Any(s => s.Contains("終了コード 7")), "stderr / nonzero exit missing");
    await Wait(() => exits.Any(e => e.Name == "exit"));
    Assert(exits.Any(e => e.Name == "exit" && e.Code == 7 && !e.StopRequested), "Unexpected failure must remain distinguishable from a requested stop");
    Console.WriteLine("PASS: stderr and nonzero exit reporting");

    var childPid = Path.Combine(root, "child.txt");
    var treeScript = Path.Combine(root, "tree.ps1");
    File.WriteAllText(treeScript, "$p = Start-Process -FilePath '" + ProcessRunner.PowerShell.Replace("'", "''") + "' -ArgumentList '-NoProfile -Command Start-Sleep -Seconds 60' -WindowStyle Hidden -PassThru; [IO.File]::WriteAllText('" + childPid.Replace("'", "''") + "', [string]$p.Id); Start-Sleep -Seconds 60");
    runner.Start("tree", ProcessRunner.PowerShell, root, ProcessRunner.ScriptArguments(treeScript, new Dictionary<string, string?>()));
    await Wait(() => File.Exists(childPid) && File.ReadAllText(childPid).Length > 0);
    var child = Process.GetProcessById(int.Parse(File.ReadAllText(childPid)));
    var rejected = false;
    try { runner.Start("tree", ProcessRunner.PowerShell, root, Array.Empty<string>()); } catch (InvalidOperationException) { rejected = true; }
    Assert(rejected, "Duplicate start must be rejected");
    runner.Stop("tree");
    await Wait(() => child.HasExited);
    await Wait(() => !runner.IsRunning("tree"));
    await Wait(() => exits.Any(e => e.Name == "tree"));
    Assert(exits.Any(e => e.Name == "tree" && e.StopRequested), "Process tree kill must be reported as a requested stop");
    child.Dispose();
    Console.WriteLine("PASS: duplicate prevention and owned process tree shutdown");
}
finally
{
    // Only the unique temporary directory created by this test is removed.
    Directory.Delete(root, recursive: true);
}
