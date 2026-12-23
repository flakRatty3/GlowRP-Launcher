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
        static bool LauncherUpdatesEnabled()
        {
#if CLEAN_PREVIEW
            return false;
#else
            return !LocalTest.On;
#endif
        }

        void DetectAndVerify()
        {
            string detected = null;
            try { detected = FindFallout4(); }
            catch (Exception ex) { SetState(LauncherState.Error, "Detect failed: " + ex.Message); return; }

            if (detected != null)
            {
                txtPath.Text = detected;
                VerifyFiles();
                // Wine / Proton: the plugin list and the INI live in the Windows folders of the prefix this launcher runs in.
                // The game made My Games\Fallout4 in ITS prefix at its first start; no such folder = this is another one.
                if (UnderWine() && !Directory.Exists(Path.Combine(
                        LocalTest.Folder(Environment.SpecialFolder.MyDocuments), "My Games", "Fallout4")))
                {
                    DetectLog("wine: no My Games\\Fallout4 here - not the game's Proton prefix?");
                    lblHeroSubtitle.Text = "Linux: start this launcher in the game's own Proton prefix, or the game starts without the mod.";
                    lblHeroSubtitle.ForeColor = AMBER;
                }
            }
            else
            {
                lblPathValue.Text = "Not detected — click CHANGE";
                SetState(LauncherState.NotFound, "");
                if (UnderWine())
                    lblHeroSubtitle.Text = "Press CHANGE and pick Z:\\home\\(you)\\.steam\\steam\\steamapps\\common\\Fallout 4";
            }
        }

        void CleanupStaleLauncherBackup()
        {
            try
            {
                string oldPath = Application.ExecutablePath + ".old";
                if (File.Exists(oldPath))
                    File.Delete(oldPath);
            }
            catch { }
        }

        void CheckLauncherUpdate()
        {
            if (_launcherUpdateInProgress || !LauncherUpdatesEnabled()) return;
            _launcherUpdateInProgress = true;
            try
            {
                PerformLauncherUpdate();
            }
            finally
            {
                _launcherUpdateInProgress = false;
            }
        }

        void PerformLauncherUpdate()
        {
            if (!LauncherUpdatesEnabled()) return;
            try
            {
                BeginInvoke(new Action(() => SetStatusLine("Checking for launcher updates...", TEXT_300)));

                string baseUrl = string.Format("http://{0}:{1}", SERVER_HOST, UPDATE_PORT);
                string manifestJson;
                manifestJson = RelayHttp.GetString(baseUrl + "/launcher/manifest");

                var m = System.Text.RegularExpressions.Regex.Match(manifestJson, "\"sha256\"\\s*:\\s*\"([0-9a-f]+)\"");
                if (!m.Success) return;
                string remoteHash = m.Groups[1].Value;

                string exePath = Application.ExecutablePath;
                string localHash = ComputeSha256(exePath);

                string remotePrefix = remoteHash.Substring(0, Math.Min(6, remoteHash.Length));
                string localPrefix = localHash.Substring(0, Math.Min(6, localHash.Length));

                if (string.Equals(remoteHash, localHash, StringComparison.OrdinalIgnoreCase))
                {
                    _launcherNote = "hash " + localPrefix + "... matches the relay";
                    BeginInvoke(new Action(() => SetStatusLine("Launcher hash " + localPrefix + "... OK", TEXT_300)));
                    return;
                }

                _launcherNote = "hash " + localPrefix + "... update available";
                BeginInvoke(new Action(() => SetStatusLine("Launcher hash " + remotePrefix + "... vs local " + localPrefix + "... update available", AMBER)));

                BeginInvoke(new Action(() => SetStatusLine("Launcher update available — downloading...", AMBER)));

                string newPath = exePath + ".new";
                string oldPath = exePath + ".old";

                try { if (File.Exists(newPath)) File.Delete(newPath); } catch { }

                RelayHttp.GetToFile(baseUrl + "/launcher/file", newPath, null);

                string downloadedHash = ComputeSha256(newPath);
                if (!string.Equals(downloadedHash, remoteHash, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(newPath); } catch { }
                    BeginInvoke(new Action(() => SetStatusLine("Launcher update hash mismatch — keeping current.", DANGER)));
                    return;
                }

                try { if (File.Exists(oldPath)) File.Delete(oldPath); } catch { }
                File.Move(exePath, oldPath);
                File.Move(newPath, exePath);

                BeginInvoke(new Action(() => SetStatusLine("Restarting with updated launcher...", ACCENT)));
                System.Threading.Thread.Sleep(400);
                Process.Start(new ProcessStartInfo { FileName = exePath, UseShellExecute = true });
                BeginInvoke(new Action(() => Application.Exit()));
            }
            catch (Exception ex)
            {
                try
                {
                    string exType = ex.GetType().Name;
                    string exMsg = ex.Message;
                    BeginInvoke(new Action(() => SetStatusLine("Launcher update check failed: " + exType + " - " + exMsg, AMBER)));
                }
                catch { }
            }
        }

        bool CheckLauncherUpdateSynchronous()
        {
            if (!LauncherUpdatesEnabled()) return false;
            try
            {
                string baseUrl = string.Format("http://{0}:{1}", SERVER_HOST, UPDATE_PORT);
                string manifestJson;
                manifestJson = RelayHttp.GetString(baseUrl + "/launcher/manifest");

                var m = System.Text.RegularExpressions.Regex.Match(manifestJson, "\"sha256\"\\s*:\\s*\"([0-9a-f]+)\"");
                if (!m.Success) return false;
                string remoteHash = m.Groups[1].Value;

                string exePath = Application.ExecutablePath;
                string localHash = ComputeSha256(exePath);

                return !string.Equals(remoteHash, localHash, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        // Where is the game? The first hit wins; every try is one line of %LOCALAPPDATA%\GlowRP\launcher.log.
        string FindFallout4()
        {
            _detectLog.Clear();
#if OWNER_TEST
            return TryDir("local playtest", OwnerTest.Game);
#else
            return TryDir("GLOWRP_GAME_DIR", Environment.GetEnvironmentVariable("GLOWRP_GAME_DIR"))
                ?? TryDir("picked by hand", SavedGamePath())
                ?? TryDir("the launcher's folder", Application.StartupPath)
                ?? TryDir("the folder above it", Path.GetDirectoryName(Application.StartupPath))
                ?? TryDir("Steam", FindInSteam())
                ?? (UnderWine() ? FindUnderWine("Z:\\") : null);
#endif
        }

        readonly List<string> _detectLog = new List<string>();

        void DetectLog(string line)
        {
            _detectLog.Add(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + "detect: " + line);
            try { File.WriteAllLines(LauncherFile("launcher.log"), _detectLog); } catch { }
        }

        static string LauncherFile(string name)
        {
            string dir = Path.Combine(LocalTest.Folder(Environment.SpecialFolder.LocalApplicationData), "GlowRP");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, name);
        }

        string TryDir(string how, string dir)
        {
            if (string.IsNullOrEmpty(dir)) return null;
            bool ok = false;
            try { ok = File.Exists(Path.Combine(dir, "Fallout4.exe")); } catch { }
#if !OWNER_TEST
            if (ok)
            {
                try { dir = ResolveSteamGamePath(dir); }
                catch (Exception ex) { DetectLog(how + ": " + ex.Message); return null; }
            }
#endif
            DetectLog(how + ": " + dir + (ok ? " - found" : " - no Fallout4.exe there"));
            return ok ? dir : null;
        }

        static string ResolveSteamGamePath(string path)
        {
            string source = CleanSteamFiles.ResolveSource(path);
            var parent = Directory.GetParent(source);
            if (parent == null || parent.Parent == null ||
                !parent.Name.Equals("common", StringComparison.OrdinalIgnoreCase) ||
                !parent.Parent.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase) ||
                CleanGame.InstallPath(source) == null || !File.Exists(Path.Combine(parent.Parent.FullName, "appmanifest_377160.acf")))
                throw new IOException("Select the original Fallout 4 folder in your Steam library.");
            return source;
        }

        // launcher.ini [Game] Path=: the folder the player picked with CHANGE (or the Linux search found).
        static string SavedGamePath()
        {
            try
            {
                bool game = false;
                foreach (string raw in File.ReadAllLines(LauncherFile("launcher.ini")))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("[")) game = line.Equals("[Game]", StringComparison.OrdinalIgnoreCase);
                    else if (game && line.StartsWith("Path=", StringComparison.OrdinalIgnoreCase)) return line.Substring(5).Trim();
                }
            }
            catch { }
            return null;
        }

        static void SaveGamePath(string dir)
        {
            try
            {
                string ini = LauncherFile("launcher.ini");
                var lines = File.Exists(ini) ? new List<string>(File.ReadAllLines(ini)) : new List<string>();
                int at = lines.FindIndex(l => l.Trim().Equals("[Game]", StringComparison.OrdinalIgnoreCase));
                if (at < 0) { lines.Add("[Game]"); at = lines.Count - 1; }
                int i = at + 1;
                while (i < lines.Count && !lines[i].TrimStart().StartsWith("["))
                {
                    if (lines[i].TrimStart().StartsWith("Path=", StringComparison.OrdinalIgnoreCase)) lines.RemoveAt(i);
                    else i++;
                }
                lines.Insert(at + 1, "Path=" + dir);
                File.WriteAllLines(ini, lines, new UTF8Encoding(false));
            }
            catch { /* not saved: the player picks it again */ }
        }

        // ---- Linux (Wine / Proton): the Steam client is not in the prefix's registry, the disk is Z: ----
        static bool UnderWine()
        {
            try
            {
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WINEPREFIX")) ||
                    !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STEAM_COMPAT_DATA_PATH"))) return true;
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Wine")) return k != null;
            }
            catch { return false; }
        }

        // root = the prefix's view of / ("Z:\").
        string FindUnderWine(string root)
        {
            string hit = TryDir("Proton", LinuxPath(root, Environment.GetEnvironmentVariable("STEAM_COMPAT_INSTALL_PATH")));
            string[] homes = new string[0];
            try { homes = Directory.GetDirectories(Path.Combine(root, "home")); }
            catch (Exception ex) { DetectLog("wine: no " + root + "home (" + ex.GetType().Name + ")"); }
            foreach (string home in homes)
            {
                foreach (string steam in new[] { @".steam\steam", @".steam\root", @".local\share\Steam",
                                                 @".var\app\com.valvesoftware.Steam\.local\share\Steam" })
                {
                    if (hit != null) break;
                    string dir = Path.Combine(home, steam);
                    if (Directory.Exists(dir)) hit = TryDir("Linux Steam", FindInSteamFolder(dir, root));
                }
            }
            if (hit != null) SaveGamePath(hit);
            return hit;
        }

        // "/mnt/games" -> "Z:\mnt\games"; a Windows path stays as it is.
        static string LinuxPath(string root, string p)
        {
            if (string.IsNullOrEmpty(p) || p[0] != '/' || root == null) return p;
            return Path.Combine(root, p.Substring(1).Replace('/', '\\'));
        }

        string FindInSteam()
        {
            string[] keys = {
                @"SOFTWARE\WOW6432Node\Valve\Steam",
                @"SOFTWARE\Valve\Steam"
            };
            string steamPath = null;
            foreach (var key in keys)
            {
                try
                {
                    using (var k = Registry.LocalMachine.OpenSubKey(key))
                    {
                        if (k != null) steamPath = k.GetValue("InstallPath") as string;
                    }
                }
                catch { }
                if (steamPath != null) break;
            }
            if (steamPath == null)
            {
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Valve\Steam"))
                    {
                        if (k != null) steamPath = k.GetValue("InstallPath") as string;
                    }
                }
                catch { }
            }
            if (steamPath == null) { DetectLog("Steam: not in the registry"); return null; }
            return FindInSteamFolder(steamPath, null);
        }

        // The game in this Steam folder or in one of its libraries (linuxRoot: see LinuxPath).
        static string FindInSteamFolder(string steamPath, string linuxRoot)
        {
            string candidate = Path.Combine(steamPath, @"steamapps\common\Fallout 4");
            if (File.Exists(Path.Combine(candidate, "Fallout4.exe")))
                return candidate;

            string vdf = Path.Combine(steamPath, @"steamapps\libraryfolders.vdf");
            if (File.Exists(vdf))
            {
                try
                {
                    foreach (var line in File.ReadAllLines(vdf))
                    {
                        var m = Regex.Match(line, "\"path\"\\s+\"([^\"]+)\"");
                        if (m.Success)
                        {
                            string libPath = LinuxPath(linuxRoot, m.Groups[1].Value.Replace("\\\\", "\\"));
                            candidate = Path.Combine(libPath, @"steamapps\common\Fallout 4");
                            if (File.Exists(Path.Combine(candidate, "Fallout4.exe")))
                                return candidate;
                        }
                    }
                }
                catch { }
            }
            return null;
        }

        void BrowseForGame()
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Select your Fallout 4 folder (contains Fallout4.exe)";
                dlg.ShowNewFolderButton = false;
                if (dlg.ShowDialog() != DialogResult.OK) return;
                if (!File.Exists(Path.Combine(dlg.SelectedPath, "Fallout4.exe")))
                {
                    SetState(LauncherState.Error, "Fallout4.exe not found in that directory.");
                    return;
                }
                string path = dlg.SelectedPath;
#if !OWNER_TEST
                try { path = ResolveSteamGamePath(path); }
                catch (Exception ex) { SetState(LauncherState.Error, ex.Message); return; }
#endif
                txtPath.Text = path;
                SaveGamePath(path);
                VerifyFiles();
            }
        }

        void VerifyFiles()
        {
#if !OWNER_TEST
            string source = txtPath.Text;
            lblPathValue.Text = source;
            if (string.IsNullOrWhiteSpace(source) || !File.Exists(Path.Combine(source, "Fallout4.exe")))
            {
                SetState(LauncherState.NotFound, "");
                return;
            }
            string managed = CleanGame.InstallPath(source);
            if (CleanGame.IsInstalled(managed))
            {
                SetState(LauncherState.Ready, "");
                lblPathStatus.Text = "MANAGED GLOW INSTALL";
            }
            else
            {
                SetState(LauncherState.NeedsInstall, "Set up a separate Glow install from your Steam files.");
                btnUninstall.Enabled = false;
            }
#else
            string gamePath = txtPath.Text;
            lblPathValue.Text = gamePath;
            int ok = 0;
            foreach (var f in ExpectedFiles)
            {
                if (File.Exists(Path.Combine(gamePath, f))) ok++;
            }

            if (ok == ExpectedFiles.Length)
            {
                SetState(LauncherState.Ready, "");
            }
            else
            {
                int need = ExpectedFiles.Length - ok;
                SetState(LauncherState.NeedsInstall, $"{ok}/{ExpectedFiles.Length} files found. {need} missing.");
                btnPlay.Enabled = ok > 0 && File.Exists(Path.Combine(gamePath, "FO4RelayLoader.exe"));
            }
#endif
        }

        static string ComputeSha256(string filePath)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(filePath))
            {
                byte[] hash = sha.ComputeHash(stream);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        void ActivateRequiredPlugins(BackgroundWorker reporter, int progressPct)
        {
            if (reporter != null) reporter.ReportProgress(progressPct, "Activating plugins in load order");
            string appData = Path.Combine(
                LocalTest.Folder(Environment.SpecialFolder.LocalApplicationData),
                "Fallout4");
            Directory.CreateDirectory(appData);

            string pluginsTxt = Path.Combine(appData, "plugins.txt");

            // APPEND-ONLY on purpose — never reorder existing entries. Plugin
            // position determines the runtime FormID prefix, and load-order-
            // dependent formids are already persisted outside the game (e.g.
            // the shared characters.db inventory stores RP_PipePistol as
            // 0x09005CA8 — MasterRPmap at index 09). Reordering an existing
            // install would shift those prefixes and dangle every stored
            // non-vanilla item on every machine at once. New ESPs therefore
            // ALWAYS go to the END of the list (identical tail position on
            // every machine = identical runtime prefix, which the spawner
            // ref adoption requires). One quirk this preserves: an entry the
            // game itself appended UNstarred (inactive) gets its star added
            // in place.
            string[] requiredEsps = {
                "FO4Relay.esp",
                "FO4RPChar.esp",
                "MasterRPmap.esp",
                // Loot LVLI overrides. MUST be active or containers roll vanilla
                // contents instead of the curated 5-item tier list.
                "MasterRPLoot.esp",
                // Creature spawner nodes (persistent disabled ACHRs). Loads
                // LAST. It embeds a copy of MasterRPmap's Commonwealth WRLD
                // override, so re-run build/make_master_rp_spawns.py whenever
                // MasterRPmap.esp is replaced (the copy must stay identical —
                // loading after the map, IT wins conflicts).
                "MasterRPSpawns.esp"
            };

            var existingLines = File.Exists(pluginsTxt)
                ? new List<string>(File.ReadAllLines(pluginsTxt))
                : new List<string>();
            bool changed = false;
            foreach (var esp in requiredEsps)
            {
                int found = -1;
                for (int i = 0; i < existingLines.Count; i++)
                {
                    string trimmed = existingLines[i].Trim().TrimStart('*');
                    if (!trimmed.StartsWith("#") &&
                        string.Equals(trimmed, esp, StringComparison.OrdinalIgnoreCase))
                    { found = i; break; }
                }
                if (found < 0)
                {
                    existingLines.Add("*" + esp);
                    changed = true;
                }
                else if (!existingLines[found].TrimStart().StartsWith("*"))
                {
                    existingLines[found] = "*" + existingLines[found].Trim();
                    changed = true;
                }
            }
            if (changed)
            {
                File.WriteAllText(pluginsTxt,
                    string.Join("\r\n", existingLines) + "\r\n",
                    new UTF8Encoding(false));
            }
        }

        void EnsureArchiveInvalidation(BackgroundWorker reporter, int progressPct)
        {
            if (reporter != null) reporter.ReportProgress(progressPct, "Setting archive invalidation");
            string myGamesDir = Path.Combine(
                LocalTest.Folder(Environment.SpecialFolder.MyDocuments),
                "My Games", "Fallout4");
            Directory.CreateDirectory(myGamesDir);

            string customIni = Path.Combine(myGamesDir, "Fallout4Custom.ini");
            string iniContent = File.Exists(customIni)
                ? File.ReadAllText(customIni) : "";

            if (!iniContent.Contains("bInvalidateOlderFiles"))
            {
                string archiveBlock =
                    "\r\n[Archive]\r\nbInvalidateOlderFiles=1\r\nsResourceDataDirsFinal=\r\n";
                File.AppendAllText(customIni, archiveBlock, new UTF8Encoding(false));
                iniContent = File.ReadAllText(customIni);
            }

            // Engine gamepad handling OFF on every machine. Virtual XInput
            // devices (Oculus Virtual Gamepad Bus, remote-desktop pads) make
            // the engine flip to gamepad input mode, which kills mouse-look
            // ("camera stuck" on hosts with VR software). The mod's own
            // gamepad menu support polls XInput raw and never needs the
            // engine path.
            if (!iniContent.Contains("bGamepadEnable"))
            {
                File.AppendAllText(customIni,
                    "\r\n[General]\r\nbGamepadEnable=0\r\n", new UTF8Encoding(false));
            }

            // Skip the vanilla boot intro ("Please Stand By" + Fallout 4 intro
            // music). The engine's default sIntroSequence=GameIntro_V3_B makes it
            // try to play that bink at startup; we ship a 0-byte stub of it, so
            // the engine sits on the standby placeholder for the intro's duration
            // with the vanilla music playing. Setting sIntroSequence empty skips
            // the intro entirely — boot goes straight to the custom animated main
            // menu (MainMenuLoop.bk2). [General] keys in Fallout4Custom.ini are
            // honored on this setup (same as bGamepadEnable above).
            if (!iniContent.Contains("sIntroSequence"))
            {
                File.AppendAllText(customIni,
                    "\r\n[General]\r\nsIntroSequence=\r\n", new UTF8Encoding(false));
            }
        }

    }
}
