using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LocalLlm.Gui.Services;

internal static class ChatOutputCompression
{
    // Restrict filtering to a single, uncomplicated build command. Shell syntax,
    // structured output and failed commands retain their original output.
    private static readonly Regex Build = new(@"^\s*dotnet\s+build(?:\s+[\w.\\/:-]+)*\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string CompressCommandResult(string json)
    {
        try
        {
            var result = JsonNode.Parse(json)?.AsObject();
            if (result == null || !Build.IsMatch(result["command"]?.GetValue<string>() ?? "") ||
                result["exit_code"]?.GetValue<int>() != 0 || result["timed_out"]?.GetValue<bool>() != false ||
                result["stdout_truncated"]?.GetValue<bool>() != false || result["stderr_truncated"]?.GetValue<bool>() != false ||
                !string.IsNullOrWhiteSpace(result["stderr"]?.GetValue<string>())) return json;
            string original = result["stdout"]?.GetValue<string>() ?? "";
            var lines = original.Replace("\r\n", "\n").Split('\n');
            var kept = new List<string>(); int removed = 0;
            foreach (string line in lines)
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("Microsoft (R) Build Engine version ", StringComparison.Ordinal) ||
                    trimmed.StartsWith("Copyright (C) Microsoft Corporation.", StringComparison.Ordinal) ||
                    trimmed == "Determining projects to restore..." || trimmed == "All projects are up-to-date for restore.")
                { removed++; continue; }
                kept.Add(line);
            }
            if (removed == 0 || kept.Count == 0) return json;
            string compressed = string.Join("\n", kept) + "\n[定型行を省略しました]";
            if (compressed.Length >= original.Length) return json;
            result["stdout"] = compressed;
            return result.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { return json; }
    }
}
