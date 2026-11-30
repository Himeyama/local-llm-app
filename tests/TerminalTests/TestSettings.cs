namespace LocalLlm.Gui.Services;

internal static class Settings
{
    public static string DataDirectory => Path.Combine(Path.GetTempPath(), "LocalLlmGui-terminal-test");
}
