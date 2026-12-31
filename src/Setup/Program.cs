// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;
using static DarkwoodTogether.Setup.SetupText;

[assembly: AssemblyTitle("Darkwood Together Setup")]
[assembly: AssemblyProduct("Darkwood Together")]
[assembly: AssemblyCompany("CourierYoung")]
[assembly: AssemblyCopyright("Copyright 2026 CourierYoung")]

namespace DarkwoodTogether.Setup
{
    internal static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            try
            {
                if (args.Length == 1 && args[0] == "--detect")
                {
                    string[] matches = Paths.Discover();
                    foreach (var path in matches) Console.WriteLine(path);
                    return matches.Length == 1 ? 0 : 2;
                }
                if (args.Length == 2 && args[0] == "--verify")
                {
                    var check = new Installer(args[1], (p, s) => Console.WriteLine(s));
                    check.Inspect(true);
                    return 0;
                }
                if (args.Length != 0 && (args.Length != 2 || args[0] != "--folder")) return 2;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var view = new SetupWindow(args.Length == 2 ? args[1] : null))
                {
                    Application.Run(view);
                    return view.Completed ? 0 : 2;
                }
            }
            catch (Exception ex)
            {
                if (args.Length == 0) MessageBox.Show(ex.Message, "Darkwood Together", MessageBoxButtons.OK, MessageBoxIcon.Error);
                else Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }
    }

    internal sealed class SetupWindow : Form
    {
        static readonly string Release = typeof(Program).Assembly.GetName().Version.ToString(3);
        string installedRoot;
        bool retryDirect;
        static readonly Color Paper = Color.FromArgb(237, 235, 215);
        static readonly Color Bark = Color.FromArgb(29, 35, 30);
        static readonly Color Moss = Color.FromArgb(192, 212, 139);
        static readonly Color Ash = Color.FromArgb(191, 199, 183);
        static readonly Color Amber = Color.FromArgb(244, 193, 123);
        readonly ComboBox folder = new ComboBox();
        readonly Button browse, install, close, about;
        readonly Label message, detail;
        readonly ProgressBar meter = new ProgressBar();
        bool busy;
        internal bool Completed { get; private set; }

        Label Caption(string text, int x, int y, int w, int h, float size, Color color, bool bold = false)
        {
            var control = new Label {
                Text = text, Location = new Point(x, y), Size = new Size(w, h),
                ForeColor = color, Font = new Font(FontName, size, bold ? FontStyle.Bold : FontStyle.Regular),
                UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft
            };
            Controls.Add(control); return control;
        }

        Button MakeButton(string text, int x, int y, int width, int height, bool primary)
        {
            var b = new Button {
                Text = text, Size = new Size(width, height), Location = new Point(x, y),
                ForeColor = primary ? Bark : Paper, BackColor = primary ? Moss : Color.FromArgb(49, 57, 49),
                FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand, Font = new Font(FontName, 10f, FontStyle.Bold),
                UseVisualStyleBackColor = false
            };
            b.FlatAppearance.BorderSize = 0;
            Controls.Add(b); return b;
        }

        internal SetupWindow(string supplied)
        {
            SuspendLayout();
            Text = "Darkwood Together " + Release + " | " + T("Setup");
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            BackColor = Bark;
            Font = new Font(FontName, 10f);
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(680, 454);
            Caption("WINDOWS   /   STEAM   ·   DARKWOOD   1.4.2", 32, 17, 420, 23, 9f, Moss, true);
            Caption(T("SETUP") + "   /   " + Release, 456, 17, 191, 23, 9f, Moss, true).TextAlign = ContentAlignment.MiddleRight;
            Caption("Darkwood Together", 29, 43, 617, 55, 26f, Paper, true);
            Caption(T("Includes BepInEx. Everyone in the room needs this same version of the mod."), 32, 100, 616, 30, 10f, Ash);
            Caption(T("Game folder"), 32, 148, 616, 25, 10f, Paper, true);
            folder.Location = new Point(35, 181);
            folder.Size = new Size(499, 33);
            folder.Font = new Font(FontName, 11f);
            folder.DropDownStyle = ComboBoxStyle.DropDown;
            folder.DropDownWidth = 600;
            folder.AccessibleName = T("Game folder");
            Controls.Add(folder);
            browse = MakeButton(T("Browse..."), 546, 178, 99, 34, false);
            message = Caption("", 32, 217, 617, 46, 9.8f, Moss);
            meter.Location = new Point(35, 269);
            meter.Size = new Size(610, 8);
            meter.Style = ProgressBarStyle.Continuous;
            Controls.Add(meter);
            Caption(T("Before you play"), 32, 296, 617, 24, 10f, Amber, true);
            detail = Caption(T("Your microphone stays on while you play with others. Leave the room to stop sharing audio. Setup leaves your saves untouched."), 32, 323, 615, 48, 10f, Ash);
            about = MakeButton(T("About"), 35, 390, 90, 40, false);
            about.Click += (s, e) => ShowCredits();
            close = MakeButton(T("Cancel"), 320, 390, 106, 40, false);
            install = MakeButton(T("Install and verify"), 438, 390, 207, 40, true);
            CancelButton = close;
            AcceptButton = install;
            browse.Click += (s, e) => {
                using (var dlg = new FolderBrowserDialog { Description = T("Choose the Steam folder containing Darkwood.exe."), ShowNewFolderButton = false })
                {
                    if (Directory.Exists(folder.Text)) dlg.SelectedPath = folder.Text;
                    if (dlg.ShowDialog(this) == DialogResult.OK) folder.Text = dlg.SelectedPath;
                }
            };
            close.Click += (s, e) => Close();
            FormClosing += (s, e) => { if (busy) e.Cancel = true; };
            install.Click += async (s, e) => {
                if (busy || !install.Enabled) return;
                if (Completed) await LaunchGame();
                else await RunInstall();
            };
            folder.TextChanged += (s, e) => {
                if (busy || Completed) return;
                meter.Value = 0;
                install.Enabled = !string.IsNullOrWhiteSpace(folder.Text);
                message.Text = T("Choose the folder containing Darkwood.exe.");
                message.ForeColor = Ash;
            };
            Shown += async (s, e) => {
                if (supplied != null) { folder.Text = supplied; message.Text = T("Using the selected game folder."); SetBusy(false); return; }
                SetBusy(true); message.Text = T("Looking for Darkwood in your Steam libraries...");
                try
                {
                    var matches = await Task.Run(() => Paths.Discover());
                    folder.Items.AddRange(matches);
                    if (matches.Length == 1) { folder.SelectedIndex = 0; message.Text = T("Found Darkwood in your Steam library."); }
                    else if (matches.Length > 1) message.Text = T("Found several copies. Select the one you play.");
                    else message.Text = T("No Steam installation found. Choose the folder containing Darkwood.exe.");
                }
                catch (Exception) { message.Text = T("Could not read the Steam libraries. Choose the game folder manually."); }
                finally { SetBusy(false); }
            };
            ResumeLayout(true);
        }

        void ShowCredits()
        {
            using (var page = new Form {
                Text = T("About Darkwood Together {0}", Release), StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(695, 470), MinimumSize = new Size(440, 310),
                AutoScaleMode = AutoScaleMode.Dpi, BackColor = Bark, ForeColor = Paper,
                ShowInTaskbar = false, Padding = new Padding(18)
            })
            using (var stream = typeof(Program).Assembly.GetManifestResourceStream("Credits"))
            using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8))
            {
                var text = new TextBox {
                    Multiline = true, ScrollBars = ScrollBars.Vertical, WordWrap = true,
                    ReadOnly = true, BorderStyle = BorderStyle.None, Dock = DockStyle.Fill,
                    BackColor = Bark, ForeColor = Paper, Font = Font,
                    Text = reader.ReadToEnd().Replace("\r\n", "\n").Replace("\n", Environment.NewLine)
                };
                var done = new Button {
                    Text = T("Close"), DialogResult = DialogResult.OK, Dock = DockStyle.Bottom, Height = 36,
                    BackColor = Moss, ForeColor = Bark, FlatStyle = FlatStyle.Flat, Font = Font
                };
                page.Controls.Add(text);
                page.Controls.Add(done);
                page.AcceptButton = page.CancelButton = done;
                page.Shown += (s, e) => { text.Select(0, 0); text.ScrollToCaret(); done.Focus(); };
                page.ShowDialog(this);
            }
        }

        void SetBusy(bool state)
        {
            busy = state;
            install.Enabled = !state && (Completed || !string.IsNullOrWhiteSpace(folder.Text));
            browse.Enabled = folder.Enabled = !state && !Completed;
            about.Enabled = close.Enabled = !state;
            UseWaitCursor = state;
        }

        void Progress(int percent, string text)
        {
            if (InvokeRequired) { Invoke(new Action<int, string>(Progress), percent, text); return; }
            meter.Value = percent; message.Text = text; message.ForeColor = Moss;
        }

        // Only an explicit click after verification may start the selected game.
        async Task LaunchGame()
        {
            install.Enabled = false;
            close.Focus();
            Progress(100, T("Checking the installed game..."));
            try
            {
                string exe = Paths.Child(installedRoot, Paths.GameExe);
                bool steam = await Task.Run(() => {
                    Paths.CheckGame(installedRoot);
                    return !retryDirect && Paths.IsSteamCopy(installedRoot);
                });
                if (IsDisposed || Disposing) return;
                if (!Paths.IsRunning(exe))
                {
                    Paths.CheckStopped();
                    Progress(100, steam ? T("Starting Darkwood through Steam...") : T("Starting Darkwood..."));
                    using (Process.Start(steam
                        ? new ProcessStartInfo(Paths.SteamLaunch) { UseShellExecute = true }
                        : new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = installedRoot })) { }
                }
                // A successful Steam URL dispatch alone says nothing about the game.
                int seen = 0;
                for (int i = 0; i < 60; i++)
                {
                    await Task.Delay(300);
                    if (IsDisposed || Disposing) return;
                    seen = Paths.IsRunning(exe) ? seen + 1 : 0;
                    if (seen >= 4) { Close(); return; }
                }
                message.Text = T("Game launch not detected. Check Steam. If Darkwood is still closed, try launching it directly.");
            }
            catch (Exception ex)
            {
                if (IsDisposed || Disposing) return;
                message.Text = T("Could not confirm the game launch. {0}", ex.Message);
            }
            message.ForeColor = Amber;
            retryDirect = true;
            install.Text = T("Launch directly");
            install.Enabled = true;
        }

        async Task RunInstall()
        {
            SetBusy(true);
            try
            {
                var job = new Installer(folder.Text, Progress);
                await Task.Run(() => job.Inspect(false));
                if (job.Upgrades > 0)
                {
                    var note = job.HasLegacy ? T("Old co-op or 3D plugins will be backed up and disabled.") :
                        T("Your previous Darkwood Together files will be backed up.");
                    if (MessageBox.Show(this, note + "\n" + T("Other mods and saves will stay in place.\n\nContinue?"),
                        T("Upgrade Darkwood Together"), MessageBoxButtons.OKCancel, MessageBoxIcon.Information,
                        MessageBoxDefaultButton.Button2) != DialogResult.OK)
                    { Progress(0, T("Installation cancelled. No files were changed.")); return; }
                }
                await Task.Run(() => job.Install());
                installedRoot = job.Root;
                Completed = true;
                Progress(100, T("Installed and verified all {0} files. You can launch Darkwood now.", job.Count));
                install.Text = T("Launch game");
                close.Text = T("Finish");
                AcceptButton = CancelButton = close;
                if (job.BackupDirectory != null)
                    MessageBox.Show(this, T("The previous files are backed up in:\n{0}", job.BackupDirectory),
                        T("Upgrade complete"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                message.Text = T("Setup could not finish. Check the folder and try again.");
                message.ForeColor = Amber; meter.Value = 0;
                MessageBox.Show(this, ex.Message, "Darkwood Together | " + T("Setup"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { SetBusy(false); (Completed ? close : install).Focus(); }
        }
    }
}
