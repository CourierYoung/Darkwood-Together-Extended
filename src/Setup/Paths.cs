// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using static DarkwoodTogether.Setup.SetupText;

namespace DarkwoodTogether.Setup
{
    internal static class Paths
    {
        internal const string GameExe = "Darkwood.exe";
        internal const string Managed = @"Darkwood_Data\Managed\";
        const string SteamApp = "274520";
        internal const string SteamLaunch = "steam://rungameid/" + SteamApp;
        static readonly Regex Vdf = new Regex(@"""(?<key>[^""]+)""\s*""(?<value>(?:\\.|[^""\\])*)""", RegexOptions.CultureInvariant);

        internal static string Digest(Stream input)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
        }

        internal static string Digest(string path)
        {
            using (var input = File.OpenRead(path)) return Digest(input);
        }

        static string Reg(RegistryKey hive, string key, string name)
        {
            try { using (var k = hive.OpenSubKey(key, false)) return k?.GetValue(name) as string; }
            catch (Exception) { return null; }
        }

        static IEnumerable<KeyValuePair<string, string>> Fields(string path)
        {
            string text;
            try
            {
                var f = new FileInfo(path);
                if (!f.Exists || f.Length > 4 * 1024 * 1024) yield break;
                text = File.ReadAllText(path);
            }
            catch (Exception) { yield break; }
            foreach (Match m in Vdf.Matches(text))
                yield return new KeyValuePair<string, string>(m.Groups["key"].Value,
                    m.Groups["value"].Value.Replace(@"\\", @"\").Replace("\\\"", "\""));
        }

        static bool Equal(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        internal static string Canonical(string path)
        {
            string value = (path ?? "").Trim().Trim('"').Replace('/', '\\');
            if (value.Length < 3 || !char.IsLetter(value[0]) || value[1] != ':' || value[2] != '\\' ||
                value.IndexOf(':', 2) >= 0) throw new IOException(T("Select a local folder containing Darkwood.exe."));
            var full = Path.GetFullPath(value);
            if (Equal(Path.GetFileName(full), GameExe) && File.Exists(full)) full = Path.GetDirectoryName(full);
            if (full.Length <= 3) throw new IOException(T("Select the game folder, not a drive root."));
            return full.TrimEnd('\\');
        }

        static void AddDirectory(HashSet<string> dirs, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try { string d = Canonical(path); if (Directory.Exists(d)) dirs.Add(d); }
            catch (Exception) { }
        }

        internal static string[] Discover()
        {
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var games = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddDirectory(roots, Reg(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"));
            AddDirectory(roots, Reg(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"));
            AddDirectory(roots, Reg(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath"));
            AddDirectory(roots, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"));
            foreach (var key in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App ",
                                        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Steam App " })
                AddDirectory(games, Reg(Registry.LocalMachine, key + SteamApp, "InstallLocation"));
            foreach (string root in roots)
            {
                libraries.Add(root);
                foreach (var path in new[] { @"steamapps\libraryfolders.vdf", @"config\libraryfolders.vdf" })
                    foreach (var pair in Fields(Path.Combine(root, path)))
                        if (Equal(pair.Key, "path") || int.TryParse(pair.Key, out _))
                            AddDirectory(libraries, pair.Value);
            }
            foreach (string library in libraries)
            {
                var steamApps = Path.Combine(library, "steamapps");
                var fields = Fields(Path.Combine(steamApps, "appmanifest_" + SteamApp + ".acf")).ToArray();
                if (!fields.Any(x => Equal(x.Key, "appid") && x.Value == SteamApp)) continue;
                string folder = fields.FirstOrDefault(x => Equal(x.Key, "installdir")).Value;
                if (string.IsNullOrWhiteSpace(folder) || folder == "." || folder == ".." ||
                    folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
                AddDirectory(games, Path.Combine(steamApps, "common", folder));
            }
            return games.Where(d => File.Exists(Path.Combine(d, GameExe)) &&
                File.Exists(Path.Combine(d, Managed, "Assembly-CSharp.dll"))).OrderBy(x => x).ToArray();
        }

        internal static void CheckDirectory(string path)
        {
            for (var d = new DirectoryInfo(path); d != null; d = d.Parent)
                if (d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException(T("Please use the physical game folder. This path redirects to another location: {0}", d.FullName));
        }

        internal static string Child(string root, string relative)
        {
            string full = Path.GetFullPath(Path.Combine(root, relative));
            if (!full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) ||
                relative.IndexOf(':') >= 0 || relative.Contains("..") || Path.IsPathRooted(relative))
                throw new IOException(T("Unexpected package path: {0}", relative));
            CheckDirectory(Path.GetDirectoryName(full));
            FileAttributes attr;
            try { attr = File.GetAttributes(full); }
            catch (FileNotFoundException) { return full; }
            catch (DirectoryNotFoundException) { return full; }
            if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException(T("Expected a regular file: {0}", full));
            return full;
        }

        // Never start Steam or the game during setup. The shipping game files stay read-only.
        internal static void CheckGame(string root)
        {
            CheckDirectory(root);
            if (!File.Exists(Child(root, GameExe)) || !File.Exists(Child(root, "UnityPlayer.dll")) ||
                !File.Exists(Child(root, Managed + "com.rlabrecque.steamworks.net.dll")) ||
                !File.Exists(Child(root, Managed + "Assembly-CSharp.dll")))
                throw new IOException(T("Choose the Steam game folder containing Darkwood.exe and Darkwood_Data."));
            if (Digest(Child(root, Managed + "Assembly-CSharp.dll")) !=
                "A5AF1FEFBFB8D8EF1AAE96DB82742189DE130B948F945BEBE6B22AB2D4B9890C" ||
                Digest(Child(root, Managed + "com.rlabrecque.steamworks.net.dll")) !=
                "F85E0C0FC37C0D4919E16243A04057E0EBB791539D37B9B23D2DEADD80C8A618")
                throw new IOException(T("This release supports Darkwood 1.4.2 for Windows (Steam). The selected game files do not match."));
            using (var binary = new BinaryReader(File.OpenRead(Child(root, GameExe))))
            {
                binary.BaseStream.Position = 0x3c;
                binary.BaseStream.Position = binary.ReadInt32();
                if (binary.ReadUInt32() != 0x4550 || binary.ReadUInt16() != 0x8664)
                    throw new IOException(T("Darkwood.exe must be the 64-bit Windows game."));
            }
        }

        internal static bool IsSteamCopy(string root)
        {
            var games = Discover();
            return games.Length == 1 && Equal(games[0], root);
        }

        internal static bool IsRunning(string exe)
        {
            var games = Process.GetProcessesByName("Darkwood");
            try
            {
                foreach (var game in games)
                {
                    try { if (!game.HasExited && Equal(game.MainModule.FileName, exe)) return true; }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                }
                return false;
            }
            finally { foreach (var game in games) game.Dispose(); }
        }

        internal static void CheckStopped()
        {
            var games = Process.GetProcessesByName("Darkwood");
            foreach (var process in games) process.Dispose();
            if (games.Length != 0) throw new IOException(T("Darkwood is already running. Close it before trying again."));
        }
    }
}
