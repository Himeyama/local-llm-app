using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace LocalLlm.Gui.Services;

// Each managed container uses an app-owned folder, never an arbitrary host workspace.
internal sealed class ContainerRuntime(string executable, Func<IReadOnlyList<string>, CancellationToken, TimeSpan, Task<string>>? runOverride = null)
{
    public const string Label = "io.local-llm-gui.workspace";
    public const string Image = "registry.fedoraproject.org/fedora:44";
    public string Executable { get; } = executable;
    public string Engine => Path.GetFileNameWithoutExtension(Executable).ToLowerInvariant();
    private static readonly SemaphoreSlim MachineGate = new(1, 1);

    // Do not start a machine during startup cleanup. Call this only when the
    // user actually creates or enters a container workspace.
    public async Task EnsureAvailableAsync(CancellationToken ct)
    {
        if (Engine != "podman") return;
        await MachineGate.WaitAsync(ct).ConfigureAwait(false);
        try {
            try { await RunCheckedAsync(["info", "--format", "{{.Host.Arch}}"], ct, TimeSpan.FromSeconds(15)).ConfigureAwait(false); return; }
            catch (Exception ex) when (ex is IOException or TimeoutException) { }

            string machines = await RunCheckedAsync(["machine", "list", "--format", "json"], ct, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(machines);
            JsonElement? defaultMachine = null;
            foreach (JsonElement machine in document.RootElement.EnumerateArray()) {
                if (machine.TryGetProperty("Default", out JsonElement isDefault) && isDefault.ValueKind == JsonValueKind.True) { defaultMachine = machine; break; }
            }
            if (defaultMachine is not JsonElement selected || !selected.TryGetProperty("Name", out JsonElement machineName) || string.IsNullOrWhiteSpace(machineName.GetString()))
                throw new IOException("Podman の既定の仮想マシンがありません。Podman Desktop で仮想マシンの設定を確認してください。");
            bool starting = selected.TryGetProperty("Starting", out JsonElement startingState) && startingState.ValueKind == JsonValueKind.True;
            if (!selected.TryGetProperty("Running", out JsonElement running) || running.ValueKind != JsonValueKind.True) {
                if (!starting) await RunCheckedAsync(["machine", "start", machineName.GetString()!], ct, TimeSpan.FromMinutes(3)).ConfigureAwait(false);
            }
            Stopwatch deadline = Stopwatch.StartNew();
            while (true) {
                try { await RunCheckedAsync(["info", "--format", "{{.Host.Arch}}"], ct, TimeSpan.FromSeconds(30)).ConfigureAwait(false); break; }
                catch (Exception ex) when (starting && deadline.Elapsed < TimeSpan.FromMinutes(2) && ex is IOException or TimeoutException) {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
            }
        }
        catch (JsonException ex) { throw new IOException("Podman 仮想マシンの状態を読み取れません。", ex); }
        finally { MachineGate.Release(); }
    }

    public static string? FindExecutable(string name)
    {
        if (name is not ("podman" or "docker")) throw new ArgumentException("Unknown container engine.", nameof(name));
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) {
            try {
                string candidate = Path.Combine(directory.Trim().Trim('"'), name + ".exe");
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        string? programFiles = Environment.GetEnvironmentVariable("ProgramFiles");
        if (!string.IsNullOrWhiteSpace(programFiles)) {
            string installed = name == "podman"
                ? Path.Combine(programFiles, "RedHat", "Podman", "podman.exe")
                : Path.Combine(programFiles, "Docker", "Docker", "resources", "bin", "docker.exe");
            if (File.Exists(installed)) return Path.GetFullPath(installed);
        }
        return null;
    }

    public static ContainerRuntime? Detect()
    {
        string? path = FindExecutable("podman") ?? FindExecutable("docker");
        return path == null ? null : new ContainerRuntime(path);
    }

    public static string ContainerName(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("コンテナ ID が不正です。");
        return "local-llm-gui-" + id;
    }

    public static string WorkspaceDirectory(string id)
    {
        _ = ContainerName(id);
        return Path.Combine(Settings.DataDirectory, "container-workspaces", id);
    }

    public static void DeleteWorkspaceDirectory(string id)
    {
        string directory = WorkspaceDirectory(id);
        if (!Directory.Exists(directory)) return;
        try {
            ClearReadOnlyFiles(directory);
            Directory.Delete(directory, recursive: true);
        }
        catch (UnauthorizedAccessException ex) {
            throw new IOException("作業フォルダーへのアクセスが拒否されました。フォルダーを使用しているエディターや端末を閉じ、フォルダーのアクセス権を確認してから、もう一度お試しください。", ex);
        }
        catch (IOException ex) {
            throw new IOException("作業フォルダーを削除できません。フォルダーを使用しているエディターや端末を閉じ、もう一度お試しください。詳細: " + ex.Message, ex);
        }
    }

    private static void ClearReadOnlyFiles(string directory)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory)) {
            FileAttributes attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
            if ((attributes & FileAttributes.Directory) != 0) ClearReadOnlyFiles(entry);
            else if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(entry, attributes & ~FileAttributes.ReadOnly);
        }
    }

    public async Task CreateAsync(string id, CancellationToken ct)
    {
        string name = ContainerName(id);
        string directory = WorkspaceDirectory(id);
        Directory.CreateDirectory(directory);
        // Podman parses --mount as CSV. Docker uses --volume to preserve commas
        // through Docker-compatible remote engines as well as Docker itself.
        string mount = "type=bind,\"source=" + directory.Replace("\"", "\"\"") + "\",destination=/workspace";
        string[] mountOptions = Engine == "docker" ? ["--volume", directory + ":/workspace"] : ["--mount", mount];
        await RunCheckedAsync(["create", "--name", name, "--label", Label + "=" + id,
            .. mountOptions, "--workdir", "/workspace", Image, "sleep", "infinity"], ct, TimeSpan.FromMinutes(15));
    }

    public async Task StartAsync(string id, CancellationToken ct)
    {
        string name = ContainerName(id);
        DateTime deadline = DateTime.UtcNow.AddSeconds(45);
        while (true) {
            string state = (await RunCheckedAsync(["inspect", "--format", "{{.State.Status}}", name], ct, TimeSpan.FromSeconds(30))).Trim();
            if (state == "running") return;
            if (state is not ("stopping" or "restarting")) break;
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("コンテナの停止処理が完了しませんでした。");
            await Task.Delay(300, ct);
        }
        await RunCheckedAsync(["start", name], ct, TimeSpan.FromMinutes(2));
    }
    public Task StopAsync(string id, CancellationToken ct) => RunCheckedAsync(["stop", "--time", "5", ContainerName(id)], ct, TimeSpan.FromSeconds(30));
    public async Task RemoveAsync(string id, CancellationToken ct)
    {
        string name = ContainerName(id);
        await EnsureAvailableAsync(ct);
        string output = await RunCheckedAsync(["ps", "--all", "--filter", "label=" + Label + "=" + id, "--format", "{{.Names}}"], ct, TimeSpan.FromSeconds(30));
        if (output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains(name, StringComparer.Ordinal))
            await RunCheckedAsync(["rm", "--force", name], ct, TimeSpan.FromSeconds(30));
    }

    public async Task StopManagedAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        HashSet<string> expected = ids.Select(ContainerName).ToHashSet(StringComparer.Ordinal);
        if (expected.Count == 0) return;
        string output = await RunCheckedAsync(["ps", "--filter", "label=" + Label, "--format", "{{.Names}}"], ct, TimeSpan.FromSeconds(30));
        foreach (string name in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (expected.Contains(name))
                await RunCheckedAsync(["stop", "--time", "5", name], ct, TimeSpan.FromSeconds(30));
        }
    }

    public async Task<string> RunCheckedAsync(IReadOnlyList<string> arguments, CancellationToken ct, TimeSpan timeout)
    {
        if (runOverride != null) return await runOverride(arguments, ct, timeout).ConfigureAwait(false);
        ProcessStartInfo info = new(Executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        using Process process = new() { StartInfo = info };
        try { process.Start(); }
        catch (Win32Exception ex) { throw new IOException($"{Engine} を起動できません: {ex.Message}", ex); }
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException) {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync();
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"{Engine} の応答がタイムアウトしました。");
        }
        string output = await stdout;
        string error = await stderr;
        if (process.ExitCode != 0) throw new IOException(FormatError(Engine, string.IsNullOrWhiteSpace(error) ? output : error));
        return output;
    }

    internal static string FormatError(string engine, string error)
    {
        if (engine == "podman" && (error.Contains("Cannot connect to Podman", StringComparison.OrdinalIgnoreCase)
            || error.Contains("unable to connect to Podman socket", StringComparison.OrdinalIgnoreCase)))
            return "Podman に接続できません。Podman Desktop で仮想マシンを起動し、もう一度お試しください。解決しない場合は、ターミナルで podman machine list と podman system connection list を実行して状態を確認してください。";
        return $"{engine}: {error.Trim()}";
    }
}
