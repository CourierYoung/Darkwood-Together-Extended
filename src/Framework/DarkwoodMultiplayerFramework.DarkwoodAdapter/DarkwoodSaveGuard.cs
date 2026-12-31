using System;
using System.IO;
using BepInEx;
using HarmonyLib;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

/// <summary>
/// Prevent a guest session from overwriting a local save.
/// </summary>
[HarmonyPatch(typeof(SaveManager), "Save", new[] { typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool) })]
internal static class DarkwoodSaveGuardPatch
{
    private static bool Prefix(SaveManager __instance)
    {
        var runtime = DarkwoodAdapterRuntime.Instance;
        if (runtime == null) return true;
        if (!DarkwoodMultiplayerFramework.Core.SaveIsolationPlan.ShouldBlockClientSave(runtime.IsClient, runtime.SaveGuardActive)) return true;
        DarkwoodAdapterRuntime.LogMessage("[SAVE-GUARD] Blocked local save while guest save protection is active. " +
            "Restart before hosting or playing solo to avoid writing another player's world to your save.");
        // Daytime exits wait for their own save callback to unlock input. Complete
        // just that transition, without saving or notifying other save listeners.
        if (runtime.IsClient && __instance.onSaved != null)
        {
            foreach (var callback in __instance.onSaved.GetInvocationList())
            {
                if (callback.Target is OutsideLocations room && room != null && room.returningToWorld &&
                    callback.Equals(new saveDelegate(room.returningOnSaved)))
                {
                    __instance.onSaved -= room.returningOnSaved;
                    room.returningOnSaved();
                    DarkwoodAdapterRuntime.LogMessage("[INSTANCE] guest return completed without writing a save");
                    break;
                }
            }
        }
        return false;
    }
}

/// <summary>Back up the host profile before sending a save to guests.</summary>
internal static class DarkwoodSaveBackup
{
    private static readonly string[] RootFiles = { "profs.dat", "profs.dat_bak", "playerState.dat" };

    public static void BackupActiveProfile(string baseDirectory, int profileId, string reason)
    {
        try
        {
            if (string.IsNullOrEmpty(baseDirectory) || !Directory.Exists(baseDirectory)) return;
#if TOGETHER
            var root = Path.Combine(CoopSavePaths.Root, "Backups", CoopSaves.WorldId, DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff"));
#else
            var root = Path.Combine(Paths.BepInExRootPath, "DarkwoodMPBackups", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
#endif
            Directory.CreateDirectory(root);
            foreach (var name in RootFiles)
            {
                var source = Path.Combine(baseDirectory, name);
                if (File.Exists(source)) File.Copy(source, Path.Combine(root, name), true);
            }
            var profileDirectory = Path.Combine(baseDirectory, "prof" + profileId);
            if (Directory.Exists(profileDirectory))
            {
                var destination = Path.Combine(root, "prof" + profileId);
                Directory.CreateDirectory(destination);
                foreach (var source in Directory.GetFiles(profileDirectory))
                    File.Copy(source, Path.Combine(destination, Path.GetFileName(source)), true);
            }
            DarkwoodAdapterRuntime.LogMessage($"[SAVE-BACKUP] Backed up the active profile ({reason}) to {root}");
        }
        catch (Exception error) { DarkwoodAdapterRuntime.LogMessage("[SAVE-BACKUP] Backup failed. Continuing multiplayer: " + error.Message); }
    }
}
