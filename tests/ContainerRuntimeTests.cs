using LocalLlm.Gui.Services;
using System.Diagnostics;
using System.Text.Json;

if (args.Contains("--startup"))
    Environment.SetEnvironmentVariable("LOCAL_LLM_TEST_DATA_ROOT", Path.Combine(Path.GetTempPath(), "LocalLlmGui-startup-test," + Guid.NewGuid().ToString("N")));

var listening = ContainerPortForwarding.ParseListeningPorts("  sl local_address rem_address st\n  0: 0100007F:1F90 00000000:0000 0A\n  1: 00000000:1234 00000000:0000 01\n  2: 00000000000000000000000000000000:1F90 00000000000000000000000000000000:0000 0A\n");
if (!listening.SetEquals([8080])) throw new Exception("Listening ports were not parsed correctly");

string id = Guid.NewGuid().ToString("N");
using (var occupied = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)) {
    occupied.Start();
    int port = ((System.Net.IPEndPoint)occupied.LocalEndpoint).Port;
    using var forwarding = new ContainerPortForwarding();
    var runtime = new ContainerRuntime("podman.exe");
    try { forwarding.Apply(runtime, id, [new() { WindowsPort = port, ContainerPort = 80 }]); throw new Exception("Occupied port accepted"); }
    catch (System.Net.Sockets.SocketException) { }
    try { forwarding.Apply(runtime, id, [new() { WindowsPort = 0, ContainerPort = 80 }]); throw new Exception("Invalid port accepted"); }
    catch (ArgumentException) { }
    try { forwarding.Apply(runtime, id, [new() { WindowsPort = 12345, ContainerPort = 80 }, new() { WindowsPort = 12345, ContainerPort = 81 }]); throw new Exception("Duplicate port accepted"); }
    catch (ArgumentException) { }
}
if (ContainerRuntime.ContainerName(id) != "local-llm-gui-" + id) throw new Exception("Incorrect container name");
if (!ContainerRuntime.WorkspaceDirectory(id).EndsWith(Path.Combine("container-workspaces", id))) throw new Exception("Incorrect workspace path");
string readonlyWorkspace = ContainerRuntime.WorkspaceDirectory(id);
Directory.CreateDirectory(Path.Combine(readonlyWorkspace, "nested"));
string readonlyFile = Path.Combine(readonlyWorkspace, "nested", "readonly.txt");
File.WriteAllText(readonlyFile, "test");
File.SetAttributes(readonlyFile, File.GetAttributes(readonlyFile) | FileAttributes.ReadOnly);
ContainerRuntime.DeleteWorkspaceDirectory(id);
if (Directory.Exists(readonlyWorkspace)) throw new Exception("Read-only workspace files must be removed");
foreach (string invalid in new[] { "../other", "", "other", Guid.NewGuid().ToString() }) {
    try { ContainerRuntime.ContainerName(invalid); throw new Exception("Invalid ID accepted: " + invalid); }
    catch (InvalidDataException) { }
}
string temporary = Path.Combine(Path.GetTempPath(), "container-detect-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temporary);
string? originalPath = Environment.GetEnvironmentVariable("PATH");
string? originalProgramFiles = Environment.GetEnvironmentVariable("ProgramFiles");
try {
    Environment.SetEnvironmentVariable("PATH", temporary);
    Environment.SetEnvironmentVariable("ProgramFiles", temporary);
    if (ContainerRuntime.Detect() != null) throw new Exception("Unexpected engine");
    File.WriteAllText(Path.Combine(temporary, "docker.exe"), "");
    if (ContainerRuntime.Detect()?.Engine != "docker") throw new Exception("Docker not detected");
    File.WriteAllText(Path.Combine(temporary, "podman.exe"), "");
    if (ContainerRuntime.Detect()?.Engine != "podman") throw new Exception("Podman must take priority");
}
finally { Environment.SetEnvironmentVariable("PATH", originalPath); Environment.SetEnvironmentVariable("ProgramFiles", originalProgramFiles); Directory.Delete(temporary, true); }
Console.WriteLine("Container runtime validation passed.");

List<string> calls = [];
int infoCalls = 0;
ContainerRuntime stoppedPodman = new("podman.exe", (arguments, _, _) => {
    string call = string.Join(' ', arguments); calls.Add(call);
    if (arguments[0] == "info" && ++infoCalls == 1) throw new IOException("not connected");
    if (arguments[0] == "machine" && arguments[1] == "list") return Task.FromResult("[{\"Name\":\"default-vm\",\"Default\":true,\"Running\":false}]");
    return Task.FromResult("ok");
});
await stoppedPodman.EnsureAvailableAsync(CancellationToken.None);
if (!calls.Contains("machine start default-vm") || infoCalls != 2) throw new Exception("Stopped Podman machine must start and reconnect");
calls.Clear();
ContainerRuntime onlinePodman = new("podman.exe", (arguments, _, _) => { calls.Add(string.Join(' ', arguments)); return Task.FromResult("amd64"); });
await onlinePodman.EnsureAvailableAsync(CancellationToken.None);
if (calls.Count != 1 || !calls[0].StartsWith("info")) throw new Exception("An already connected Podman must not restart the machine");
calls.Clear();
int startingChecks = 0;
ContainerRuntime startingPodman = new("podman.exe", (arguments, _, _) => {
    calls.Add(string.Join(' ', arguments));
    if (arguments[0] == "info" && ++startingChecks < 3) return Task.FromException<string>(new IOException("starting"));
    return Task.FromResult(arguments[0] == "machine" ? "[{\"Name\":\"default-vm\",\"Default\":true,\"Running\":false,\"Starting\":true}]" : "amd64");
});
await startingPodman.EnsureAvailableAsync(CancellationToken.None);
if (calls.Any(call => call.Contains("machine start")) || startingChecks != 3) throw new Exception("An already starting machine must be awaited without another start");
calls.Clear();
ContainerRuntime noMachine = new("podman.exe", (arguments, _, _) => {
    calls.Add(string.Join(' ', arguments));
    return arguments[0] == "info" ? Task.FromException<string>(new IOException("not connected")) : Task.FromResult("[]");
});
try { await noMachine.EnsureAvailableAsync(CancellationToken.None); throw new Exception("A missing machine must be reported"); }
catch (IOException) { }
if (calls.Any(call => call.Contains("machine start") || call.Contains("machine init"))) throw new Exception("A missing machine must not be created or started");
calls.Clear();
ContainerRuntime docker = new("docker.exe", (arguments, _, _) => { calls.Add(string.Join(' ', arguments)); return Task.FromResult(""); });
await docker.EnsureAvailableAsync(CancellationToken.None);
if (calls.Count != 0) throw new Exception("Docker must not invoke Podman machine commands");
Console.WriteLine("PASS: Podman machine auto-start, existing connection, missing machine and Docker handling");

string translated = ContainerRuntime.FormatError("podman", "Cannot connect to Podman. Error: unable to connect to Podman socket");
if (!translated.Contains("Podman に接続できません") || !translated.Contains("podman machine list") || translated.Contains("Cannot connect")) throw new Exception("Podman connection error was not translated");
if (!ContainerRuntime.FormatError("podman", "permission denied").Contains("permission denied")) throw new Exception("Unrelated errors must be preserved");
calls.Clear();
infoCalls = 0;
await stoppedPodman.RemoveAsync(id, CancellationToken.None);
if (!calls.Contains("machine start default-vm") || !calls.Any(call => call.StartsWith("ps "))) throw new Exception("Removing a workspace must reconnect before listing containers");

if (args.Contains("--forward-integration")) {
    ContainerRuntime runtime = ContainerRuntime.Detect() ?? throw new Exception("No container engine");
    string testId = Guid.NewGuid().ToString("N");
    string name = ContainerRuntime.ContainerName(testId);
    bool created = false;
    try {
        await runtime.RunCheckedAsync(["create", "--name", name, "--label", ContainerRuntime.Label + "=" + testId,
            "--entrypoint", "python3", "docker.io/openwebui/open-webui:latest", "-u", "-m", "http.server", "18765", "--bind", "127.0.0.1"], CancellationToken.None, TimeSpan.FromMinutes(2));
        created = true;
        await runtime.StartAsync(testId, CancellationToken.None);
        using var reservation = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((System.Net.IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        using var forwarding = new ContainerPortForwarding();
        forwarding.Apply(runtime, testId, [new() { WindowsPort = port, ContainerPort = 18765 }]);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        string response = await http.GetStringAsync($"http://127.0.0.1:{port}/");
        if (!response.Contains("Directory listing for")) throw new Exception("HTTP response was not relayed");
        Console.WriteLine("PASS: HTTP request and response through container port forwarding");
    }
    finally { if (created) await runtime.RemoveAsync(testId, CancellationToken.None); }
}

if (args.Contains("--integration")) {
    int engineIndex = Array.IndexOf(args, "--engine");
    ContainerRuntime runtime = engineIndex >= 0 && engineIndex + 1 < args.Length
        ? new ContainerRuntime(Path.GetFullPath(args[engineIndex + 1]))
        : ContainerRuntime.Detect() ?? throw new Exception("No container engine");
    string integrationId = Guid.NewGuid().ToString("N");
    string workspace = ContainerRuntime.WorkspaceDirectory(integrationId);
    bool created = false;
    try {
        await runtime.CreateAsync(integrationId, CancellationToken.None);
        created = true;
        await runtime.StartAsync(integrationId, CancellationToken.None);
        string echo = await ChatCommandExecution.RunContainerAsync(runtime, integrationId, "echo hi", workspace, workspace, 30, CancellationToken.None);
        using JsonDocument echoResult = JsonDocument.Parse(echo);
        if (echoResult.RootElement.GetProperty("stdout").GetString() != "hi\n" ||
            echoResult.RootElement.GetProperty("stderr").GetString() != "" ||
            echoResult.RootElement.GetProperty("exit_code").GetInt32() != 0) throw new Exception("Simple command failed: " + echo);
        File.WriteAllText(Path.Combine(workspace, "host.txt"), "shared");
        string result = await ChatCommandExecution.RunContainerAsync(runtime, integrationId, "cat host.txt; echo container > result.txt", workspace, workspace, 30, CancellationToken.None);
        if (!result.Contains("shared") || File.ReadAllText(Path.Combine(workspace, "result.txt")).Trim() != "container") throw new Exception("Shared workspace failed: " + result);
        string failure = await ChatCommandExecution.RunContainerAsync(runtime, integrationId, "echo error-text >&2; exit 7", workspace, workspace, 30, CancellationToken.None);
        if (!failure.Contains("error-text") || !failure.Contains("\"exit_code\": 7") || !failure.Contains("\"timed_out\": false")) throw new Exception("Exit status or stderr was lost: " + failure);
        string large = await ChatCommandExecution.RunContainerAsync(runtime, integrationId, "head -c 50000 /dev/zero | tr '\\000' x >&2; exit 9", workspace, workspace, 30, CancellationToken.None);
        if (!large.Contains("\"stderr_truncated\": true") || !large.Contains("\"exit_code\": 9")) throw new Exception("Bounded stderr or exit status failed");
        string timeout = await ChatCommandExecution.RunContainerAsync(runtime, integrationId, "sleep 10", workspace, workspace, 1, CancellationToken.None);
        if (!timeout.Contains("\"timed_out\": true")) throw new Exception("Timeout failed: " + timeout);
        using (CancellationTokenSource cancel = new(TimeSpan.FromSeconds(1))) {
            try {
                await ChatCommandExecution.RunContainerAsync(runtime, integrationId, "sleep 3; echo leaked > cancelled.txt", workspace, workspace, 30, cancel.Token);
                throw new Exception("Cancellation did not interrupt the command");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
        await Task.Delay(TimeSpan.FromSeconds(4));
        if (File.Exists(Path.Combine(workspace, "cancelled.txt"))) throw new Exception("Cancelled command continued in the container");
        string internet = await ChatCommandExecution.RunContainerAsync(runtime, integrationId, "curl -fsS --max-time 15 -o /dev/null -w '%{http_code}' https://pypi.org", workspace, workspace, 30, CancellationToken.None);
        if (!internet.Contains("200")) throw new Exception("Internet access failed: " + internet);
        string otherId = Guid.NewGuid().ToString("N");
        string otherWorkspace = ContainerRuntime.WorkspaceDirectory(otherId);
        bool otherCreated = false;
        try {
            await runtime.CreateAsync(otherId, CancellationToken.None); otherCreated = true;
            await runtime.StartAsync(otherId, CancellationToken.None);
            await runtime.StopManagedAsync([integrationId], CancellationToken.None);
            string otherResult = await ChatCommandExecution.RunContainerAsync(runtime, otherId, "echo still-running", otherWorkspace, otherWorkspace, 30, CancellationToken.None);
            if (!otherResult.Contains("still-running")) throw new Exception("Cleanup stopped an unrelated container");
        }
        finally {
            if (otherCreated) await runtime.RemoveAsync(otherId, CancellationToken.None);
            if (Directory.Exists(otherWorkspace)) Directory.Delete(otherWorkspace, recursive: true);
        }
        await runtime.StartAsync(integrationId, CancellationToken.None);
        string retained = await ChatCommandExecution.RunContainerAsync(runtime, integrationId, "cat result.txt", workspace, workspace, 30, CancellationToken.None);
        if (!retained.Contains("container")) throw new Exception("Workspace did not persist: " + retained);
        if (args.Contains("--startup")) {
            Directory.CreateDirectory(Settings.DataDirectory);
            File.WriteAllText(Path.Combine(Settings.DataDirectory, "settings.json"), JsonSerializer.Serialize(new {
                ChatWorkspaces = new[] { new { Id = integrationId, Directory = workspace, DisplayName = "Test container", ContainerEngine = runtime.Engine, ContainerId = integrationId } }
            }));
            string app = Path.GetFullPath(Path.Combine("bin", "container-verify", "LocalLlm.Gui.exe"));
            ProcessStartInfo start = new(app) { UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden };
            start.Environment["LOCAL_LLM_GUI_TEST_DATA_DIRECTORY"] = Settings.DataDirectory;
            start.Environment["PATH"] = Path.GetDirectoryName(runtime.Executable) + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? "");
            using Process gui = Process.Start(start) ?? throw new Exception("Could not start isolated GUI");
            try {
                bool stopped = false;
                DateTime deadline = DateTime.UtcNow.AddSeconds(45);
                while (DateTime.UtcNow < deadline && !gui.HasExited) {
                    string running = await runtime.RunCheckedAsync(["ps", "--filter", "name=" + ContainerRuntime.ContainerName(integrationId), "--format", "{{.Names}}"], CancellationToken.None, TimeSpan.FromSeconds(10));
                    if (!running.Contains(ContainerRuntime.ContainerName(integrationId))) { stopped = true; break; }
                    await Task.Delay(300);
                }
                if (!stopped) throw new Exception("GUI did not stop its previously running container on startup");
                Console.WriteLine("PASS: isolated GUI startup stops its saved running container");
            }
            finally { if (!gui.HasExited) { gui.Kill(entireProcessTree: true); await gui.WaitForExitAsync(); } }
            start.Environment["LOCAL_LLM_GUI_TEST_LIFECYCLE_WORKSPACE"] = integrationId;
            using Process lifecycleGui = Process.Start(start) ?? throw new Exception("Could not start lifecycle test GUI");
            try {
                await lifecycleGui.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
                string lifecycleResult = File.ReadAllText(Path.Combine(Settings.DataDirectory, "lifecycle-test-result.txt"));
                if (lifecycleGui.ExitCode != 0 || lifecycleResult != "started") throw new Exception("GUI could not start the test container: " + lifecycleResult);
                string running = await runtime.RunCheckedAsync(["ps", "--filter", "name=" + ContainerRuntime.ContainerName(integrationId), "--format", "{{.Names}}"], CancellationToken.None, TimeSpan.FromSeconds(10));
                if (running.Contains(ContainerRuntime.ContainerName(integrationId))) throw new Exception("GUI did not stop its test container on exit");
                Console.WriteLine("PASS: isolated GUI starts its selected container and stops it on exit");
            }
            finally { if (!lifecycleGui.HasExited) { lifecycleGui.Kill(entireProcessTree: true); await lifecycleGui.WaitForExitAsync(); } }
        }
        Console.WriteLine("PASS: container creation, shared files, timeout, cancellation, internet, scoped cleanup and restart persistence");
    }
    finally {
        if (created) await runtime.RemoveAsync(integrationId, CancellationToken.None);
        if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
    }
}

namespace LocalLlm.Gui.Services {
    internal static class Settings { public static string DataDirectory => Path.Combine(Environment.GetEnvironmentVariable("LOCAL_LLM_TEST_DATA_ROOT") ?? Path.Combine(Path.GetTempPath(), "LocalLlmGui-test,container"), "LocalLlmGui"); }
    internal static class ProcessRunner { public static string PowerShell => "powershell.exe"; }
}
