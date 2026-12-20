using System.Text.Json.Nodes;

namespace LocalLlm.Gui.Services;

public sealed record ChatQuestion(string Text, IReadOnlyList<string> Options)
{
    public const string ToolName = "request_user_input";
    public const int MinOptions = 2;
    public const int MaxOptions = 6;

    public static ChatQuestion Parse(JsonObject arguments)
    {
        static string TextValue(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : "";

        var question = TextValue(arguments["question"]);
        if (question.Length == 0) throw new ArgumentException("question に質問を入力してください。");
        if (arguments["options"] is not JsonArray { Count: >= MinOptions and <= MaxOptions } options)
            throw new ArgumentException($"options に {MinOptions}〜{MaxOptions} 個の選択肢を指定してください。");
        var choices = options.Select(TextValue).ToArray();
        if (choices.Any(string.IsNullOrEmpty) || choices.Distinct(StringComparer.OrdinalIgnoreCase).Count() != choices.Length)
            throw new ArgumentException("options の選択肢は空欄や重複のない文字列にしてください。");
        return new(question, choices);
    }
}

public sealed record ChatQuestionAnswer(string Text, bool IsOther);
