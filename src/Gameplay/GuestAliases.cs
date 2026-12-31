// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using DarkwoodTogether;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

// Resolve once at admission. All later systems must use the same existing
// profile key, including character growth, private containers and hotbar.
internal static class GuestAliases
{
    private const int Version = 0x314C5744; // DWL1
    private const int Limit = 4096;
    private static string Steam(ulong id) => "steam-" + id.ToString(CultureInfo.InvariantCulture);
    private static string Lan(Guid id) => "lan-" + id.ToString("N");

    // Retain guest.id on an existing installation. A second account using the
    // same Windows login must not present the first player's local identity.
    internal static string LocalDevice(ulong steam)
    {
        string root = CoopSavePaths.Root;
        string devices = Path.Combine(root, "Players", "LocalDevices");
        string primary = Path.Combine(devices, "primary");
        CoopSavePaths.Validate(primary);
        if (steam != 0)
        {
            string tag = SupplyBook.Account(Steam(steam));
            if (!File.Exists(primary))
            {
                Directory.CreateDirectory(devices);
                using var output = new FileStream(primary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var bytes = Encoding.ASCII.GetBytes(tag);
                output.Write(bytes, 0, bytes.Length);
                output.Flush(true);
            }
            if (new FileInfo(primary).Length != 32) throw new InvalidDataException("Unreadable device owner.");
            if (File.ReadAllText(primary) != tag) return CoopSavePaths.Identity(devices, tag + ".id");
        }
        else if (Directory.Exists(devices) && Directory.GetFiles(devices, "*.id").Length != 0)
        {
            // With multiple accounts and no active Steam user, do not grant
            // access to one of their inventories by guessing the last login.
            return CoopSavePaths.Identity(devices, "offline.id");
        }
        return CoopSavePaths.Identity(root, "guest.id");
    }

    private static bool Exists(string path)
    {
        CoopSavePaths.Validate(path);
        return File.Exists(path);
    }

    private static bool HasProgress(string players, string world, string key)
    {
        string account = SupplyBook.Account(key);
        string profile = Path.Combine(players, account.Substring(0,16) + ".profile");
        if (Exists(profile) || Exists(profile + ".bak") || Exists(profile + ".tmp")) return true;
        foreach (var store in new[] { "Characters", "PrivateLoot" })
        {
            string path = Path.Combine(CoopSavePaths.Root, store, SupplyBook.Account(world), account + ".dat");
            if (Exists(path) || Exists(path + ".bak") || Exists(path + ".new")) return true;
        }
        return false;
    }

    internal static string Resolve(string world, bool nightmare, Guid device, ulong verifiedSteam)
    {
        if (!Guid.TryParseExact(world, "N", out var worldGuid) || worldGuid == Guid.Empty || device == Guid.Empty)
            throw new InvalidDataException("Missing co-op identity.");
        string players = Path.Combine(CoopSavePaths.Root, "Players");
        if (nightmare) players = Path.Combine(players, "RN-1.1g");
        players = Path.Combine(players, SupplyBook.Account("world-" + world).Substring(0,16));
        string path = Path.Combine(players, "connections.dat");
        var owners = new Dictionary<Guid, ulong>();
        var profiles = new Dictionary<ulong, Guid>(); // empty = Steam, otherwise the original LAN identity
        if (Exists(path))
        {
            using var reader = new BinaryReader(File.OpenRead(path));
            if (reader.ReadInt32() != Version || new Guid(reader.ReadBytes(16)) != worldGuid)
                throw new InvalidDataException("Guest connections belong to a different world.");
            int count = reader.ReadInt32();
            if (count < 1 || count > Limit || reader.BaseStream.Length != 24 + count * 40)
                throw new InvalidDataException("Incomplete guest connections.");
            for (int n = 0; n < count; n++)
            {
                var local = new Guid(reader.ReadBytes(16));
                ulong account = reader.ReadUInt64();
                var original = new Guid(reader.ReadBytes(16));
                if (local == Guid.Empty || account == 0 || owners.ContainsKey(local) ||
                    profiles.TryGetValue(account, out var previous) && previous != original)
                    throw new InvalidDataException("Conflicting guest connections.");
                owners.Add(local, account);
                profiles[account] = original;
            }
            foreach (var pair in profiles)
                if (pair.Value != Guid.Empty && (!owners.TryGetValue(pair.Value, out var owner) || owner != pair.Key))
                    throw new InvalidDataException("Invalid guest profile owner.");
        }
        else if (Exists(path + ".bak") || Exists(path + ".new"))
            throw new InvalidDataException("Guest connections require recovery.");

        if (owners.TryGetValue(device, out var known))
        {
            if (verifiedSteam != 0 && known != verifiedSteam) return "";
            return profiles[known] == Guid.Empty ? Steam(known) : Lan(profiles[known]);
        }
        if (verifiedSteam == 0) return Lan(device);
        if (owners.Count == Limit) throw new InvalidDataException("Too many guest connections.");
        if (!profiles.TryGetValue(verifiedSteam, out var originalLan))
        {
            // For two old profiles keep the authenticated Steam branch intact.
            // Never copy, add or delete either inventory. A LAN-only world
            // continues using its old LAN record even on a different Steam PC.
            originalLan = !HasProgress(players, world, Steam(verifiedSteam)) && HasProgress(players, world, Lan(device))
                ? device : Guid.Empty;
            profiles.Add(verifiedSteam, originalLan);
        }
        owners.Add(device, verifiedSteam);
        string staging = path + ".new";
        CoopSavePaths.Validate(staging);
        Directory.CreateDirectory(players);
        using (var file = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new BinaryWriter(file))
        {
            writer.Write(Version);
            writer.Write(worldGuid.ToByteArray());
            writer.Write(owners.Count);
            foreach (var pair in owners)
            {
                writer.Write(pair.Key.ToByteArray());
                writer.Write(pair.Value);
                writer.Write(profiles[pair.Value].ToByteArray());
            }
            writer.Flush();
            file.Flush(true);
        }
        CoopSavePaths.Commit(staging, path);
        return originalLan == Guid.Empty ? Steam(verifiedSteam) : Lan(originalLan);
    }
}
