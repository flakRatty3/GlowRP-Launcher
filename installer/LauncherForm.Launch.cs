using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FO4Relay
{
    partial class LauncherForm
    {
        void ConfirmAndStartUninstall()
        {
            var result = MessageBox.Show(
#if OWNER_TEST
                "This will remove FO4Relay, FO4RPChar, MasterRPmap, FO4RelayLoader, and all associated files from your Fallout 4 install.\n\n" +
                "Save games and your Fallout 4 base game files are NOT affected.\n\n" +
#else
                "Remove Glow RP from the managed folder and clean up previous installs in Fallout 4?\n\nLegacy files will be moved to a backup beside Fallout 4. Saves are kept. Steam may need to restore the original videos.\n\n" +
#endif
                "Continue?",
                "Confirm Uninstall",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            if (result != DialogResult.Yes) return;
            StartUninstall();
        }

        void StartUninstall()
        {
            string gamePath = txtPath.Text;
            if (string.IsNullOrEmpty(gamePath) ||
                !File.Exists(Path.Combine(gamePath, "Fallout4.exe")))
            {
                SetState(LauncherState.Error, "No valid Fallout 4 path.");
                return;
            }
            btnPlay.Enabled = false;
            btnInstall.Enabled = false;
            btnChange.Enabled = false;
            btnUninstall.Enabled = false;
            SetProgressValue(0);
            SetState(LauncherState.Installing, "Removing FO4Relay files...");
            uninstallWorker.RunWorkerAsync(gamePath);
        }

        void UninstallWorker_DoWork(object sender, DoWorkEventArgs e)
        {
#if !OWNER_TEST
            e.Result = CleanGame.Uninstall((string)e.Argument, (pct, label) => uninstallWorker.ReportProgress(pct, label));
#else
            string gamePath = (string)e.Argument;
            int total = ExpectedFiles.Length + 2;  // +2 for INIs
            int done = 0;
            int deleted = 0;
            int skipped = 0;
            var errors = new List<string>();

            foreach (var f in ExpectedFiles)
            {
                string full = Path.Combine(gamePath, f);
                try
                {
                    if (File.Exists(full)) { File.Delete(full); deleted++; }
                    else skipped++;
                }
                catch (Exception ex) { errors.Add(string.Format("{0}: {1}", f, ex.Message)); }
                done++;
                uninstallWorker.ReportProgress(done * 90 / total, f);
            }

            // INI files
            foreach (var ini in new[] { @"Data\F4SE\Plugins\FO4Relay.ini",
                                         @"Data\F4SE\Plugins\FO4RPChar.ini" })
            {
                string full = Path.Combine(gamePath, ini);
                try
                {
                    if (File.Exists(full)) { File.Delete(full); deleted++; }
                    else skipped++;
                }
                catch (Exception ex) { errors.Add(string.Format("{0}: {1}", ini, ex.Message)); }
                done++;
                uninstallWorker.ReportProgress(done * 90 / total, ini);
            }

            // Clean plugins.txt
            uninstallWorker.ReportProgress(95, "Cleaning plugins.txt");
            string appData = Path.Combine(
                LocalTest.Folder(Environment.SpecialFolder.LocalApplicationData),
                "Fallout4");
            string pluginsTxt = Path.Combine(appData, "plugins.txt");
            if (File.Exists(pluginsTxt))
            {
                var ourEsps = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
                    "FO4Relay.esp", "FO4RPChar.esp", "MasterRPmap.esp"
                };
                try
                {
                    var lines = File.ReadAllLines(pluginsTxt);
                    var kept = lines.Where(line => {
                        string trimmed = line.Trim().TrimStart('*');
                        return !ourEsps.Contains(trimmed);
                    }).ToArray();
                    File.WriteAllLines(pluginsTxt, kept, new UTF8Encoding(false));
                }
                catch (Exception ex) { errors.Add(string.Format("plugins.txt: {0}", ex.Message)); }
            }

            uninstallWorker.ReportProgress(100, "Done");
            e.Result = new object[] { deleted, skipped, errors };
#endif
        }

        void UninstallWorker_ProgressChanged(object sender, ProgressChangedEventArgs e)
        {
            SetProgressValue(e.ProgressPercentage);
            string file = e.UserState as string;
            lblStatusLine.Text = "Removing: " + (file ?? "");
        }

        void UninstallWorker_Completed(object sender, RunWorkerCompletedEventArgs e)
        {
            if (e.Error != null) { SetState(LauncherState.Error, e.Error.Message); return; }
#if !OWNER_TEST
            var removal = (CleanGame.Removal)e.Result;
            VerifyFiles();
            string details = "Removed " + removal.Count + " files.";
            if (removal.Backup != null) details += "\n\nLegacy backup\n" + removal.Backup;
            if (removal.Errors.Count > 0)
            {
                details += "\n\nSome files could not be removed. Close Fallout 4 and retry.\n" +
                    string.Join("\n", removal.Errors.Take(3));
                SetState(LauncherState.Error, removal.Errors[0]);
            }
            if (removal.SteamRepair)
                details += "\n\nSteam needs to restore the original Fallout 4 videos. In Steam, open Fallout 4 > Properties > Installed Files > Verify integrity of game files. This can update your game.\n\nStart Steam verification now?";
            var choice = MessageBox.Show(this, details, removal.Errors.Count > 0 ? "Glow cleanup incomplete" :
                removal.SteamRepair ? "Restore Fallout 4 videos" : "Glow RP removed",
                removal.SteamRepair ? MessageBoxButtons.YesNo : MessageBoxButtons.OK,
                removal.Errors.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            if (choice == DialogResult.Yes)
            {
                try { Process.Start(new ProcessStartInfo("steam://validate/377160") { UseShellExecute = true }); }
                catch (Exception ex) { MessageBox.Show(this, "Open Steam and verify Fallout 4 manually.\n" + ex.Message); }
            }
#else
            var result = (object[])e.Result;
            int deleted = (int)result[0];
            int skipped = (int)result[1];
            var errors = (List<string>)result[2];

            btnPlay.Enabled = false;
            btnInstall.Enabled = false;
            btnChange.Enabled = true;
            btnUninstall.Enabled = true;

            SetProgressValue(100);
            lblHeroTitle.Text = "UNINSTALL COMPLETE";
            lblHeroTitle.ForeColor = ACCENT;
            lblHeroSubtitle.Text = string.Format("Deleted: {0} | Skipped: {1}", deleted, skipped);
            if (errors.Count > 0)
            {
                lblHeroSubtitle.Text += "\n" + string.Join(" | ", errors.Take(2));
                lblHeroSubtitle.ForeColor = DANGER;
            }
            lblStatusLine.Text = string.Format("Removed {0} files successfully.", deleted);

            if (errors.Count > 0) SetState(LauncherState.Error, errors[0]);
            else VerifyFiles();
#endif
        }

        // Fallout renders at the physical iSize written by GameSettings, but
        // its title video uses the Windows client rectangle. Without DPI
        // awareness a 4K desktop at 150% reports only 2560x1440 to the game.
        // The loader passes this environment to Fallout4.exe at CreateProcess.
        // Keep it local to this launch.
        internal static void UseNativeGamePixels(ProcessStartInfo start)
        {
            const string key = "__COMPAT_LAYER";
            var layers = (start.EnvironmentVariables[key] ?? "").Split(
                new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var keep = layers.Where(x => !x.Equals("DPIUNAWARE", StringComparison.OrdinalIgnoreCase) &&
                                         !x.Equals("GDIDPISCALING", StringComparison.OrdinalIgnoreCase) &&
                                         !x.Equals("HIGHDPIAWARE", StringComparison.OrdinalIgnoreCase));
            start.EnvironmentVariables[key] = string.Join(" ", keep.Concat(new[] { "HIGHDPIAWARE" }));
        }

#if OWNER_TEST
        bool ownerProfileActive;
#endif
        void LaunchGame(CleanGame managed = null)
        {
            string gamePath = managed == null ? txtPath.Text : managed.Root;
            string exe = Path.Combine(gamePath, "FO4RelayLoader.exe");
            if (!File.Exists(exe))
            {
                if (managed != null) managed.Dispose();
                SetState(LauncherState.Error, "FO4RelayLoader.exe is missing.");
                return;
            }
            // Safety: a Steam game update bumps Fallout4.exe to a new version AND
            // restores vanilla files. If the address library matching the running
            // version isn't present, the plugin resolves NO engine address and the
            // game boots vanilla with only the replaced SWFs (the "custom menus but
            // no server / vanilla chargen" state). Detect the game version and
            // refuse to launch — with a clear message — rather than silently boot
            // broken. Wrapped so the check itself can never block a valid launch.
            try
            {
                string fo4Exe = Path.Combine(gamePath, "Fallout4.exe");
                if (File.Exists(fo4Exe))
                {
                    var ver = System.Diagnostics.FileVersionInfo.GetVersionInfo(fo4Exe);
                    string binName = string.Format("version-{0}-{1}-{2}-0.bin",
                        ver.FileMajorPart, ver.FileMinorPart, ver.FileBuildPart);
                    string binPath = Path.Combine(gamePath, @"Data\F4SE\Plugins", binName);
                    if (!File.Exists(binPath))
                    {
                        if (managed != null) managed.Dispose();
                        SetState(LauncherState.Error, string.Format(
                            "Missing {0} for game v{1}.{2}.{3}. Hit Play with the server online to download it (don't run FO4RelayLoader.exe directly).",
                            binName, ver.FileMajorPart, ver.FileMinorPart, ver.FileBuildPart));
                        return;   // do NOT launch into a broken half-modded state
                    }
                }
            }
            catch { /* never let the safety check itself stop a valid launch */ }
            // 2026-11-22: start the loader WITHOUT elevation. FO4RelayLoader.exe's own
            // manifest is asInvoker and nothing in the launch needs admin; the old
            // Verb="runas" put a UAC "unknown publisher" prompt in front of every PLAY and
            // made an elevated unsigned process start + patch the game, which is part of
            // what Defender's behaviour model flagged (DefenseEvasion). Only if Windows
            // itself says the game folder needs admin (ERROR_ELEVATION_REQUIRED 740 /
            // access denied 5) do we fall back to asking for it.
            // 1.4.1.0: the elevated retry (error 740 / 5 -> ask for admin) is gone too. The
            // loader never needs admin, and a launcher that can start an elevated child
            // is one more thing scanners score. If Windows refuses, say why.
            CleanProfile profile = null;
            GraphicsAssets graphics = null;
            try
            {
                bool prepare = managed != null;
#if OWNER_TEST
                // Both private clients share the first session's profile.
                prepare = !ownerProfileActive;
#endif
                if (prepare)
                {
                    if (!ChooseGraphics(false))
                    {
                        SetState(LauncherState.Ready, "");
                        return;
                    }
                    profile = ProfileRecovery.Run(() => CleanProfile.Begin(gamePath));
                    SetStatusLine("Settings: " + GameSettings.PrepareForLaunch(gamePath), ACCENT);
#if OWNER_TEST
                    GraphicsAssets.Recover(gamePath);
#endif
                    var sessionGraphics = graphicsMode;
                    try { graphics = LoadGraphics(gamePath); }
                    catch (IOException ex) when (CleanSteamFiles.IsWine &&
                        ex.GetBaseException() is GraphicsAssets.LinkFailure)
                    {
                        if (MessageBox.Show(this, "Proton couldn't link the optional graphics pack on this drive. " +
                            "Play with Vanilla graphics for this session? Your saved preference will stay the same.",
                            "Glow RP | Graphics", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                            throw;
                        sessionGraphics = GraphicsMode.Vanilla;
                        graphics = GraphicsAssets.Mount(gamePath, sessionGraphics);
                    }
                    profile.ApplyGraphics(GraphicsOptions.Overrides(sessionGraphics));
#if !OWNER_TEST
                    MigrateServerHost(gamePath);
#endif
                }
                var start = new ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = gamePath,
                    UseShellExecute = false
                };
#if !OWNER_TEST
                // Only a region hint crosses the process boundary. The client pins the
                // voice endpoint and keeps the game server until the UDP path works.
                var servers = _dlServers;
                var region = DlServerPick == DownloadServers.Auto
                    ? (servers == null ? "us" : servers.ActiveId) : DlServerPick;
                start.EnvironmentVariables["GLOWRP_VOICE_REGION"] = region == "eu" ? "eu" : "us";
#endif
                // The loader and game inherit this window for the title's Graphics button.
                start.EnvironmentVariables["GLOWRP_GRAPHICS_WINDOW"] = Handle.ToInt64().ToString();
                UseNativeGamePixels(start);
                var process = Process.Start(start);
                if (process == null) throw new IOException("Windows did not start the Glow game loader.");
                if (profile != null)
                {
                    WatchCleanSession(process, profile, managed, graphics);
                    graphics = null;
#if OWNER_TEST
                    ownerProfileActive = true;
#endif
                    profile = null;
                    managed = null;
                    lblStatusLine.Text = "Clean Glow session started. Your Fallout 4 profile returns when you exit.";
                }
                else
                {
                    process.Dispose();
                    lblStatusLine.Text = "Game launched successfully.";
                }
            }
            catch (System.ComponentModel.Win32Exception wex)
            {
                SetState(LauncherState.Error, "Could not start the game (Windows error " +
                    wex.NativeErrorCode + ": " + wex.Message + ").");
            }
            catch (Exception ex)
            {
                SetState(LauncherState.Error, ex.Message);
            }
            finally
            {
                try
                {
                    try { if (graphics != null) graphics.Dispose(); }
                    finally { if (profile != null) profile.Dispose(); }
                }
                catch (Exception ex) { SetState(LauncherState.Error, ex.Message); }
                finally { if (managed != null) managed.Dispose(); }
            }
        }

        void WatchCleanSession(Process loader, CleanProfile profile, CleanGame managed, GraphicsAssets graphics)
        {
            var watcher = new System.Threading.Thread(() =>
            {
                string error = null;
                try
                {
                    bool normalExit;
                    using (loader)
                    {
                        loader.WaitForExit();
                        normalExit = loader.ExitCode == 0;
                    }
                    while (CleanProfile.GameRunning()) System.Threading.Thread.Sleep(500);
                    if (normalExit) profile.KeepPreferences();
                }
                catch (Exception ex) { error = ex.Message; }
                finally
                {
                    try
                    {
                        try { graphics.Dispose(); }
                        finally { profile.Dispose(); }
                    }
                    catch (Exception ex) { error = ex.Message; }
                    finally { if (managed != null) managed.Dispose(); }
                }
                if (IsDisposed || !IsHandleCreated) return;
                try
                {
                    BeginInvoke((Action)(() =>
                    {
#if OWNER_TEST
                        ownerProfileActive = false;
#endif
                        if (error != null) SetState(LauncherState.Error, error);
                        else { VerifyFiles(); SetStatusLine("Fallout 4 profile restored.", ACCENT); }
                    }));
                }
                catch (InvalidOperationException) { }  // Launcher window closed while the session was running.
            }) { IsBackground = false, Name = "Glow clean profile restore" };
            watcher.Start();
        }

        // Server addresses that INIs written by an older launcher may still hold.
        // 73.117.128.39 = the owner's home PC, the server until 2026-11-20.
        static readonly string[] LEGACY_SERVER_HOSTS = { "73.117.128.39" };

        // The game reads the server address from FO4Relay.ini [Relay] and
        // FO4RPChar.ini [Server] ServerHost=, which only the install step writes,
        // so when the server moved (home PC -> VPS, 2026-11-20) existing installs
        // kept the old address. Before every launch, set ServerHost to SERVER_HOST
        // when it is missing, empty or a legacy host. Any other value (127.0.0.1
        // on the dev PC, a test server) is left alone. Other keys (PlayerID!) are
        // kept as they are.
        void MigrateServerHost(string gamePath)
        {
            string dir = Path.Combine(gamePath, @"Data\F4SE\Plugins");
            FixServerHost(Path.Combine(dir, "FO4Relay.ini"), "Relay");
            FixServerHost(Path.Combine(dir, "FO4RPChar.ini"), "Server");
        }

        static void FixServerHost(string path, string section)
        {
            if (!File.Exists(path)) return;
            var lines = new List<string>(File.ReadAllLines(path));
            bool found = false, changed = false;
            for (int i = 0; i < lines.Count; i++)
            {
                string t = lines[i].Trim();
                int eq = t.IndexOf('=');
                if (eq <= 0) continue;
                if (!t.Substring(0, eq).Trim().Equals("ServerHost", StringComparison.OrdinalIgnoreCase)) continue;
                found = true;
                string val = t.Substring(eq + 1).Trim();
                if (val.Length == 0 || Array.IndexOf(LEGACY_SERVER_HOSTS, val) >= 0)
                {
                    lines[i] = "ServerHost=" + SERVER_HOST;
                    changed = true;
                }
            }
            if (!found)
            {
                int at = lines.FindIndex(l => l.Trim().Equals("[" + section + "]", StringComparison.OrdinalIgnoreCase));
                if (at < 0) { lines.Insert(0, "[" + section + "]"); at = 0; }
                lines.Insert(at + 1, "ServerHost=" + SERVER_HOST);
                changed = true;
            }
            if (changed)
                CleanGame.Write(Path.GetDirectoryName(path), Path.GetFileName(path), string.Join("\r\n", lines) + "\r\n");
        }


        static GraphicsPath RoundedRect(Rectangle rect, int radius)
        {
            var path = new GraphicsPath();
            int d = radius * 2;
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.X + rect.Width - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.X + rect.Width - d, rect.Y + rect.Height - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Y + rect.Height - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
