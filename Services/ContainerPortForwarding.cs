using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace LocalLlm.Gui.Services;

public sealed class ContainerPortMapping
{
    public int WindowsPort { get; set; }
    public int ContainerPort { get; set; }
}

// The listener is local to Windows; each connection uses the container engine's
// existing exec transport, so changing mappings never recreates the container.
internal sealed class ContainerPortForwarding : IDisposable
{
    private readonly Dictionary<int, Forwarder> forwards = new();

    internal static HashSet<int> ParseListeningPorts(string output)
    {
        HashSet<int> ports = new();
        foreach (string line in output.Split('\n')) {
            string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4 || fields[3] != "0A") continue;
            int colon = fields[1].LastIndexOf(':');
            if (colon >= 0 && int.TryParse(fields[1][(colon + 1)..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int port) && port is >= 1 and <= 65535) ports.Add(port);
        }
        return ports;
    }

    public void Apply(ContainerRuntime runtime, string id, IReadOnlyList<ContainerPortMapping> mappings)
    {
        if (mappings.Any(m => m.WindowsPort is < 1 or > 65535 || m.ContainerPort is < 1 or > 65535) ||
            mappings.Select(m => m.WindowsPort).Distinct().Count() != mappings.Count)
            throw new ArgumentException("ポート番号は 1～65535 で指定し、Windows 側の番号を重複させないでください。");
        var added = new Dictionary<int, Forwarder>();
        try {
            foreach (var mapping in mappings.Where(m => !forwards.ContainsKey(m.WindowsPort)))
                added.Add(mapping.WindowsPort, new Forwarder(runtime.Executable, ContainerRuntime.ContainerName(id), mapping.WindowsPort, mapping.ContainerPort));
        }
        catch { foreach (var forward in added.Values) forward.Dispose(); throw; }
        foreach (int port in forwards.Keys.Except(mappings.Select(m => m.WindowsPort)).ToArray()) { forwards[port].Dispose(); forwards.Remove(port); }
        foreach (var (port, forward) in added) forwards.Add(port, forward);
        foreach (var mapping in mappings) forwards[mapping.WindowsPort].ContainerPort = mapping.ContainerPort;
    }

    public void Dispose() { foreach (var forward in forwards.Values) forward.Dispose(); forwards.Clear(); }

    private sealed class Forwarder : IDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cancellation = new();
        private readonly ConcurrentDictionary<TcpClient, byte> clients = new();
        private readonly string executable, name;
        public int ContainerPort { get; set; }

        public Forwarder(string executable, string name, int windowsPort, int containerPort)
        {
            this.executable = executable; this.name = name; ContainerPort = containerPort;
            listener = new TcpListener(IPAddress.Loopback, windowsPort);
            listener.Start();
            _ = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            try {
                while (!cancellation.IsCancellationRequested) {
                    TcpClient client = await listener.AcceptTcpClientAsync(cancellation.Token);
                    clients.TryAdd(client, 0);
                    _ = RelayAsync(client, ContainerPort);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) when (cancellation.IsCancellationRequested) { }
        }

        private async Task RelayAsync(TcpClient client, int port)
        {
            using (client) using (Process process = new()) {
                try {
                    process.StartInfo = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                    // Bash otherwise redirects a background job's stdin to /dev/null.
                    foreach (string arg in new[] { "exec", "-i", name, "bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/" + port + " || exit 1; cat <&0 >&3 & pid=$!; cat <&3; kill $pid 2>/dev/null; wait $pid 2>/dev/null" }) process.StartInfo.ArgumentList.Add(arg);
                    process.Start();
                    Task errors = process.StandardError.ReadToEndAsync();
                    using NetworkStream stream = client.GetStream();
                    Task input = stream.CopyToAsync(process.StandardInput.BaseStream, cancellation.Token);
                    Task output = process.StandardOutput.BaseStream.CopyToAsync(stream, cancellation.Token);
                    Task finished = await Task.WhenAny(input, output, process.WaitForExitAsync(cancellation.Token));
                    if (finished == input && input.IsCompletedSuccessfully) {
                        process.StandardInput.Close();
                        await Task.WhenAny(output, process.WaitForExitAsync(cancellation.Token));
                    }
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                    await errors;
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
                finally { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } clients.TryRemove(client, out _); }
            }
        }

        public void Dispose() { cancellation.Cancel(); listener.Stop(); foreach (TcpClient client in clients.Keys) client.Dispose(); }
    }
}
