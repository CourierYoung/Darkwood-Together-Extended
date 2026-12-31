// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using static DarkwoodTogether.Setup.SetupText;

namespace DarkwoodTogether.Setup
{
    internal sealed class Installer
    {
        internal const string Plugin = @"BepInEx\plugins\DarkwoodTogether.dll";
        static readonly Dictionary<string, string> Previous = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { @"BepInEx\plugins\DarkwoodCoop.dll", "D931C07558DB1B87C832ED5DAFE8342EBA76AB72ABF878DF1446018384C7D8AE" },
            { @"BepInEx\plugins\DarkwoodFPS.dll", "E6A0A5631B6ECBF3D7A337C10E7D16312EC744AE0C550A05F775C1ABDCC7DD2C" },
            { @"BepInEx\plugins\Darkwood.PixelArms.dll", "F4814ECC5FEBE7A793DE0916C67EE6E58B1D5C527291218CF78E9B4C7D102C8D" }
        };
        static readonly HashSet<string> IncompatibleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "DarkwoodCoop.dll", "DarkwoodFPS.dll", "Darkwood.PixelArms.dll", "DarkwoodTogether.dll",
            "DarkwoodMultiplayerFramework.DarkwoodAdapter.dll", "DarkwoodMP.dll"
        };

        sealed class Change
        {
            internal string Name, Destination, Before, After, Backup, Staged;
            internal bool Applied;
        }

        readonly string root;
        readonly Action<int, string> report;
        readonly Dictionary<string, string> hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly List<Change> changes = new List<Change>();
        readonly List<string> created = new List<string>();
        string transaction;
        bool preserve;

        internal Installer(string directory, Action<int, string> status)
        {
            root = Paths.Canonical(directory);
            report = status;
        }

        internal string Root => root;
        internal int Count => hashes.Count;
        internal int Upgrades => changes.Count(c => c.Before != null);
        internal bool HasLegacy => changes.Any(c => c.After == null);
        internal string BackupDirectory => preserve ? transaction : null;

        static Stream Resource(string name) => typeof(Installer).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException(T("Missing installer resource: {0}", name));

        static string Current(string file) => File.Exists(file) ? Paths.Digest(file) : null;

        static void CheckOtherMods(string folder, string root)
        {
            if (!Directory.Exists(folder)) return;
            Paths.CheckDirectory(folder);
            foreach (var file in Directory.EnumerateFiles(folder, "*.dll"))
            {
                if (!IncompatibleNames.Contains(Path.GetFileName(file))) continue;
                string name = file.Substring(root.Length + 1);
                if (Previous.ContainsKey(name) || string.Equals(name, Plugin, StringComparison.OrdinalIgnoreCase)) continue;
                throw new IOException(T("Another multiplayer or 3D plugin is active. Move it out of BepInEx/plugins first:\n{0}", file));
            }
            foreach (var child in Directory.EnumerateDirectories(folder)) CheckOtherMods(child, root);
        }

        void ReadManifest()
        {
            using (var reader = new StreamReader(Resource("Files.sha256"), new UTF8Encoding(false, true)))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    if (line.Length < 67 || line[64] != ' ' || line[65] != ' ' ||
                        !line.Substring(0, 64).All(Uri.IsHexDigit)) throw new InvalidDataException(T("Invalid file list."));
                    string name = line.Substring(66).Replace('/', '\\');
                    if (!(name == "winhttp.dll" || name == "doorstop_config.ini" || name == Plugin ||
                          (name.StartsWith(@"BepInEx\core\", StringComparison.Ordinal) && name.EndsWith(".dll", StringComparison.Ordinal))))
                        throw new InvalidDataException(T("Unexpected installer file: {0}", name));
                    Paths.Child(root, name);
                    hashes.Add(name, line.Substring(0, 64).ToUpperInvariant());
                }
            }
            foreach (string required in new[] { "winhttp.dll", "doorstop_config.ini", @"BepInEx\core\BepInEx.dll",
                        @"BepInEx\core\BepInEx.Preloader.dll", Plugin })
                if (!hashes.ContainsKey(required)) throw new InvalidDataException(T("Missing {0}", required));
        }

        void Plan(string name, string expected)
        {
            string path = Paths.Child(root, name);
            string before = Current(path);
            if (before == expected) return;
            if (before != null)
            {
                if (expected == null)
                {
                    if (before != Previous[name]) throw new IOException(
                        T("Found a different version of {0}. Move it outside BepInEx/plugins before installing.", name));
                }
                else if (name != Plugin &&
                    !(name == "doorstop_config.ini" && before == "F14935E62B25FB050799A3F4F5793DEA7FF7E9C1160B27B8F5A441B7ACDC385E"))
                    throw new IOException(
                    T("An existing loader file differs from this release. Setup will not overwrite it.\n{0}\nUse a clean Steam installation or restore the matching BepInEx files.", path));
            }
            changes.Add(new Change { Name = name, Destination = path, Before = before, After = expected });
        }

        internal void Inspect(bool verifyOnly)
        {
            report(4, T("Checking the game version..."));
            Paths.CheckGame(root);
            if (!verifyOnly) Paths.CheckStopped();
            var state = Path.Combine(root, ".DarkwoodTogether");
            Paths.CheckDirectory(state);
            if (Directory.Exists(state))
                foreach (var d in Directory.EnumerateDirectories(state, "backup-*"))
                    if (File.Exists(Path.Combine(d, "pending.txt"))) throw new IOException(
                        T("An earlier installation was interrupted. Check the recovery files before continuing:\n{0}", d));
            report(10, T("Checking existing mods..."));
            CheckOtherMods(Path.Combine(root, @"BepInEx\plugins"), root);
            ReadManifest();
            // Empty plan: hash every packaged entry in memory before checking
            // the actual game directory. No staged files in verification mode.
            if (verifyOnly) { Unpack(); Verify(); return; }
            foreach (var item in Previous) Plan(item.Key, null);
            // Activate the loader only after the plugin and its dependencies are in place.
            foreach (var item in hashes.OrderBy(x => x.Key == "winhttp.dll" ? 1 : 0))
                Plan(item.Key, item.Value);
        }

        void EnsureFolder(string dir)
        {
            if (Directory.Exists(dir)) { Paths.CheckDirectory(dir); return; }
            var parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent) || !dir.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                throw new IOException(T("Invalid installation folder."));
            EnsureFolder(parent);
            Directory.CreateDirectory(dir);
            Paths.CheckDirectory(dir);
            created.Add(dir);
        }

        void Unpack()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var zip = new ZipArchive(Resource("Payload.zip"), ZipArchiveMode.Read))
            {
                foreach (var entry in zip.Entries)
                {
                    string name = entry.FullName.Replace('/', '\\');
                    if (!hashes.TryGetValue(name, out string expected) || !names.Add(name))
                        throw new InvalidDataException(T("Bad package entry: {0}", name));
                    string digest;
                    var change = changes.FirstOrDefault(c => c.Name == name);
                    using (var source = entry.Open())
                    {
                        if (change == null) digest = Paths.Digest(source);
                        else
                        {
                            using (var dest = new FileStream(change.Staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            { source.CopyTo(dest); dest.Flush(true); }
                            digest = Paths.Digest(change.Staged);
                        }
                    }
                    if (digest != expected) throw new InvalidDataException(T("The installer is damaged. Download a fresh copy.\n{0}", name));
                    report(12 + 24 * names.Count / hashes.Count, T("Checking package files..."));
                }
            }
            if (names.Count != hashes.Count) throw new InvalidDataException(T("The installation package is incomplete."));
        }

        void Verify()
        {
            int done = 0;
            foreach (var pair in hashes)
            {
                if (Current(Paths.Child(root, pair.Key)) != pair.Value)
                    throw new IOException(T("Verification failed for {0}. The file is missing or has changed.", pair.Key));
                report(70 + 29 * ++done / hashes.Count, T("Verifying {0}...", Path.GetFileName(pair.Key)));
            }
            foreach (var key in Previous.Keys)
                if (File.Exists(Paths.Child(root, key))) throw new IOException(T("An old plugin is still active: {0}", key));
            report(100, T("All {0} files verified.", hashes.Count));
        }

        void Prepare()
        {
            transaction = Path.Combine(root, ".DarkwoodTogether", "backup-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
            EnsureFolder(transaction);
            var journal = new List<string> { "Original SHA-256 | backup | game-relative file" };
            for (int i = 0; i < changes.Count; i++)
            {
                var c = changes[i];
                c.Backup = Path.Combine(transaction, i + ".previous");
                c.Staged = Path.Combine(transaction, i + ".staged");
                journal.Add((c.Before ?? "previously absent") + " | " + (c.Before == null ? "-" : Path.GetFileName(c.Backup)) + " | " + c.Name);
            }
            Unpack();
            File.WriteAllLines(Path.Combine(transaction, "pending.txt"), journal, new UTF8Encoding(false));
        }

        List<string> Restore()
        {
            var errors = new List<string>();
            foreach (var c in changes.AsEnumerable().Reverse().Where(x => x.Applied))
            {
                try
                {
                    string dest = Paths.Child(root, c.Name);
                    if (Current(dest) != c.After) throw new IOException(T("File changed outside setup."));
                    if (c.Before != null && Current(c.Backup) != c.Before) throw new IOException(T("Backup differs."));
                    if (c.Before == null) File.Delete(dest);
                    else if (c.After == null) File.Move(c.Backup, dest);
                    else File.Replace(c.Backup, dest, null);
                    if (Current(dest) != c.Before) throw new IOException(T("Restored file did not verify."));
                }
                catch (Exception ex) { errors.Add(c.Name + " — " + ex.Message); }
            }
            return errors;
        }

        void Cleanup()
        {
            foreach (var c in changes)
                if (c.Staged != null && File.Exists(c.Staged)) try { File.Delete(c.Staged); } catch (IOException) { }
            if (!preserve && transaction != null)
            {
                string pending = Path.Combine(transaction, "pending.txt");
                if (File.Exists(pending)) File.Delete(pending);
            }
            foreach (var d in created.AsEnumerable().Reverse())
                if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d, false);
        }

        internal void Install()
        {
            Paths.CheckStopped();
            if (changes.Count == 0) { Unpack(); Verify(); return; }
            try
            {
                Prepare();
                Paths.CheckStopped();
                int n = 0;
                foreach (var c in changes)
                {
                    if (Paths.Child(root, c.Name) != c.Destination || Current(c.Destination) != c.Before)
                        throw new IOException(T("A file changed while setup was running: {0}", c.Name));
                    EnsureFolder(Path.GetDirectoryName(c.Destination));
                    if (c.After == null) File.Move(c.Destination, c.Backup);
                    else if (c.Before == null) File.Move(c.Staged, c.Destination);
                    else File.Replace(c.Staged, c.Destination, c.Backup);
                    c.Applied = true;
                    if (c.Before != null && Current(c.Backup) != c.Before) throw new IOException(T("Could not verify the backup: {0}", c.Name));
                    report(36 + 34 * ++n / changes.Count, T("Installing {0}...", Path.GetFileName(c.Destination)));
                }
                Verify();
                if (Upgrades != 0)
                {
                    File.Move(Path.Combine(transaction, "pending.txt"), Path.Combine(transaction, "restore.txt"));
                    preserve = true;
                }
            }
            catch (Exception failure)
            {
                var errors = Restore();
                if (errors.Count > 0)
                {
                    preserve = true;
                    throw new IOException(failure.Message + "\n" + T("Recovery is incomplete. Keep this folder:\n{0}", transaction) +
                        "\n" + string.Join("\n", errors), failure);
                }
                throw new IOException(failure.Message + "\n" + T("No changes were kept."), failure);
            }
            finally
            {
                try { Cleanup(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
