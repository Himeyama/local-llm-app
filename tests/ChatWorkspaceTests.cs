using System.Text.Json;
using System.Text.Json.Nodes;
using LocalLlm.Gui.Services;

static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
Assert(JsonSerializer.Deserialize<Settings>("{}")!.AppScale == 1.0, "Legacy settings must default to 100% scale");
Assert(JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(new Settings { AppScale = 1.25 }))!.AppScale == 1.25, "Display scale must survive restart");
Assert(new Settings { AppScale = 0 }.AppScale == 0.75 && new Settings { AppScale = 9 }.AppScale == 1.5 && new Settings { AppScale = double.NaN }.AppScale == 1.0, "Invalid display scales must remain safe");
var workspaces = new List<ChatWorkspace>();
var first = new ChatSession { Workspace = @"C:\work\demo", Title = "既存の会話", UpdatedAt = new DateTime(2020, 1, 1), Messages = new() { new JsonObject { ["role"] = "user", ["content"] = "保持する履歴" } } };
var second = new ChatSession { Workspace = @"c:\work\DEMO\" };
var third = new ChatSession { Workspace = @"C:\work\other" };
var sessions = new[] { first, second, third };
var changed = ChatWorkspace.Reconcile(workspaces, sessions);
Assert(workspaces.Count == 2 && changed.Count == 3, "Legacy sessions must migrate into directory groups");
Assert(first.WorkspaceId == second.WorkspaceId && first.WorkspaceId != third.WorkspaceId, "Workspace membership must match directory groups");
Assert(first.Title == "既存の会話" && first.UpdatedAt.Year == 2020 && first.Messages[0]["content"]!.GetValue<string>() == "保持する履歴", "Migration must preserve transcripts and timestamps");
Assert(ChatWorkspace.Reconcile(workspaces, sessions).Count == 0, "Migration must be idempotent");
workspaces[0].Directory = @"C:\moved";
Assert(ChatWorkspace.Reconcile(workspaces, sessions).Count == 2 && first.Workspace == @"C:\moved" && second.Workspace == first.Workspace, "Workspace directory must apply to all member sessions");
workspaces[0].Expanded = false;
var settings = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(new Settings { ChatWorkspaces = workspaces }))!;
Assert(settings.ChatWorkspaces.Count == 2 && !settings.ChatWorkspaces[0].Expanded && settings.ChatWorkspaces[0].Id == first.WorkspaceId, "Workspace identity, directory and expansion must persist");
var containerWorkspace = new ChatWorkspace { Directory = @"C:\container", ContainerEngine = "podman", ContainerId = Guid.NewGuid().ToString("N") };
var restoredContainer = JsonSerializer.Deserialize<ChatWorkspace>(JsonSerializer.Serialize(containerWorkspace))!;
Assert(restoredContainer.IsContainer && restoredContainer.ContainerEngine == "podman" && restoredContainer.ContainerId == containerWorkspace.ContainerId && !settings.ChatWorkspaces[0].IsContainer, "Container identity and local workspace coexistence must persist");
var emptyWorkspace = new ChatWorkspace { Directory = @"C:\empty" };
settings.ChatWorkspaces.Add(emptyWorkspace);
Assert(ChatWorkspace.Reconcile(settings.ChatWorkspaces, Array.Empty<ChatSession>()).Count == 0 && settings.ChatWorkspaces.Contains(emptyWorkspace), "Empty workspaces must survive without creating a session");
var root = Path.Combine(Path.GetTempPath(), "workspace-tests-" + Guid.NewGuid().ToString("N"));
try {
    var store = new ChatStore(root);
    store.Save(first, updateTimestamp: false);
    var restored = store.Load().Single();
    Assert(restored.WorkspaceId == first.WorkspaceId && restored.UpdatedAt.Year == 2020 && restored.Messages[0].ToJsonString() == first.Messages[0].ToJsonString(), "Session membership and transcript must survive reload");
    store.Delete(first);
    Assert(store.Load().Count == 0 && settings.ChatWorkspaces.Count == 3, "Deleting a last session must preserve its workspace");
}
finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
Console.WriteLine("PASS: legacy grouping, migration idempotence, shared directory changes, workspace expansion persistence, empty workspaces and session roundtrip");

var legacy = JsonSerializer.Deserialize<ChatWorkspace>("""{"Id":"old-default","Directory":"C:/Documents","IsDefault":true}""")!;
var legacyChat = new ChatSession { WorkspaceId = legacy.Id, Workspace = legacy.Directory, Messages = first.Messages, UpdatedAt = first.UpdatedAt };
var folderlessChat = new ChatSession();
var manualFolder = new ChatWorkspace { Directory = legacy.Directory };
var manualChat = new ChatSession { WorkspaceId = manualFolder.Id, Workspace = manualFolder.Directory };
var groups = new List<ChatWorkspace> { legacy, manualFolder };
var migratedChats = new[] { legacyChat, folderlessChat, manualChat };
Assert(ChatWorkspace.Reconcile(groups, migratedChats).SequenceEqual(new[] { legacyChat }), "Only sessions in the former default workspace should be changed");
Assert(groups.SequenceEqual(new[] { manualFolder }) && manualChat.WorkspaceId == manualFolder.Id, "Explicit workspaces must be retained, including one at the same directory");
Assert(legacyChat.WorkspaceId == "" && legacyChat.Workspace == "" && legacyChat.Messages == first.Messages && legacyChat.UpdatedAt == first.UpdatedAt, "Former default sessions must become folderless and retain history");
Assert(ChatWorkspace.Reconcile(groups, migratedChats).Count == 0, "Folderless migration must be idempotent");
var preferences = new Settings { ConsoleExpanded = true, ConsoleHeight = 340, EditorWidthRatio = 0.62, FolderlessChatsExpanded = false };
var savedPreferences = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(preferences))!;
Assert(savedPreferences.ConsoleExpanded == true && savedPreferences.ConsoleHeight == 340 && savedPreferences.EditorWidthRatio == 0.62, "Shared console visibility and pane boundaries must survive restart");
Assert(savedPreferences.ChatWorkspaces.Count == 0 && !savedPreferences.FolderlessChatsExpanded, "Folderless expansion must persist without a saved workspace");
Console.WriteLine("PASS: folderless migration, explicit workspace retention and layout preferences");
