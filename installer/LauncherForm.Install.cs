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
        void StartInstall()
        {
#if OWNER_TEST
            string gamePath = txtPath.Text;
            if (string.IsNullOrEmpty(gamePath) ||
                !File.Exists(Path.Combine(gamePath, "Fallout4.exe")))
            {
                SetState(LauncherState.Error, "Select a valid Fallout 4 directory first.");
                return;
            }

            SetProgressValue(0);
            SetState(LauncherState.Installing, "");
            lblStatusLine.Text = "Connecting to update server...";
            installWorker.RunWorkerAsync(gamePath);
#else
            StartManagedUpdate(false);
#endif
        }

        void InstallWorker_DoWork(object sender, DoWorkEventArgs e)
        {
            string gamePath = (string)e.Argument;
            string baseUrl = string.Format("http://{0}:{1}", SERVER_HOST, UPDATE_PORT);
            var errors = new List<string>();
            LoadDownloadSettings();

            try
            {
                installWorker.ReportProgress(2, "Fetching file list from host...");

                string manifest;
                manifest = RelayHttp.GetString(baseUrl + "/update/manifest");

                var lines = manifest.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                int total = lines.Length;
                _linkUp = 1;

                // Real byte totals from the manifest (path|sha256|size) drive the
                // progress bar and the telemetry chart.
                long totalBytes = 0;
                foreach (var l in lines) totalBytes += ManifestSize(l);
                MeterBegin(2, totalBytes);
                // 2026-12-04 (downloads): every file, DlWorkers at a time, each one's sha256 checked as it is
                // written, mirror first when the relay lists one (LauncherForm.Fetch.cs).
                var plan = new List<FetchItem>();
                foreach (var l in lines)
                {
                    var parts = l.Trim().Split('|');
                    if (parts.Length < 3) continue;
                    plan.Add(new FetchItem
                    {
                        Rel = parts[0],
                        Local = Path.Combine(gamePath, parts[0].Replace('/', '\\')),
                        Sha = parts[1].Trim(),
                        Size = ManifestSize(l)
                    });
                }
                var installed = new List<string>();
                RunDownloads(plan, baseUrl, () => totalBytes > 0 ? MeterPct(0, 90) : 0,
                    (pct, name) => installWorker.ReportProgress(pct, name), installed, errors);
                MeterEnd();

                installWorker.ReportProgress(93, "Writing FO4Relay.ini");
                string pluginsDir = Path.Combine(gamePath, @"Data\F4SE\Plugins");
                Directory.CreateDirectory(pluginsDir);

                File.WriteAllText(
                    Path.Combine(pluginsDir, "FO4Relay.ini"),
                    "[Relay]\r\nServerHost=" + SERVER_HOST + "\r\nAutoOpenDiamondCity=true\r\n",
                    Encoding.ASCII);

                installWorker.ReportProgress(94, "Writing FO4RPChar.ini");
                File.WriteAllText(
                    Path.Combine(pluginsDir, "FO4RPChar.ini"),
                    "[Server]\r\nServerHost=" + SERVER_HOST +
                    "\r\nServerPort=7780\r\n\r\n[Auth]\r\nDevMode=true\r\n",
                    Encoding.ASCII);

                ActivateRequiredPlugins(installWorker, 96);
                EnsureArchiveInvalidation(installWorker, 98);

                installWorker.ReportProgress(100, "Done");
            }
            catch (WebException)
            {
                _linkUp = 0;
                errors.Add("Cannot reach host — make sure fo4_relay.py is running on " + SERVER_HOST);
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
            finally { MeterEnd(); }

            e.Result = errors;
        }

        void InstallWorker_ProgressChanged(object sender, ProgressChangedEventArgs e)
        {
            SetProgressValue(e.ProgressPercentage);
            string file = e.UserState as string;
            lblStatusLine.Text = "Downloading: " + (file ?? "");
        }

        void InstallWorker_Completed(object sender, RunWorkerCompletedEventArgs e)
        {
            var errors = e.Result as List<string>;

            if (e.Error != null)
            {
                SetState(LauncherState.Error, "A critical error occurred.");
                return;
            }

            if (errors != null && errors.Count > 0)
            {
                SetState(LauncherState.Error, string.Join(" | ", errors.Take(2)));
            }

            VerifyFiles();

            bool allOk = ExpectedFiles.All(f =>
                File.Exists(Path.Combine(txtPath.Text, f)));

            if (allOk && (errors == null || errors.Count == 0))
            {
                SetProgressValue(100);
                SetState(LauncherState.Ready, "");
                lblStatusLine.Text = "Server: " + SERVER_HOST + " (UDP 7779, TCP 7780)";
                btnPlay.Enabled = true;
            }
            else if (!allOk)
            {
                var missing = ExpectedFiles.Where(f =>
                    !File.Exists(Path.Combine(txtPath.Text, f))).Take(2).ToList();
                SetState(LauncherState.Error, $"{missing.Count} files still missing. Try again.");
            }
        }

        // Size field of a "path|sha256|size" manifest line (0 when absent).
        static long ManifestSize(string line)
        {
            var parts = line.Trim().Split('|');
            long size;
            return parts.Length >= 3 && long.TryParse(parts[2], out size) && size > 0 ? size : 0;
        }

        void StartUpdateAndPlay()
        {
            StartManagedUpdate(true);
        }

        sealed class ManagedUpdate
        {
            public readonly string Source;
            public readonly bool Play;
            public ManagedUpdate(string source, bool play) { Source = source; Play = play; }
        }

        void StartManagedUpdate(bool play, bool resume = false)
        {
            string gamePath = txtPath.Text;
            if (string.IsNullOrEmpty(gamePath) ||
                !File.Exists(Path.Combine(gamePath, "Fallout4.exe")))
            {
                SetState(LauncherState.Error, "Select your original Steam Fallout 4 folder.");
                return;
            }
            try { gamePath = ResolveSteamGamePath(gamePath); }
            catch (Exception ex) { SetState(LauncherState.Error, ex.Message); return; }
            txtPath.Text = gamePath;
            if (GameOrWorkerBusy())
            {
                SetState(LauncherState.Error, "Close Fallout 4 and its loader before starting Glow.");
                return;
            }

            var request = new ManagedUpdate(gamePath, play);
            if (!resume && WaitForLauncherUpdate(request)) return;
            BeginManagedUpdate(request);
        }

        void BeginManagedUpdate(ManagedUpdate request)
        {
            if (GameOrWorkerBusy())
            {
                VerifyFiles();
                SetStatusLine("Close Fallout 4 and its loader before starting Glow.", AMBER);
                return;
            }
            SetProgressValue(0);
            SetState(LauncherState.Checking, "Preparing the clean Glow installation...");
            lblStatusLine.Text = "Checking the update list...";
            updateWorker.RunWorkerAsync(request);
        }

        bool ConfirmSteamCopies(int count, long bytes, int error)
        {
            return (bool)Invoke(new Func<bool>(() => MessageBox.Show(this,
                "Proton couldn't link " + count + " Steam file(s) on this drive (error " + error + ").\r\n\r\n" +
                "Copy those files into Glow RP Managed instead? This needs up to " + CleanSteamFiles.SizeGiB(bytes) +
                " of extra storage. Unchanged copies are reused on the next launch.\r\n\r\n" +
                "Your original Fallout 4 files stay in place. No download is needed for these copies.",
                "Glow RP | Local Steam files", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) == DialogResult.Yes));
        }

        void UpdateWorker_DoWork(object sender, DoWorkEventArgs e)
        {
            var request = (ManagedUpdate)e.Argument;
            string baseUrl = string.Format("http://{0}:{1}", SERVER_HOST, UPDATE_PORT);
            var updated = new List<string>();
            var errors = new List<string>();
            CleanGame game = null;
            LoadDownloadSettings();

            try
            {
                game = CleanGame.Open(request.Source);
                GraphicsAssets.Recover(game.Root);
                string[] lines;
                bool online = true;
                try
                {
                    lines = CleanGame.ParseManifest(RelayHttp.GetString(baseUrl + "/update/manifest"));
                    _linkUp = 1;
                }
                catch (WebException)
                {
                    _linkUp = 0;
                    online = false;
                    string cached = game.LastManifest();
                    if (cached == null) throw new IOException("Connect to the update server once to set up the clean Glow installation.");
                    lines = CleanGame.ParseManifest(cached);
                }
                string gamePath = game.Root;
                var content = new HashSet<string>(lines.Select(CleanGame.RowPath), StringComparer.OrdinalIgnoreCase);
                var previous = game.PriorPaths();
                var overrides = CleanGame.OfficialOverrides(content);
                var official = CleanSteamFiles.Prepare(request.Source, gamePath,
                    message => updateWorker.ReportProgress(1, message), overrides, ConfirmSteamCopies);
                if (official.Any(path => content.Contains(path) && !overrides.Contains(path)))
                    throw new IOException("Glow's update list conflicts with a Steam file: " +
                        official.First(path => content.Contains(path) && !overrides.Contains(path)));
                game.Audit(official, content, previous);
                game.StartUpdate(lines);
                var toDownload = new List<string[]>();
                SyncClear();

                // Verify phase: hash what is on disk. The meter counts the bytes
                // really read, so the bar (0-30%) and the chart show true progress.
                long verifyBytes = 0;
                foreach (var vline in lines)
                {
                    var vp = vline.Trim().Split('|');
                    if (vp.Length < 3) continue;
                    try
                    {
                        var fi = new FileInfo(Path.Combine(gamePath, vp[0].Replace('/', '\\')));
                        if (fi.Exists) verifyBytes += fi.Length;
                    }
                    catch { }
                }
                MeterBegin(1, verifyBytes);

                // 2026-12-04 (downloads): the local hashes are computed up to 4 files at a time
                string[] localHashes = HashLocalAll(lines, gamePath,
                    () => verifyBytes > 0 ? MeterPct(0, 30) : 0,
                    (pct, name) => updateWorker.ReportProgress(pct, "Scanning: " + name));
                for (int li = 0; li < lines.Length; li++)
                {
                    var parts = lines[li].Trim().Split('|');
                    if (parts.Length < 3) continue;
                    string relPath = parts[0];
                    string remoteHash = parts[1];
                    string localPath = Path.Combine(gamePath, relPath.Replace('/', '\\'));

                    if (localHashes[li] != remoteHash)
                    {
                        toDownload.Add(new[] { relPath, localPath, remoteHash, ManifestSize(lines[li]).ToString() });
                        SyncMark(relPath, 2);
                    }
                    else SyncMark(relPath, 1);
                }
                MeterEnd();

                if (toDownload.Count == 0)
                {
                    updateWorker.ReportProgress(100, "UP_TO_DATE");
                }
                else
                {
                    if (!online) throw new IOException("Connect to the update server to repair the clean Glow installation.");
                    int dlTotal = toDownload.Count;
                    // Bytes that really cross the wire: identical files count once.
                    long dlBytes = 0;
                    var seenHash = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var plan = new List<FetchItem>();
                    foreach (var d in toDownload)
                    {
                        if (d[2].Length == 0 || seenHash.Add(d[2])) dlBytes += long.Parse(d[3]);
                        plan.Add(new FetchItem
                        {
                            Rel = d[0], Local = d[1], Sha = d[2], Size = long.Parse(d[3])
                        });
                    }
                    _dlPlan = string.Format("{0} file(s) to download ({1}).", dlTotal, FmtSize(dlBytes));
                    MeterBegin(2, dlBytes);
                    // 2026-12-04 (downloads): DlWorkers at a time, sha256-checked, identical files fetched once
                    // (LauncherForm.Fetch.cs). Progress: bytes when the manifest gave sizes, else by file count.
                    RunDownloads(plan, baseUrl,
                        () => dlBytes > 0 ? MeterPct(30, 100) : 30 + _fetchDone * 70 / Math.Max(1, _fetchTotal),
                        (pct, name) => updateWorker.ReportProgress(pct, "Downloading: " + name),
                        updated, errors);
                    MeterEnd();
                }

                if (errors.Count == 0)
                {
                    game.RemoveObsolete(previous, content, official);
                    game.InitializeIni(SERVER_HOST, UPDATE_PORT);
                    game.Audit(official, content, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    game.FinishUpdate(lines);
                    if (request.Play)
                    {
                        e.Result = game;
                        game = null;  // The launch session keeps the install locked until Fallout 4 exits.
                    }
                    return;
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
            finally
            {
                MeterEnd();
                if (game != null) game.Dispose();
            }

            e.Result = errors.FirstOrDefault();
        }

        // Download-phase progress (30-100%): by bytes when the manifest gave sizes,
        // by file count otherwise.
        volatile string _dlPlan;

        int DlPct(long dlBytes, int filesDone, int filesTotal)
        {
            if (dlBytes > 0) return MeterPct(30, 100);
            return 30 + filesDone * 70 / Math.Max(1, filesTotal);
        }

        void UpdateWorker_ProgressChanged(object sender, ProgressChangedEventArgs e)
        {
            // Verify finished and files are coming down: say so in the headline.
            if (_state == LauncherState.Checking && _mMode == 2)
                SetState(LauncherState.Downloading, _dlPlan ?? "");
            SetProgressValue(e.ProgressPercentage);
            string msg = e.UserState as string;
            if (msg == null) msg = "";
            lblStatusLine.Text = msg;
        }

        void UpdateWorker_Completed(object sender, RunWorkerCompletedEventArgs e)
        {
            if (e.Error != null)
            {
                SetState(LauncherState.Error, "An error occurred while updating.");
                return;
            }

            string error = e.Result as string;
            if (error != null)
            {
                SetState(LauncherState.Error, error);
                return;
            }
            var game = e.Result as CleanGame;
            if (game == null)
            {
                SetProgressValue(100);
                VerifyFiles();
                return;
            }

            SetState(LauncherState.Launching, "");
            SetProgressValue(100);
            // A FOREGROUND thread (2026-12-18): the old thread-pool upload died with the launcher, so a player who closed
            // it right after PLAY only ever sent the first files (the FO4Relay logs; Soup's FO4RPChar logs never arrived).
            // The process now stays alive (window gone) until the upload is done, at most UploadMaxMinutes.
            if (!LocalTest.On)
            {
                var up = new System.Threading.Thread(() => UploadSessionLogs(game.Root)) { IsBackground = false, Name = "log upload" };
                up.Start();
            }
            LaunchGame(game);
        }

        void UploadSessionLogs(string gamePath)
        {
            string session = DateTime.UtcNow.ToString("yyyy-MM-dd_HH-mm-ss");
            string baseUrl = string.Format("http://{0}:{1}", SERVER_HOST, UPDATE_PORT);
            var files = new List<string>();
            int pidLogCount = 0;
            int crashLogCount = 0;

            try
            {
                string pluginsDir = Path.Combine(gamePath, @"Data\F4SE\Plugins");
                if (Directory.Exists(pluginsDir))
                {
                    var pidLogs = RecentPidLogs(pluginsDir, "FO4Relay-pid*.log");
                    files.AddRange(pidLogs);
                    // FO4RPChar's per-PID logs (chargen / menu / inventory) — needed
                    // to tell whether FO4RPChar's C++ actually loaded vs. only its
                    // replaced SWFs rendering. (Previously not uploaded.)
                    var rpLogs = RecentPidLogs(pluginsDir, "FO4RPChar-pid*.log");
                    files.AddRange(rpLogs);
                    pidLogCount = pidLogs.Length + rpLogs.Length;
                    // Our Buffout-lite crash dumps (FO4Relay-crash-pid<PID>-<n>.log),
                    // written by FO4Relay's own vectored exception handler on a CTD. With
                    // no F4SE/Buffout in this build these are the ONLY crash logs, so upload
                    // them too — this is how a REMOTE client's crash gets sent back to the host.
                    var fo4CrashLogs = Directory.GetFiles(pluginsDir, "FO4Relay-crash-pid*.log");
                    files.AddRange(fo4CrashLogs);
                    crashLogCount += fo4CrashLogs.Length;
                }
                // Loader diagnostic log (sits next to FO4RelayLoader.exe in the
                // game root) — shows DLL injection success/failure, vital when the
                // game boots vanilla. (Previously not uploaded.)
                string loaderLog = Path.Combine(gamePath, "FO4RelayLoader.log");
                if (File.Exists(loaderLog)) files.Add(loaderLog);
            }
            catch { }

            try
            {
                string docsDir = LocalTest.Folder(Environment.SpecialFolder.MyDocuments);
                string crashDir = Path.Combine(docsDir, @"My Games\Fallout4\F4SE");
                if (Directory.Exists(crashDir))
                {
                    var crashLogs = Directory.GetFiles(crashDir, "crash-*.log");
                    crashLogCount += crashLogs.Length;   // += so our FO4Relay-crash logs above are kept
                    files.AddRange(crashLogs);
                }
            }
            catch { }

            if (files.Count == 0)
            {
                UploadStatus("No logs found to upload.");
                return;
            }

            string gameDirShort = Path.GetFileName(gamePath) ?? gamePath;
            UploadStatus(string.Format("Found {0} PID logs in {1}\\Data\\F4SE\\Plugins\\, {2} crash logs. Uploading...",
                                       pidLogCount, gameDirShort, crashLogCount));

            int uploadCount = 0;
            int failedCount = 0;
            int skippedCount = 0;
            var report = new List<string>();
            report.Add(string.Format("{0:yyyy-MM-dd HH:mm:ss} session {1}: {2} file(s)", DateTime.Now, session, files.Count));
            // Newest first: this session's FO4RPChar / FO4Relay logs go before the old ones the server already has.
            files = files.Distinct().OrderByDescending(f => { try { return File.GetLastWriteTimeUtc(f); } catch { return DateTime.MinValue; } }).ToList();
            var deadline = DateTime.UtcNow.AddMinutes(UploadMaxMinutes);

            foreach (var filePath in files)
            {
                string fileName = Path.GetFileName(filePath);
                if (DateTime.UtcNow > deadline)
                {
                    skippedCount++;
                    report.Add("  " + fileName + ": not sent (time limit)");
                    continue;
                }
                long limit = IsRoutinePidLog(fileName) ? RoutineLogTailBytes : MaxUploadBytes;
                string receiptPath = LogReceiptPath(filePath);
                bool sent = false;
                for (int attempt = 1; attempt <= 2 && !sent; attempt++)
                {
                    try
                    {
                        string url = string.Format("{0}/logs/upload?file={1}&session={2}",
                            baseUrl,
                            Uri.EscapeDataString(fileName),
                            Uri.EscapeDataString(session));
                        var info = new FileInfo(filePath);
                        long length = info.Length;
                        string stamp = LogStamp(info, limit);
                        if (length == 0 || HasLogReceipt(receiptPath, stamp))
                        {
                            skippedCount++;
                            report.Add("  " + fileName + (length == 0 ? ": empty" : ": unchanged since upload"));
                            break;
                        }
                        long full;
                        byte[] data = ReadLogShared(filePath, limit, out full);
                        if (data.LongLength != Math.Min(full, limit) || data.Length == 0)
                            throw new IOException("log changed while reading");
                        string reply = RelayHttp.Post(url, data, "X-Machine", Environment.MachineName);
                        if (!LogUploadReceipt.IsMatch(reply))
                            throw new IOException("relay did not confirm the log upload");
                        sent = true;
                        try
                        {
                            info.Refresh();
                            if (full == length && info.Exists && LogStamp(info, limit) == stamp)
                                SaveLogReceipt(receiptPath, stamp);
                        }
                        catch { /* the log can rotate after the relay saved it */ }
                        uploadCount++;
                        report.Add(string.Format("  {0}: sent {1} bytes{2}", fileName, data.Length,
                                                 full > data.Length ? string.Format(" (the last part of {0})", full) : ""));
                        UploadStatus(string.Format("Uploaded {0}", fileName));
                    }
                    catch (Exception ex)
                    {
                        report.Add(string.Format("  {0}: try {1} failed ({2})", fileName, attempt, ex.Message));
                        if (attempt == 2) failedCount++;
                    }
                }
            }
            report.Add(string.Format("  done: {0} ok / {1} failed / {2} skipped", uploadCount, failedCount, skippedCount));
            try { File.AppendAllLines(LauncherFile("upload.log"), report); } catch { }

            UploadStatus(string.Format("Logs uploaded: {0} ok / {1} failed / {2} skipped.", uploadCount, failedCount, skippedCount));
        }

        // A complete save names the stored path. A duplicate receipt can also confirm
        // an identical log that the relay already removed under its retention policy.
        static readonly Regex LogUploadReceipt = new Regex(
            @"\A\s*\{\s*""saved""\s*:\s*(?:""(?:[^""\\\x00-\x1f]|\\.)+""(?:\s*,\s*""duplicate""\s*:\s*true)?|""""\s*,\s*""duplicate""\s*:\s*true\s*,\s*""trimmed""\s*:\s*true)\s*\}\s*\z");

        static string[] RecentPidLogs(string directory, string pattern)
        {
            return Directory.GetFiles(directory, pattern)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Take(2)
                .ToArray();
        }

        static bool IsRoutinePidLog(string name)
        {
            return name.StartsWith("FO4Relay-pid", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("FO4RPChar-pid", StringComparison.OrdinalIgnoreCase);
        }

        static string LogStamp(FileInfo info, long limit)
        {
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}|{1}|{2}|{3}",
                                 info.CreationTimeUtc.Ticks, info.Length, info.LastWriteTimeUtc.Ticks, limit);
        }

        static string LogReceiptPath(string file)
        {
            try
            {
                string identity = Path.GetFullPath(file);
                if (Path.DirectorySeparatorChar == '\\')
                    identity = identity.ToUpperInvariant();
                using (var sha = SHA256.Create())
                {
                    string key = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(identity))).Replace("-", "");
                    return LauncherFile(Path.Combine("log-upload-receipts", key + ".txt"));
                }
            }
            catch { return null; }
        }

        static bool HasLogReceipt(string path, string stamp)
        {
            if (path == null) return false;
            try { return File.Exists(path) && File.ReadAllText(path) == stamp; }
            catch { return false; }
        }

        static void SaveLogReceipt(string path, string stamp)
        {
            if (path == null) return;
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(temp, stamp);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch { /* a later Play can retry if writing the receipt failed */ }
            finally { try { File.Delete(temp); } catch { } }
        }

        // The window may already be closed (the upload outlives it): a status line is never worth an exception.
        void UploadStatus(string text)
        {
            try
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(() => lblStatusLine.Text = text));
            }
            catch { }
        }

        const int UploadMaxMinutes = 15;
        const long RoutineLogTailBytes = 512L * 1024;
        const long MaxUploadBytes = 45L * 1024 * 1024;   // the server takes 50 MB; a bigger log sends its LAST 45 MB

        // Reads a log even while another program still writes it (FileShare.ReadWrite; File.ReadAllBytes refused that).
        static byte[] ReadLogShared(string path, long maxBytes, out long fullLength)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                fullLength = fs.Length;
                long take = Math.Min(fullLength, maxBytes);
                fs.Seek(fullLength - take, SeekOrigin.Begin);
                var buf = new byte[take];
                int got = 0;
                while (got < take)
                {
                    int n = fs.Read(buf, got, (int)(take - got));
                    if (n <= 0) break;
                    got += n;
                }
                if (got < take) Array.Resize(ref buf, got);
                return buf;
            }
        }

    }
}
