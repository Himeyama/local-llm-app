using System.Globalization;

namespace LocalLlm.Gui.Services;

internal static class ChatEnvironment
{
    public static string Instructions(string? customPrompt)
    {
        var culture = CultureInfo.CurrentUICulture;
        var language = culture.Equals(CultureInfo.InvariantCulture) ? "the user's language" : culture.EnglishName;
        var instructions = DisplayLanguage() + $"\nUse {language} throughout every reply, including progress updates, tool follow-ups and continuations. " +
            "Keep this language even when code, logs, summaries or tool results use another language. Switch only when explicitly requested. Preserve code and literal quotes.";
        if (culture.TwoLetterISOLanguageName == "ja")
            instructions += "\n別の言語の指定がない限り、途中経過から最終回答まで日本語で書いてください。";
        return string.IsNullOrWhiteSpace(customPrompt) ? instructions : instructions + "\nAdditional system instructions:\n" + customPrompt.Trim();
    }

    public static string DisplayLanguage()
    {
        var culture = CultureInfo.CurrentUICulture;
        return culture.Equals(CultureInfo.InvariantCulture)
            ? "OS display language: unknown."
            : $"OS display language: {culture.EnglishName} ({culture.Name}).";
    }
}
