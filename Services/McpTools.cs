using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalLlm.Gui.Services;

static class McpTools
{
    static readonly Dictionary<string, JsonObject> tools = Build();
    public static IEnumerable<JsonObject> Definitions => tools.Values;
    public static bool IsKnown(string name) => tools.ContainsKey(name);

    static Dictionary<string, JsonObject> Build()
    {
        Dictionary<string, JsonObject> result = new(StringComparer.Ordinal);
        void Add(string name, string description, bool readOnly, JsonObject properties, params string[] required)
            => result.Add(name, new JsonObject {
                ["name"] = name, ["description"] = description,
                ["annotations"] = new JsonObject { ["readOnlyHint"] = readOnly },
                ["inputSchema"] = new JsonObject {
                    ["type"] = "object", ["properties"] = properties,
                    ["required"] = new JsonArray(required.Select(key => (JsonNode?)JsonValue.Create(key)).ToArray()),
                    ["additionalProperties"] = false
                }
            });
        JsonObject Text(int maxLength) => new() { ["type"] = "string", ["maxLength"] = maxLength };
        JsonObject Integer(int minimum, int maximum) => new() { ["type"] = "integer", ["minimum"] = minimum, ["maximum"] = maximum };

        Add("app_status", "Read the active chat ID, current page and busy state.", true, new());
        Add("server_status", "Read inference server connection, startup and process ownership state.", true, new());
        Add("server_start", "Start the configured inference server. Poll server_status until connected.", false, new());
        Add("server_stop", "Stop the GUI-managed inference server when chat and investigations are idle.", false, new());
        Add("settings_get", "Read selected app settings and current GUI tool permissions.", true, new());
        Add("settings_update", "Save chat reasoning display or the provider's reasoning effort.", false, new() {
            ["showReasoning"] = new JsonObject { ["type"] = "boolean" },
            ["reasoningEffort"] = new JsonObject {
                ["type"] = "string", ["enum"] = new JsonArray("none", "low", "medium", "high", "xhigh")
            }
        });
        Add("chat_list", "List saved chats, newest first.", true, new() { ["offset"] = Integer(0, int.MaxValue) });
        Add("chat_new", "Create and select an empty chat without a workspace.", false, new());
        Add("chat_select", "Select an existing chat in the GUI.", false, new() { ["chatId"] = Text(128) }, "chatId");
        Add("chat_history", "Read a page of saved user and assistant text, retaining original message indexes.", true, new() {
            ["chatId"] = Text(128), ["offset"] = Integer(0, int.MaxValue)
        }, "chatId");
        Add("chat_send", "Send a plain-text message to the selected GUI chat with model tools disabled. Returns a turnId for chat_result.", false,
            new() { ["chatId"] = Text(128), ["text"] = Text(20000) }, "chatId", "text");
        Add("chat_result", "Read an MCP turn's status and its final answer when available.", true, new() { ["turnId"] = Text(128) }, "turnId");
        Add("chat_cancel", "Request cancellation of a running MCP turn.", false, new() { ["turnId"] = Text(128) }, "turnId");

        ChatTools existing = new("", allowWeb: true, allowWrites: false);
        foreach (JsonNode? item in existing.Definitions())
        {
            if (item?["function"] is not JsonObject function ||
                function["name"]?.GetValue<string>() is not ("list_directory" or "search_files" or "read_file" or "web_search" or "web_read") ||
                function["parameters"] is not JsonObject schema || schema["properties"] is not JsonObject properties ||
                schema["required"] is not JsonArray required) continue;
            string name = function["name"]!.GetValue<string>();
            if (name is "list_directory" or "search_files" or "read_file") properties["chatId"] = Text(128);
            List<string> keys = required.Select(key => key!.GetValue<string>()).ToList();
            if (properties.ContainsKey("chatId")) keys.Add("chatId");
            Add(name, function["description"]!.GetValue<string>(), true, (JsonObject)properties.DeepClone(), [.. keys]);
        }
        return result;
    }

    public static void Validate(string name, JsonObject arguments)
    {
        JsonObject tool = tools[name];
        JsonObject schema = (JsonObject)tool["inputSchema"]!;
        JsonObject properties = (JsonObject)schema["properties"]!;
        foreach (JsonNode? key in (JsonArray)schema["required"]!)
            if (key is not null && !arguments.ContainsKey(key.GetValue<string>()))
                throw new ArgumentException($"{key} が必要です。");

        foreach ((string key, JsonNode? value) in arguments)
        {
            if (properties[key] is not JsonObject rules || value is not JsonValue scalar)
                throw new ArgumentException($"引数 {key} は無効です。");
            bool valid = rules["type"]?.GetValue<string>() switch {
                "string" => scalar.TryGetValue(out string? text)
                    && (rules["maxLength"] == null || text.Length <= rules["maxLength"]!.GetValue<int>())
                    && (rules["enum"] is not JsonArray choices || choices.Any(choice => choice?.GetValue<string>() == text)),
                "boolean" => scalar.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
                "integer" => scalar.TryGetValue(out int number)
                    && number >= (rules["minimum"]?.GetValue<int>() ?? int.MinValue)
                    && number <= (rules["maximum"]?.GetValue<int>() ?? int.MaxValue),
                _ => false
            };
            if (!valid) throw new ArgumentException($"引数 {key} の値が無効です。");
        }
    }
}
