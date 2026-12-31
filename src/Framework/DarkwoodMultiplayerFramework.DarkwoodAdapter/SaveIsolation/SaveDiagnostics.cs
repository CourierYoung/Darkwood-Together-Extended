namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>Use a consistent log prefix for save isolation diagnostics.</summary>
internal static class SaveDiagnostics
{
    public static void Log(string message) => DarkwoodAdapterRuntime.LogMessage(message);
    public static void Warn(string message) => DarkwoodAdapterRuntime.LogMessage("[SAVE-WARN] " + message);
}
