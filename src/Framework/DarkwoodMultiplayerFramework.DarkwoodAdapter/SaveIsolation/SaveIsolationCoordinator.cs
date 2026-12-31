using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using DarkwoodMultiplayerFramework.Core;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// Apply the save isolation plan to the game adapter.
/// Each guest connection uses a new session profile.
/// </summary>
internal static class SaveIsolationCoordinator
{
    private static readonly object Gate = new object();
    private static string _sessionId = string.Empty;
    private static string _sessionRoot = string.Empty;
    private static bool _ready;

    public static string CurrentSessionId { get { lock (Gate) return _sessionId; } }
    public static string CurrentSessionRoot { get { lock (Gate) return _sessionRoot; } }
    public static string CurrentProfileDirectory
    {
        get
        {
            lock (Gate) return string.IsNullOrEmpty(_sessionRoot) ? string.Empty : Path.Combine(_sessionRoot, "profile");
        }
    }
    public static bool SessionActive { get { lock (Gate) return !string.IsNullOrEmpty(_sessionId); } }

#if TOGETHER
    private static string BepInExRoot => CoopSavePaths.Root;
#else
    private static string BepInExRoot => Paths.BepInExRootPath;
#endif

    /// <summary>Create the profile, recovery and journal directories with session metadata.</summary>
    public static string BeginSession(string hostKey)
    {
        lock (Gate)
        {
            _sessionId = SaveIsolationPlan.NewSessionId();
            _sessionRoot = SaveIsolationPlan.SessionDirectory(BepInExRoot, _sessionId);
            Directory.CreateDirectory(Path.Combine(_sessionRoot, "profile"));
            Directory.CreateDirectory(Path.Combine(_sessionRoot, "journal"));
            Directory.CreateDirectory(Path.Combine(_sessionRoot, "recovery"));
            WriteMetadata("open", hostKey, null);
            _ready = false;
            SaveDiagnostics.Log($"[SAVE-ISOLATION] Created session {_sessionId} at {_sessionRoot} (host={hostKey})");
            return _sessionId;
        }
    }

    /// <summary>Mark the installed profile ready before passing it to the save manager.</summary>
    public static void MarkReady(string? note = null)
    {
        lock (Gate)
        {
            if (string.IsNullOrEmpty(_sessionId)) return;
            _ready = true;
            WriteMetadata("ready", string.Empty, note);
        }
    }

    /// <summary>Record how the session ended and retain recovery data.</summary>
    public static string EndSession(string state, string? note = null)
    {
        lock (Gate)
        {
            var root = _sessionRoot;
            if (!string.IsNullOrEmpty(_sessionId)) WriteMetadata(state, string.Empty, note);
            SaveDiagnostics.Log($"[SAVE-ISOLATION] Closed session {_sessionId} (state={state}, directory retained)");
            _sessionId = string.Empty;
            _sessionRoot = string.Empty;
            _ready = false;
            PruneClosedSessions(keep: 3);
            return root;
        }
    }

    /// <summary>Mark sessions left open by an unexpected shutdown as abandoned.</summary>
    public static void RecoverIncompleteSessions()
    {
        try
        {
            var root = SaveIsolationPlan.SessionsRoot(BepInExRoot);
            if (!Directory.Exists(root)) return;
            foreach (var directory in Directory.GetDirectories(root))
            {
                var metadataPath = Path.Combine(directory, "metadata.json");
                if (!File.Exists(metadataPath)) continue;
                var metadata = File.ReadAllText(metadataPath);
                if (metadata.IndexOf("\"state\":\"open\"", StringComparison.Ordinal) < 0) continue;
                var hostKey = ExtractField(metadata, "hostKey") ?? "unknown";
                File.WriteAllText(metadataPath, SaveIsolationPlan.BuildSessionMetadata("abandoned", hostKey, Path.GetFileName(directory), DateTime.UtcNow, "Unexpected exit detected at startup"));
                SaveDiagnostics.Log($"[SAVE-ISOLATION] Marked interrupted session {Path.GetFileName(directory)} as abandoned and retained its directory.");
            }
        }
        catch (Exception error) { SaveDiagnostics.Log("[SAVE-ISOLATION] Recovery scan failed: " + error.Message); }
    }

    private static void WriteMetadata(string state, string hostKey, string? note)
    {
        try
        {
            if (string.IsNullOrEmpty(_sessionId) || string.IsNullOrEmpty(_sessionRoot)) return;
            var path = Path.Combine(_sessionRoot, "metadata.json");
            File.WriteAllText(path, SaveIsolationPlan.BuildSessionMetadata(state, hostKey, _sessionId, DateTime.UtcNow, note));
        }
        catch (Exception error) { SaveDiagnostics.Log("[SAVE-ISOLATION] Could not write metadata: " + error.Message); }
    }

    /// <summary>Keep the most recent closed sessions and never remove open or ready sessions.</summary>
    private static void PruneClosedSessions(int keep)
    {
        try
        {
            var root = SaveIsolationPlan.SessionsRoot(BepInExRoot);
            if (!Directory.Exists(root)) return;
            var candidates = new List<(string Path, DateTime Created)>();
            foreach (var directory in Directory.GetDirectories(root))
            {
                var metadataPath = Path.Combine(directory, "metadata.json");
                if (!File.Exists(metadataPath)) continue;
                var metadata = File.ReadAllText(metadataPath);
                if (metadata.IndexOf("\"state\":\"open\"", StringComparison.Ordinal) >= 0) continue;
                if (metadata.IndexOf("\"state\":\"ready\"", StringComparison.Ordinal) >= 0) continue;
                candidates.Add((directory, Directory.GetLastWriteTimeUtc(directory)));
            }
            foreach (var stale in candidates.OrderByDescending(x => x.Created).Skip(keep))
            {
                try { Directory.Delete(stale.Path, true); SaveDiagnostics.Log("[SAVE-ISOLATION] Removing old session directory: " + stale.Path); }
                catch (Exception error) { SaveDiagnostics.Log("[SAVE-ISOLATION] Cleanup failed. Retaining directory: " + error.Message); }
            }
        }
        catch (Exception error) { SaveDiagnostics.Log("[SAVE-ISOLATION] Session cleanup failed: " + error.Message); }
    }

    private static string? ExtractField(string json, string field)
    {
        var marker = "\"" + field + "\":\"";
        var start = json.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return null;
        start += marker.Length;
        var end = json.IndexOf('"', start);
        return end > start ? json.Substring(start, end - start) : null;
    }
}
