using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalLlm.Gui.Services;

public sealed class ChatSession
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "新しいチャット";
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    public string Workspace { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public bool ConsoleOpen { get; set; }
    public List<JsonObject> Messages { get; set; } = new();
    public int? ContextTokens { get; set; }
    public string Summary { get; set; } = "";
    // Automatic compaction retains the visible transcript, but sends only the
    // summary plus messages after this index to the model.
    public int CompactedMessageCount { get; set; }
    public override string ToString() => string.Join(" ", Title.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
}

public sealed class ChatStore(string directory)
{
    private readonly object gate = new();
    private readonly Dictionary<string, bool> consoleVisibility = new();

    public List<ChatSession> Load()
    {
        lock (gate) {
        Directory.CreateDirectory(directory);
        var sessions = new List<ChatSession>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            // A damaged history must not hide the remaining sessions.
            try { var session = JsonSerializer.Deserialize<ChatSession>(File.ReadAllText(file)); if (session != null) { sessions.Add(session); consoleVisibility[session.Id] = session.ConsoleOpen; } }
            catch (JsonException) { }
        }
        return sessions.OrderByDescending(s => s.UpdatedAt).ToList();
        }
    }

    public void Save(ChatSession session, bool updateTimestamp = true)
    {
        lock (gate) {
            var path = SessionPath(session);
            if (!consoleVisibility.TryGetValue(session.Id, out var visible)) {
                visible = File.Exists(path) ? JsonSerializer.Deserialize<ChatSession>(File.ReadAllText(path))?.ConsoleOpen ?? session.ConsoleOpen : session.ConsoleOpen;
                consoleVisibility[session.Id] = visible;
            }
            // A background generation snapshot must not overwrite a newer UI preference.
            session.ConsoleOpen = visible;
            Write(session, updateTimestamp);
        }
    }

    public void SaveConsoleVisibility(ChatSession session, bool visible)
    {
        lock (gate) {
            var path = SessionPath(session);
            // Preserve the latest transcript even when the UI's last snapshot is behind generation.
            var stored = File.Exists(path) ? JsonSerializer.Deserialize<ChatSession>(File.ReadAllText(path)) ?? session : session;
            stored.ConsoleOpen = visible;
            Write(stored, updateTimestamp: false);
            consoleVisibility[session.Id] = visible;
            session.ConsoleOpen = visible;
        }
    }

    private string SessionPath(ChatSession session)
    {
        if (!Guid.TryParseExact(session.Id, "N", out _)) throw new InvalidDataException("チャット ID が不正です。");
        return Path.Combine(directory, session.Id + ".json");
    }

    private void Write(ChatSession session, bool updateTimestamp)
    {
        Directory.CreateDirectory(directory);
        if (updateTimestamp) session.UpdatedAt = DateTime.Now;
        var path = SessionPath(session);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            File.WriteAllText(temporary, JsonSerializer.Serialize(session));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public void Delete(ChatSession session)
    {
        lock (gate) { File.Delete(SessionPath(session)); consoleVisibility.Remove(session.Id); }
    }
}

public sealed class ChatWorkspace
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Directory { get; set; } = "";
    public string DisplayName { get; set; } = "";
    // Retained for reading legacy workspace settings.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsDefault { get; set; }
    // Empty for a local workspace. The engine is persisted so a later change in
    // installed tools does not redirect an existing container to another engine.
    public string ContainerEngine { get; set; } = "";
    public string ContainerId { get; set; } = "";
    public bool AutoPortForwarding { get; set; } = true;
    public List<ContainerPortMapping> PortMappings { get; set; } = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsContainer => !string.IsNullOrWhiteSpace(ContainerId);
    public bool Expanded { get; set; } = true;
    public string Name => !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName : Path.GetFileName(Directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } name ? name : Directory;
    public override string ToString() => Name;

    public static List<ChatSession> Reconcile(List<ChatWorkspace> workspaces, IEnumerable<ChatSession> sessions)
    {
        var changed = new List<ChatSession>();
        foreach (var session in sessions) {
            var workspace = workspaces.FirstOrDefault(w => w.Id == session.WorkspaceId);
            if (workspace == null && !string.IsNullOrWhiteSpace(session.Workspace)) {
                var path = session.Workspace;
                workspace = workspaces.FirstOrDefault(w => string.Equals(w.Directory.TrimEnd('\\', '/'), path.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
                if (workspace == null) { workspace = new ChatWorkspace { Directory = path }; workspaces.Add(workspace); }
            }
            var id = workspace is { IsDefault: false } ? workspace.Id : "";
            var directory = workspace is { IsDefault: false } ? workspace.Directory : "";
            if (session.WorkspaceId == id && session.Workspace == directory) continue;
            session.WorkspaceId = id;
            session.Workspace = directory;
            changed.Add(session);
        }
        workspaces.RemoveAll(w => w.IsDefault);
        return changed;
    }
}
