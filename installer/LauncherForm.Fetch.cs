using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading;

namespace FO4Relay
{
    // 2026-12-04 (downloads): parallel, verified downloads for the install and PLAY sync.
    //
    // What a player gets: DlWorkers files at a time (default 6), one kept connection per worker, gzip on the wire
    // when the relay offers it, every file's sha256 checked as it is written (a mismatch is retried, then the
    // source is refused), the download server of the player's choice tried first (DownloadServers.cs; list in
    // update_mirrors.json on the relay) and the main source as the fallback. Files that still fail are retried one
    // at a time at the end.
    //
    // Settings: %LOCALAPPDATA%\GlowRP\launcher.ini, [Download] section optional, keys (defaults = the fast path):
    //     Workers=6      1..8. Workers=1 = one file at a time, like 1.4.x
    //     Gzip=1         0 = never ask for gzip
    //     KeepAlive=1    0 = one connection per file, like 1.4.x
    //     Mirror=1       0 = never ask the relay for a server list (everything from the main source)
    //     Server=auto    auto = the server with the best quick test, or a server id (us, eu, aus)
    // Workers=1 Gzip=0 KeepAlive=0 Mirror=0 is the 1.4.x transfer (plus the sha256 check).
    partial class LauncherForm
    {
        int DlWorkers = 6;
        bool DlGzip = true;
        bool DlKeepAlive = true;
        bool DlMirror = true;

        volatile string _fetchName = "";
        int _fetchDone, _fetchTotal;

        string DlServerPick = DownloadServers.Auto;
        volatile DownloadServers _dlServers;        // null until the list was read once

        static string LauncherIniPath()
        {
            return Path.Combine(LocalTest.Folder(Environment.SpecialFolder.LocalApplicationData),
                                "GlowRP", "launcher.ini");
        }

        // ── What the window needs to draw the server picker and the download bar ──
        public sealed class DownloadServerView
        {
            public string Id, Label, State;      // State: "34 ms", "No answer", ...
            public bool Enabled, Selected;       // Selected = the one downloads start with
            public int PingMs;                   // -1 = not measured
        }

        public sealed class DownloadView
        {
            public DownloadServerView[] Servers;
            public bool Automatic;               // the player left the choice to the quick test
            public bool Active;                  // a download is running
            public int Percent;                  // 0..100
            public float BytesPerSecond;
            public int EtaSeconds;               // -1 = unknown
            public string File;                  // the file being fetched right now
        }

        // A snapshot for painting. Call on the UI thread (it reads the meter the UI timer samples).
        public DownloadView GetDownloadView()
        {
            var ds = _dlServers;
            var servers = new List<DownloadServerView>();
            if (ds != null)
                foreach (var s in ds.All)
                    servers.Add(new DownloadServerView
                    {
                        Id = s.Id, Label = s.Label, State = s.State, Enabled = s.Enabled,
                        Selected = s.Enabled && s.Id == ds.ActiveId, PingMs = s.PingMs,
                    });
            bool active = _mMode == 2;
            long total = Interlocked.Read(ref _mTotal), done = Interlocked.Read(ref _mDone);
            float rate = active ? RateLastSecond() : 0f;
            return new DownloadView
            {
                Servers = servers.ToArray(),
                Automatic = (ds != null ? ds.Pick : DlServerPick) == DownloadServers.Auto,
                Active = active,
                Percent = active ? MeterPct(0, 100) : 0,
                BytesPerSecond = rate,
                EtaSeconds = active && rate > 1f && total > done ? (int)((total - done) / rate) : -1,
                File = active ? (_fetchName ?? "") : "",
            };
        }

        // The player's choice: a server id, or DownloadServers.Auto. Remembered in launcher.ini; used by the next download.
        public void SelectDownloadServer(string id)
        {
            DlServerPick = (id ?? "").Trim().ToLowerInvariant();
            try { DownloadServers.SavePick(LauncherIniPath(), DlServerPick); } catch { /* the choice still holds for this run */ }
            var ds = _dlServers;
            if (ds != null) ds.SetPick(DlServerPick);
            LocalTest.Trace("pick " + DlServerPick + " -> starts with " + (ds != null ? ds.ActiveId : "?"));
        }

        // Reads the server list and runs the quick test (about 1.5 s at most). Worker thread only. Never throws.
        public void RefreshDownloadServers(string baseUrl)
        {
            string body = "";
            if (DlMirror)
            {
                try { body = RelayHttp.GetString(baseUrl + "/update/mirrors", 5000); } catch { }
            }
            var ds = DownloadServers.Parse(baseUrl, body, DlServerPick);
            if (ds.All.FindAll(s => s.Enabled).Count > 1) ds.Probe();
            _dlServers = ds;
            LocalTest.Trace("servers tested -> starts with " + ds.ActiveId);
        }

        sealed class FetchItem
        {
            public string Rel, Local, Sha;
            public long Size;
            public bool Ok;
            public string Err = "";
        }

        void LoadDownloadSettings()
        {
            try
            {
                string path = LauncherIniPath();
                if (!File.Exists(path)) return;
                bool inDownload = false;
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                    if (line[0] == '[')
                    {
                        inDownload = line.Equals("[Download]", StringComparison.OrdinalIgnoreCase);
                        continue;
                    }
                    if (!inDownload) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    int n;
                    switch (k)
                    {
                        case "workers": if (int.TryParse(v, out n)) DlWorkers = Math.Max(1, Math.Min(8, n)); break;
                        case "gzip": DlGzip = FlagValue(v, DlGzip); break;
                        case "keepalive": DlKeepAlive = FlagValue(v, DlKeepAlive); break;
                        case "mirror": DlMirror = FlagValue(v, DlMirror); break;
                        case "server":
                            string id = v.ToLowerInvariant();
                            DlServerPick = DownloadServers.IsRegionId(id) ? id : DownloadServers.Auto;
                            break;
                    }
                }
            }
            catch { /* a bad settings file keeps the defaults */ }
        }

        static bool FlagValue(string v, bool def)
        {
            v = (v ?? "").Trim().ToLowerInvariant();
            if (v == "1" || v == "true" || v == "on" || v == "yes") return true;
            if (v == "0" || v == "false" || v == "off" || v == "no") return false;
            return def;
        }

        // Downloads the plan: identical content (same sha256) is fetched once and copied to its twins afterwards.
        // updated / errors get the relative paths. pctNow() / report(pct, name) drive the meter and the status line.
        void RunDownloads(List<FetchItem> plan, string baseUrl, Func<int> pctNow, Action<int, string> report,
                          List<string> updated, List<string> errors)
        {
            RefreshDownloadServers(baseUrl);
            var servers = _dlServers;
            var first = new Dictionary<string, FetchItem>(StringComparer.OrdinalIgnoreCase);
            var fetch = new List<FetchItem>();
            var twins = new List<FetchItem>();
            foreach (var d in plan)
            {
                if (d.Sha.Length == 0 || !first.ContainsKey(d.Sha))
                {
                    if (d.Sha.Length > 0) first[d.Sha] = d;
                    fetch.Add(d);
                }
                else twins.Add(d);
            }

            FetchAll(fetch, servers, pctNow, report);

            // twins: copy the fetched bytes; a twin whose source failed is fetched on its own
            var again = new List<FetchItem>();
            foreach (var d in twins)
            {
                var src = first[d.Sha];
                if (!src.Ok) { again.Add(d); continue; }
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(d.Local));
                    string tmp = d.Local + CleanGame.DownloadSuffix;
                    File.Delete(tmp);
                    File.Copy(src.Local, tmp);
                    ReplaceDownloadedFile(tmp, d.Local);
                    d.Ok = true;
                }
                catch (Exception ex) { d.Err = ex.Message; }
            }
            if (again.Count > 0) FetchAll(again, servers, pctNow, report);

            foreach (var d in plan)
            {
                if (d.Ok) { updated.Add(d.Rel); SyncMark(d.Rel, 4); }
                else
                {
                    errors.Add(string.Format("{0}: {1}", d.Rel, d.Err));
                    SyncMark(d.Rel, 5);
                }
            }
        }

        // Fetches every item with DlWorkers threads, then retries the failed ones one at a time.
        void FetchAll(List<FetchItem> items, DownloadServers servers, Func<int> pctNow, Action<int, string> report)
        {
            if (items.Count == 0) return;
            _fetchDone = 0;
            _fetchTotal = items.Count;
            int workers = Math.Max(1, Math.Min(DlWorkers, items.Count));
            var queue = new Queue<FetchItem>(items);
            var qlock = new object();
            long[] lastReport = { 0L };
            Action<int> bytes = n => ReportThrottled(lastReport, pctNow, report);

            var threads = new List<Thread>();
            for (int w = 0; w < workers; w++)
            {
                var t = new Thread(() =>
                {
                    using (var sess = new RelayHttp.Session())
                    {
                        for (;;)
                        {
                            FetchItem it;
                            lock (qlock)
                            {
                                if (queue.Count == 0) break;
                                it = queue.Dequeue();
                            }
                            FetchOne(it, sess, servers, bytes);
                            Interlocked.Increment(ref _fetchDone);
                        }
                    }
                }) { IsBackground = true, Name = "dl-" + w };
                threads.Add(t);
                t.Start();
            }
            foreach (var t in threads) t.Join();

            var failed = items.FindAll(i => !i.Ok);
            if (failed.Count > 0 && workers > 1)
            {
                // fallback: one file at a time on one connection (the 1.4.x path) for whatever failed in parallel
                using (var sess = new RelayHttp.Session())
                {
                    foreach (var it in failed)
                    {
                        it.Err = "";
                        FetchOne(it, sess, servers, bytes);
                    }
                }
            }
        }

        void ReportThrottled(long[] lastTick, Func<int> pctNow, Action<int, string> report)
        {
            long now = _clock.ElapsedMilliseconds;
            long last = Interlocked.Read(ref lastTick[0]);
            if (now - last < 120) return;
            if (Interlocked.CompareExchange(ref lastTick[0], now, last) != last) return;
            int pct;
            try { pct = pctNow(); } catch { pct = 0; }
            report(pct, _fetchName ?? "");
        }

        // One file: the bytes go to a side file and become the file only when their sha256 is the manifest's.
        static void ReplaceDownloadedFile(string temporary, string destination)
        {
            if (File.Exists(destination)) File.Replace(temporary, destination, null);
            else File.Move(temporary, destination);
        }

        void FetchOne(FetchItem it, RelayHttp.Session sess, DownloadServers servers, Action<int> bytes)
        {
            _fetchName = it.Rel;
            SyncMark(it.Rel, 3);
            var errs = new List<string>();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(it.Local));
                string tmp = it.Local + CleanGame.DownloadSuffix;
                File.Delete(tmp);
                Action<int> meter = n =>
                {
                    // a dropped source hands its bytes back (n < 0): the next source counts the file again
                    if (n > 0) { MeterAdd(n); bytes(n); }
                    else Interlocked.Add(ref _mDone, n);
                };
                string from = servers.Fetch(it.Rel, it.Sha, tmp, sess, DlGzip, meter, errs);
                LocalTest.Trace("file " + it.Rel + " from " + (from ?? "nowhere") + (errs.Count > 0 ? " after: " + string.Join(" | ", errs) : ""));
                if (from != null)
                {
                    ReplaceDownloadedFile(tmp, it.Local);
                    it.Ok = true;
                }
                else it.Err = errs.Count > 0 ? string.Join(" | ", errs) : "download failed";
            }
            catch (Exception ex)
            {
                it.Err = ex.Message;
            }
            finally
            {
                if (!it.Ok) SyncMark(it.Rel, 5);
            }
        }

        // Hashes the local copy of every manifest line, up to 4 threads. "" = no local file (or unreadable).
        string[] HashLocalAll(string[] lines, string gamePath, Func<int> pctNow, Action<int, string> report)
        {
            var hashes = new string[lines.Length];
            int next = -1;
            long[] lastReport = { 0L };
            int workers = Math.Max(1, Math.Min(Math.Min(DlWorkers, 4), lines.Length));
            var threads = new List<Thread>();
            for (int w = 0; w < workers; w++)
            {
                var t = new Thread(() =>
                {
                    for (;;)
                    {
                        int i = Interlocked.Increment(ref next);
                        if (i >= lines.Length) break;
                        hashes[i] = "";
                        var parts = lines[i].Trim().Split('|');
                        if (parts.Length >= 3)
                        {
                            string rel = parts[0];
                            string local = Path.Combine(gamePath, rel.Replace('/', '\\'));
                            try
                            {
                                if (File.Exists(local)) hashes[i] = ComputeSha256Metered(local);
                            }
                            catch { hashes[i] = ""; }
                            _fetchName = rel;
                        }
                        ReportThrottled(lastReport, pctNow, report);
                    }
                }) { IsBackground = true, Name = "hash-" + w };
                threads.Add(t);
                t.Start();
            }
            foreach (var t in threads) t.Join();
            return hashes;
        }
    }
}
