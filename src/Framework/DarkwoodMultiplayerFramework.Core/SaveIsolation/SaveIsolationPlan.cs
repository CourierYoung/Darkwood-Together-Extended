using System;
using System.IO;
using System.Text;

namespace DarkwoodMultiplayerFramework.Core;

/// <summary>
/// Isolate each guest session from the cached host snapshot.
///   BepInEx/DarkwoodMPClientSaves/
/// Cache snapshots under Hosts by host key. Redirect guest writes to the session profile only.
/// </summary>
public static class SaveIsolationPlan
{
    public const string RootFolderName = "DarkwoodMPClientSaves";

    public static string ClientSavesRoot(string bepinRoot)
    {
        if (string.IsNullOrWhiteSpace(bepinRoot)) throw new ArgumentException("bepinRoot is required", nameof(bepinRoot));
        return Path.Combine(bepinRoot, RootFolderName);
    }

    public static string HostsRoot(string bepinRoot) => Path.Combine(ClientSavesRoot(bepinRoot), "Hosts");

    public static string SessionsRoot(string bepinRoot) => Path.Combine(ClientSavesRoot(bepinRoot), "Sessions");

    public static string HostSnapshotDirectory(string bepinRoot, string hostKey)
        => Path.Combine(HostsRoot(bepinRoot), SanitizeComponent(hostKey), "snapshot");

    public static string SessionDirectory(string bepinRoot, string sessionId)
        => Path.Combine(SessionsRoot(bepinRoot), SanitizeComponent(sessionId));

    public static string SessionProfileDirectory(string bepinRoot, string sessionId)
        => Path.Combine(SessionDirectory(bepinRoot, sessionId), "profile");

    public static string SessionJournalDirectory(string bepinRoot, string sessionId)
        => Path.Combine(SessionDirectory(bepinRoot, sessionId), "journal");

    public static string SessionRecoveryDirectory(string bepinRoot, string sessionId)
        => Path.Combine(SessionDirectory(bepinRoot, sessionId), "recovery");

    public static string SessionMetadataPath(string bepinRoot, string sessionId)
        => Path.Combine(SessionDirectory(bepinRoot, sessionId), "metadata.json");

    /// <summary>Create a time-sortable session ID with a random suffix.</summary>
    public static string NewSessionId() => DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);

    /// <summary>Return a single safe directory name of at most 64 characters.</summary>
    public static string SanitizeComponent(string? raw, string fallback = "unknown")
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var text = raw.Trim();
        var builder = new StringBuilder(Math.Min(text.Length, 64));
        foreach (var ch in text)
        {
            if (builder.Length >= 64) break;
            var safe = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '.' || ch == '_' || ch == '-';
            if (safe) builder.Append(ch);
            else builder.Append('_');
        }
        var result = builder.ToString().Trim('.', '_', '-');
        if (result.Length == 0 || result == "." || result == "..") return fallback;
        return result;
    }

    /// <summary>Check containment after normalizing paths and ignoring case.</summary>
    public static bool IsWithin(string root, string candidate)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(candidate)) return false;
        string fullRoot, fullCandidate;
        try
        {
            fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            fullCandidate = Path.GetFullPath(candidate);
        }
        catch (Exception) { return false; }
        return fullCandidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Block local saves for guests and for hosts still under the guest save guard.
    /// </summary>
    public static bool ShouldBlockClientSave(bool isClient, bool saveGuardActive) => isClient || saveGuardActive;

    /// <summary>Redirect only after the session directory is ready. The guard blocks earlier writes.</summary>
    public static bool ShouldRedirectClientSaveDirectory(bool isClient, string? sessionProfileDirectory)
        => isClient && !string.IsNullOrWhiteSpace(sessionProfileDirectory);

    /// <summary>Session metadata serialized without an extra JSON dependency.</summary>
    public static string BuildSessionMetadata(string state, string hostKey, string sessionId, DateTime createdAtUtc, string? note = null)
    {
        var escapedNote = (note ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"");
        return "{\"state\":\"" + state + "\",\"hostKey\":\"" + SanitizeComponent(hostKey) +
               "\",\"sessionId\":\"" + SanitizeComponent(sessionId) +
               "\",\"createdUtc\":\"" + createdAtUtc.ToString("o") + "\",\"note\":\"" + escapedNote + "\"}";
    }
}
