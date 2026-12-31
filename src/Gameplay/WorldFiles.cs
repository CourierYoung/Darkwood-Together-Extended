// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using DarkwoodTogether;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

internal static class CoopSavePaths
{
    private static readonly string slot = Environment.GetEnvironmentVariable("DARKWOOD_COOP_TEST_SLOT") ?? "";
    internal static bool Isolated => slot.Length != 0;
    internal static string Root { get; } = ResolveRoot();

    private static string ResolveRoot()
    {
        // Keep the existing profile layout. An isolated run can only use its own
        // profiles under this game copy, never a live multiplayer or solo folder.
        if (!Isolated)
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DarkwoodCoop");
        if (!slot.StartsWith("WDLab_", StringComparison.Ordinal) || slot.Length > 64 ||
            slot.Any(c => c != '_' && !char.IsLetterOrDigit(c))) throw new InvalidDataException("Invalid local session.");
        return Path.Combine(Paths.BepInExRootPath, "TestSaves", slot);
    }

    internal static string World(int number)
    {
        if (number < 1 || number > 5) throw new ArgumentOutOfRangeException(nameof(number));
        return Path.Combine(Root, "Worlds", "World-" + number);
    }

    internal static void Validate(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetFullPath(Root);
        if (!full.Equals(root, StringComparison.OrdinalIgnoreCase) &&
            !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Co-op save outside the co-op folder.");
        for (string current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked save paths are unsupported.");
            if (current.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
        }
    }

    // Unity's Windows Mono runtime can fail to replace the first record
    // without a backup path. Keep the last good record in the same folder.
    internal static void Commit(string staged, string path)
    {
        Validate(path);
        Validate(staged);
        string backup = path + ".bak";
        Validate(backup);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (File.Exists(path)) File.Replace(staged, path, backup);
                else File.Move(staged, path);
                return;
            }
            catch (IOException) when (attempt < 3 && File.Exists(staged))
            {
                System.Threading.Thread.Sleep(2 << attempt);
            }
        }
    }

    internal static string Identity(string folder, string name)
    {
        string path = Path.Combine(folder, name);
        Validate(path);
        Directory.CreateDirectory(folder);
        if (!File.Exists(path))
        {
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var id = System.Text.Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("N"));
            output.Write(id, 0, id.Length);
            output.Flush(true);
        }
        if (!Guid.TryParseExact(File.ReadAllText(path).Trim(), "N", out var value) || value == Guid.Empty)
            throw new IOException("This profile has an unreadable ID. Restore its backup before playing.");
        return value.ToString("N");
    }
}

internal static class CoopSaves
{
    private static FileStream? hostLock;
    private static int selected;
    private static string mounted = "";
    internal static bool Active => mounted.Length != 0;
    internal static bool IsHost => Active && hostLock != null;
    internal static bool IsGuest => Active && !IsHost;
    internal static string WorldId { get; private set; } = "";
    internal static string GuestKey { get; private set; } = "";
    internal static string DirectoryOverride => Active ? mounted :
        CoopSavePaths.Isolated ? Path.Combine(CoopSavePaths.Root, "Solo") : "";

    internal static bool HasWorld(int slot)
    {
        string dir = CoopSavePaths.World(slot);
        string profile = Path.Combine(dir, "prof" + slot);
        return File.Exists(Path.Combine(dir, "profs.dat")) || File.Exists(Path.Combine(dir, "profs.dat_bak")) ||
            (Directory.Exists(profile) && Directory.EnumerateFiles(profile, "sav*").Any());
    }

    private static void Bind(SaveManager manager, string folder)
    {
        CoopSavePaths.Validate(folder);
        Directory.CreateDirectory(folder);
        for (int n = 1; n <= 5; ++n) CoopSavePaths.Validate(Path.Combine(folder, "prof" + n));
        mounted = folder;
        manager.disableCloud = true;
        global::Core.currentProfile = null!;
        global::Core.profiles = Enumerable.Range(1, 5).Select(n => new GameProfile(n, false, 0)).ToList();
        manager.CreateDirectories();
        manager.updateFilePaths();
        if (!Same(manager.baseSaveDirectory, folder) ||
            !Same(manager.playerStateFile, Path.Combine(folder, "playerState.dat")) ||
            !Same(manager.localProfilesFile, Path.Combine(folder, "profs.dat")))
            throw new IOException("Co-op save redirection was not applied. Restart the game.");
    }

    private static bool Same(string left, string right) => !string.IsNullOrEmpty(left) && !string.IsNullOrEmpty(right) &&
        Path.GetFullPath(left).Equals(Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private static SaveManager AtTitle()
    {
        if (Player.Instance || global::Core.loadingGame || DarkwoodAdapterRuntime.Instance?.CurrentScene != "Darkwood" ||
            !Singleton<SaveManager>.Instance || !Singleton<UI>.Instance || !Singleton<Controller>.Instance)
            throw new InvalidOperationException("Wait for the title screen to finish loading.");
        return Singleton<SaveManager>.Instance;
    }

    internal static bool IsHostProfile(SaveManager manager)
    {
        if (!IsHost || !manager || global::Core.currentProfile?.id != selected || !Same(manager.baseSaveDirectory, mounted)) return false;
        string dir = Path.Combine(mounted, "prof" + selected);
        return Same(manager.dynamicFile, Path.Combine(dir, "sav.dat")) && Same(manager.staticFile, Path.Combine(dir, "savs.dat"));
    }

    internal static bool TryHost(int slot, out string error)
    {
        error = "";
        FileStream? held = null;
        try
        {
            if (Active || DarkwoodAdapterRuntime.Instance?.SaveGuardActive == true)
                throw new InvalidOperationException("Restart Darkwood before changing saves.");
            var manager = AtTitle();
            string dir = CoopSavePaths.World(slot);
            CoopSavePaths.Validate(dir);
            Directory.CreateDirectory(dir);
            var lockPath = Path.Combine(dir, "world.lock");
            CoopSavePaths.Validate(lockPath);
            held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            bool existing = HasWorld(slot);
            var identity = CoopSavePaths.Identity(dir, "world.id");
            Bind(manager, dir);
            GameProfile profile;
            if (existing)
            {
                var data = manager.loadGameProfiles()?.profiles;
                if (data == null || data.Count != 5 || data.Where((p, i) => p == null || p.id != i + 1).Any() ||
                    !data[slot - 1].Active || data[slot - 1].dead || !data[slot - 1].isCompatible)
                    throw new IOException("This slot cannot be loaded safely. Its files have been preserved.");
                global::Core.profiles = data;
                profile = data[slot - 1];
            }
            else profile = new GameProfile(slot, false, 0) { chapter = 1, skippedPrologue = true };
            global::Core.profiles[slot - 1] = profile;
            global::Core.currentProfile = profile;
            global::Core.doLoadChapterSave = false;
            var controller = Singleton<Controller>.Instance;
            controller.skipTutorial = true;
            controller.difficulty = profile.difficulty;
            manager.updateFilePaths();
            selected = slot;
            WorldId = identity;
            hostLock = held;
            held = null;
            if (!IsHostProfile(manager)) throw new IOException("The selected world is not mounted.");
            var ui = Singleton<UI>.Instance;
            var sequence = existing ? ui.initLoadGame() : ui.initNewGame();
            if (ui.StartCoroutine(sequence) == null) throw new InvalidOperationException("The game could not start this world.");
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            Fix.Warning("Opening world", e);
            return false;
        }
        finally { held?.Dispose(); }
    }

    internal static void PrepareGuest()
    {
        if (IsHost) throw new InvalidOperationException("Restart Darkwood before joining as a guest.");
        var manager = AtTitle();
        GuestKey = CoopRooms.LocalGuestKey();
        Bind(manager, Path.Combine(CoopSavePaths.Root, "GuestLobby"));
    }

    internal static void MountDownloaded(string folder)
    {
        if (!IsGuest || !Same(folder, SaveIsolationCoordinator.CurrentProfileDirectory))
            throw new IOException("The downloaded world does not belong to this session.");
        Bind(Singleton<SaveManager>.Instance, folder);
    }

    internal static void Release()
    {
        hostLock?.Dispose();
        hostLock = null;
    }
}

[HarmonyPatch(typeof(SaveManager), "get_baseSaveDirectory")]
internal static class SaveFolder
{
    private static bool Prefix(ref string __result)
    {
        string dir = CoopSaves.DirectoryOverride;
        if (dir.Length == 0) return true;
        __result = dir;
        return false;
    }
}

[HarmonyPatch(typeof(SaveManager), "get_oldSaveDirectory")]
internal static class LegacyFolder
{
    private static bool Prefix(ref string __result)
    {
        if (!CoopSaves.Active && !CoopSavePaths.Isolated) return true;
        __result = CoopSaves.DirectoryOverride;
        return false;
    }
}

[HarmonyPatch(typeof(SaveManager), "MoveDirectoriesToNewVersion")]
internal static class PreventMigration
{
    private static bool Prefix() => !CoopSaves.Active && !CoopSavePaths.Isolated;
}

[HarmonyPatch]
internal static class PreventGuestWrites
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (string name in new[] { "saveProfilesFile", "savePlayer", "deleteSave", "deleteSaves", "Save", "saveStatic", "saveGameProfiles" })
            yield return AccessTools.Method(typeof(SaveManager), name) ?? throw new MissingMethodException(name);
    }

    private static bool Prefix(SaveManager __instance) => !CoopSaves.Active || CoopSaves.IsHostProfile(__instance);
}
