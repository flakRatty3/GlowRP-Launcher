using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace FO4Relay
{
    // Everything the screen shows that is MEASURED:
    //  * the transfer meter: bytes really hashed / downloaded by the workers,
    //    sampled at 10 Hz into the NET TELEMETRY chart (bytes per second),
    //  * the relay probe: a TCP connect to the relay's update port every 5 s
    //    (drives the UPLINK lamp, the footer dot and the idle chart = connect time),
    //  * the DATA view (file list) and the LINK view (connection facts).
    // No new server endpoints: only /update/manifest, a bare TCP connect and the
    // website's public status.json.
    partial class LauncherForm
    {
        // ── Transfer meter (workers write, UI timer samples) ──
        long _mBytes;              // every byte moved since start (Interlocked)
        long _mDone, _mTotal;      // bytes done / expected for the running job (0 = unknown)
        volatile int _mMode;       // 0 idle, 1 verify (hashing local files), 2 download

        const int RATE_N = 300;    // 10 Hz x 30 s on the chart
        readonly List<float> _rates = new List<float>();
        readonly Stopwatch _clock = Stopwatch.StartNew();
        int _sampMode;
        long _sampBytes, _sampMs;

        void MeterBegin(int mode, long totalBytes)
        {
            Interlocked.Exchange(ref _mDone, 0);
            Interlocked.Exchange(ref _mTotal, totalBytes);
            _mMode = mode;
        }

        void MeterAdd(long n)
        {
            Interlocked.Add(ref _mBytes, n);
            Interlocked.Add(ref _mDone, n);
        }

        void MeterEnd() { _mMode = 0; }

        // Overall job progress from real byte counts, mapped into [pctFrom, pctTo].
        int MeterPct(int pctFrom, int pctTo)
        {
            long total = Interlocked.Read(ref _mTotal);
            if (total <= 0) return pctFrom;
            double f = Math.Min(1.0, Interlocked.Read(ref _mDone) / (double)total);
            return pctFrom + (int)((pctTo - pctFrom) * f);
        }

        void SampleMeter()
        {
            int mode = _mMode;
            long now = _clock.ElapsedMilliseconds;
            long bytes = Interlocked.Read(ref _mBytes);
            if (mode != _sampMode)
            {
                _sampMode = mode;
                _rates.Clear();
                _sampBytes = bytes;
                _sampMs = now;
                return;
            }
            if (mode == 0) return;
            long dt = now - _sampMs;
            if (dt < 50) return;
            _rates.Add((bytes - _sampBytes) * 1000f / dt);
            if (_rates.Count > RATE_N) _rates.RemoveAt(0);
            _sampBytes = bytes;
            _sampMs = now;
        }

        float RateLastSecond()
        {
            int n = Math.Min(10, _rates.Count);
            if (n == 0) return 0;
            float sum = 0;
            for (int i = _rates.Count - n; i < _rates.Count; i++) sum += _rates[i];
            return sum / n;
        }

        static string FmtRate(float bps)
        {
            if (bps >= 1048576f) return (bps / 1048576f).ToString("0.0", CultureInfo.InvariantCulture) + " MB/s";
            return (bps / 1024f).ToString("0", CultureInfo.InvariantCulture) + " KB/s";
        }

        static string FmtMB(long bytes, bool fine)
        {
            return (bytes / 1048576.0).ToString(fine ? "0.0" : "0", CultureInfo.InvariantCulture);
        }

        static string FmtSize(long bytes)
        {
            if (bytes < 0) return "-";
            if (bytes >= 1048576) return (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
            if (bytes >= 1024) return (bytes / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB";
            return bytes + " B";
        }

        // "4.2 MB/s · 37 / 128 MB" while a job runs, else null.
        string MeterCaption()
        {
            if (_sampMode == 0) return null;
            long done = Interlocked.Read(ref _mDone), total = Interlocked.Read(ref _mTotal);
            string s = FmtRate(RateLastSecond());
            if (total > 0)
            {
                bool fine = total < 10 * 1048576;
                s += "  ·  " + FmtMB(Math.Min(done, total), fine) + " / " + FmtMB(total, fine) + " MB";
            }
            return (_sampMode == 2 ? "DOWNLOAD  " : "VERIFY  ") + s;
        }

        // SHA-256 of a local file, counted on the meter (verify phase).
        string ComputeSha256Metered(string filePath)
        {
            using (var sha = SHA256.Create())
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            {
                var buf = new byte[1 << 20];
                int n;
                while ((n = stream.Read(buf, 0, buf.Length)) > 0)
                {
                    sha.TransformBlock(buf, 0, n, null, 0);
                    MeterAdd(n);
                }
                sha.TransformFinalBlock(buf, 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        // HTTP GET to a file, every received chunk counted on the meter.
        // onChunk runs on the worker thread after each chunk (progress reporting).
        void DownloadFileMetered(string url, string localPath, Action<long, long> onChunk)
        {
            RelayHttp.GetToFile(url, localPath, (n, got, expect) =>
            {
                MeterAdd(n);
                if (onChunk != null) onChunk(got, expect);
            });
        }

        // ── Relay probe ──
        volatile int _linkUp = -1;     // -1 not probed yet, 0 unreachable, 1 reachable
        const int PING_N = 121;        // 5 s x 120 = the last 10 minutes
        readonly List<float> _pings = new List<float>();   // ms, NaN = failed probe
        readonly object _pingLock = new object();
        DateTime _lastProbe;
        System.Threading.Timer _probeTimer;
        int _probing;
        volatile bool _closing;

        void StartLinkProbe()
        {
            _probeTimer = new System.Threading.Timer(_ => ProbeOnce(), null, 300, 5000);
        }

        void StopLinkProbe()
        {
            _closing = true;
            try { if (_probeTimer != null) _probeTimer.Dispose(); } catch { }
        }

        void ProbeOnce()
        {
            if (_closing || _mMode != 0) return;    // a running transfer already proves the link
            if (Interlocked.Exchange(ref _probing, 1) == 1) return;
            try
            {
                var sw = Stopwatch.StartNew();
                bool ok = false;
                try
                {
                    using (var c = new System.Net.Sockets.TcpClient())
                    {
                        var ar = c.BeginConnect(SERVER_HOST, UPDATE_PORT, null, null);
                        if (ar.AsyncWaitHandle.WaitOne(3000))
                        {
                            c.EndConnect(ar);
                            ok = c.Connected;
                        }
                    }
                }
                catch { ok = false; }
                float ms = (float)sw.Elapsed.TotalMilliseconds;
                lock (_pingLock)
                {
                    _pings.Add(ok ? ms : float.NaN);
                    if (_pings.Count > PING_N) _pings.RemoveAt(0);
                    _lastProbe = DateTime.Now;
                }
                _linkUp = ok ? 1 : 0;
                UiInvalidate();
            }
            finally { _probing = 0; }
        }

        void UiInvalidate()
        {
            if (_closing || !IsHandleCreated || IsDisposed) return;
            try { BeginInvoke(new Action(Invalidate)); } catch { }
        }

        // ── The chart of the CONNECTION view ──

        static float NiceTop(float v, float unit, float floor)
        {
            v = Math.Max(v * 1.15f, floor) / unit;
            double mag = Math.Pow(10, Math.Floor(Math.Log10(v)));
            double n = v / mag;
            n = n <= 1 ? 1 : n <= 2 ? 2 : n <= 5 ? 5 : 10;
            return (float)(n * mag) * unit;
        }

        // Plots the transfer rate while a job runs, otherwise the relay probe's
        // connect time. Nothing here is synthetic: no samples = a flat baseline.
        void DrawChart(Graphics g, RectangleF r, bool allowRate)
        {
            using (var pen = new Pen(Color.FromArgb(22, ACCENT), 1f))
            {
                for (int i = 0; i <= 19; i++) { float x = r.X + r.Width * i / 19f; g.DrawLine(pen, x, r.Y, x, r.Bottom); }
                for (int i = 0; i <= 5; i++) { float y = r.Y + r.Height * i / 5f; g.DrawLine(pen, r.X, y, r.Right, y); }
            }

            float[] vals;
            int cap;
            float top;
            string caption, scale;
            Color col = ACCENT;
            int mode = allowRate ? _sampMode : 0;
            if (mode != 0)
            {
                vals = _rates.ToArray();
                cap = RATE_N;
                float max = 0;
                foreach (float v in vals) if (v > max) max = v;
                top = NiceTop(max, max * 1.15f >= 1048576f ? 1048576f : 1024f, 64 * 1024f);
                caption = MeterCaption() ?? "";
                scale = "top of chart " + FmtRate(top);
            }
            else
            {
                lock (_pingLock) vals = _pings.ToArray();
                cap = PING_N;
                float max = 0, last = float.NaN;
                foreach (float v in vals) if (!float.IsNaN(v) && v > max) max = v;
                if (vals.Length > 0) last = vals[vals.Length - 1];
                top = NiceTop(max, 1f, 50f);
                if (_linkUp == 0) { caption = "Game server not reachable"; col = DANGER; }
                else if (float.IsNaN(last)) caption = "Ping: waiting for the first check";
                else caption = "Ping " + last.ToString("0", CultureInfo.InvariantCulture) + " ms";
                scale = "top of chart " + top.ToString("0", CultureInfo.InvariantCulture) + " ms";
            }

            float baseY = r.Bottom - 4, span = r.Height - 34;
            float dx = r.Width / (cap - 1);
            using (var pen = new Pen(Color.FromArgb(90, col), 1.5f)) g.DrawLine(pen, r.X, baseY, r.Right, baseY);

            var seg = new List<PointF>();
            Action flush = () =>
            {
                if (seg.Count == 1) seg.Add(new PointF(seg[0].X + 0.1f, seg[0].Y));
                if (seg.Count > 1)
                {
                    var pts = seg.ToArray();
                    using (var pen = new Pen(Color.FromArgb(34, col), 10f) { LineJoin = LineJoin.Round }) g.DrawLines(pen, pts);
                    using (var pen = new Pen(Color.FromArgb(70, col), 6f) { LineJoin = LineJoin.Round }) g.DrawLines(pen, pts);
                    using (var pen = new Pen(col, 3f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawLines(pen, pts);
                }
                seg.Clear();
            };
            for (int i = 0; i < vals.Length; i++)
            {
                float x = r.Right - (vals.Length - 1 - i) * dx;
                if (float.IsNaN(vals[i]))
                {
                    flush();
                    using (var pen = new Pen(DANGER, 2.5f)) g.DrawLine(pen, x, baseY - 9, x, baseY);
                    continue;
                }
                float f = Math.Max(0f, Math.Min(1f, vals[i] / top));
                seg.Add(new PointF(x, baseY - f * span));
            }
            flush();

            T(g, caption, F_TINY, col == DANGER ? DANGER : WHITE, r.X + 8, r.Y + 6);
            TRight(g, scale, F_TINY, SOFT, r.Right - 8, r.Y + 6);
        }

        // ── DATA view: the file list ──
        class FileRow { public string Path; public long Size = -1; public long Local = -1; }

        List<FileRow> _rows = new List<FileRow>();
        bool _rowsFromServer, _rowsLoading, _rowsHavePath;
        int _rowScroll;
        const int ROWS_VISIBLE = 12;

        // What the last PLAY sync found, per file: 1 hash ok, 2 queued,
        // 3 downloading, 4 updated, 5 failed.
        readonly Dictionary<string, int> _sync = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        static string NormRel(string rel) { return (rel ?? "").Replace('/', '\\'); }

        void SyncMark(string rel, int code) { lock (_sync) _sync[NormRel(rel)] = code; }
        void SyncClear() { lock (_sync) _sync.Clear(); }

        string InstalledGamePath()
        {
#if OWNER_TEST
            return txtPath.Text;
#else
            return CleanGame.InstallPath(txtPath.Text);
#endif
        }

        void RefreshFileRows()
        {
            if (_rowsLoading) return;
            _rowsLoading = true;
            string gamePath = InstalledGamePath();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var rows = new List<FileRow>();
                bool server = false;
                try
                {
                    string body = RelayHttp.GetString(
                        string.Format("http://{0}:{1}/update/manifest", SERVER_HOST, UPDATE_PORT), 6000);
                    foreach (var line in body.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var parts = line.Trim().Split('|');
                        if (parts.Length < 3) continue;
                        long size;
                        if (!long.TryParse(parts[2], out size)) size = -1;
                        rows.Add(new FileRow { Path = NormRel(parts[0]), Size = size });
                    }
                    server = rows.Count > 0;
                }
                catch { }
                if (!server)
                {
                    rows.Clear();
                    foreach (var f in ExpectedFiles) rows.Add(new FileRow { Path = f });
                }
                FillLocalSizes(rows, gamePath);
                // Files that still have to come down first (stable order otherwise).
                if (!string.IsNullOrEmpty(gamePath))
                {
                    var need = rows.FindAll(x => x.Local < 0 || (server && x.Size >= 0 && x.Local != x.Size));
                    rows.RemoveAll(x => need.Contains(x));
                    rows.InsertRange(0, need);
                }
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        _rowsLoading = false;
                        if (!string.Equals(gamePath, InstalledGamePath(), StringComparison.OrdinalIgnoreCase))
                        {
                            // The player chose a folder while the file list was in flight.
                            if (_view == 1) RefreshFileRows();
                            return;
                        }
                        _rows = rows;
                        _rowsFromServer = server;
                        _rowsHavePath = !string.IsNullOrEmpty(gamePath);
                        ScrollFileRows(0);
                        Invalidate();
                    }));
                }
                catch { _rowsLoading = false; }
            });
        }

        static void FillLocalSizes(List<FileRow> rows, string gamePath)
        {
            if (string.IsNullOrEmpty(gamePath)) return;
            foreach (var row in rows)
            {
                try
                {
                    var fi = new FileInfo(Path.Combine(gamePath, row.Path));
                    row.Local = fi.Exists ? fi.Length : -1;
                }
                catch { row.Local = -1; }
            }
        }

        void ScrollFileRows(int delta)
        {
            int max = Math.Max(0, _rows.Count - ROWS_VISIBLE);
            _rowScroll = Math.Max(0, Math.Min(max, _rowScroll + delta));
            InvalidateD(R_LEFT);
        }

        // pending = the file is missing, different or being fetched (amber, sorted to the top).
        string RowStatus(FileRow row, out Color c, out bool pending)
        {
            int code;
            lock (_sync) { if (!_sync.TryGetValue(row.Path, out code)) code = 0; }
            pending = code == 2 || code == 3 || code == 5;
            c = pending ? AMBER : SOFT;
            switch (code)
            {
                case 1: return "Checked, OK";
                case 2: return "Waiting for download";
                case 3: return "Downloading";
                case 4: return "Updated";
                case 5: return "Download failed";
            }
            if (!_rowsHavePath) return "No game folder";
            if (row.Local < 0) { c = AMBER; pending = true; return "Missing"; }
            if (_rowsFromServer && row.Size >= 0 && row.Local != row.Size) { c = AMBER; pending = true; return "Different from the server"; }
            return "Present";
        }

        void DrawFileList(Graphics g, RectangleF r)
        {
            Panel(g, r, "Game files", _rowsLoading ? "Reading..." : !_rowsHavePath ? "Waiting for game folder" :
                _rowsFromServer ? "Compared with the server's list" : "Checked against the built-in list");

            // missing / different files first, the rest in the list's own order
            var rows = new List<FileRow>(_rows);
            var todo = new List<FileRow>();
            var fine = new List<FileRow>();
            long pendBytes = 0;
            Color c;
            bool p;
            foreach (var row in rows)
            {
                RowStatus(row, out c, out p);
                (p ? todo : fine).Add(row);
                if (p && row.Size > 0) pendBytes += row.Size;
            }
            string sum = rows.Count == 0 ? (_rowsLoading ? "Reading the file list..." : "No file list.")
                : !_rowsHavePath ? "Select your Steam Fallout 4 folder to check these files."
                : todo.Count == 0 ? "All " + rows.Count + " files are in place."
                : todo.Count + " of " + rows.Count + " files need a download" + (pendBytes > 0 ? " (" + FmtSize(pendBytes) + ")." : ".");
            T(g, sum, F_BODY, _rowsHavePath && todo.Count == 0 ? ACCENT : AMBER, r.X + 32, r.Y + 54);
            todo.AddRange(fine);

            float cy = r.Y + 94;
            T(g, "File", F_TINY, SOFT, r.X + 32, cy);
            TRight(g, "Size", F_TINY, SOFT, r.X + 760, cy);
            T(g, "Status", F_TINY, SOFT, r.X + 800, cy);
            HLine(g, r.X + 32, r.Right - 32, cy + 24);

            float y = cy + 32;
            const float step = 23.5f;
            for (int i = _rowScroll; i < todo.Count && i < _rowScroll + ROWS_VISIBLE; i++, y += step)
            {
                var row = todo[i];
                string name = row.Path;
                if (name.Length > 60) name = "..." + name.Substring(name.Length - 57);
                string status = RowStatus(row, out c, out p);
                T(g, name, F_ROW, p ? AMBER : WHITE, r.X + 32, y);
                TRight(g, FmtSize(row.Size >= 0 ? row.Size : row.Local), F_ROW, SOFT, r.X + 760, y);
                T(g, status, F_ROW, c, r.X + 800, y);
            }
            if (todo.Count > ROWS_VISIBLE)
            {
                float trackTop = cy + 32, trackH = ROWS_VISIBLE * step;
                float th = trackH * ROWS_VISIBLE / todo.Count;
                float ty = trackTop + (trackH - th) * _rowScroll / Math.Max(1, todo.Count - ROWS_VISIBLE);
                using (var b = new SolidBrush(Color.FromArgb(60, ACCENT))) g.FillRectangle(b, r.Right - 18, trackTop, 4, trackH);
                using (var b = new SolidBrush(ACCENT)) g.FillRectangle(b, r.Right - 18, ty, 4, th);
            }
        }

        // ── LINK view: connection facts ──
        string _liPlayers = "", _liIniHost = "", _launcherNote = "";

        void RefreshLinkInfo()
        {
            string gamePath = InstalledGamePath();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                ProbeOnce();
                string ini = "FO4Relay.ini not found (not installed yet)";
                try
                {
                    string p = Path.Combine(gamePath ?? "", @"Data\F4SE\Plugins\FO4Relay.ini");
                    if (!string.IsNullOrEmpty(gamePath) && File.Exists(p))
                    {
                        ini = "FO4Relay.ini has no ServerHost";
                        foreach (var line in File.ReadAllLines(p))
                        {
                            var m = Regex.Match(line, @"^\s*ServerHost\s*=\s*(\S*)", RegexOptions.IgnoreCase);
                            if (!m.Success) continue;
                            string v = m.Groups[1].Value;
                            ini = "ServerHost=" + v + (v == SERVER_HOST ? "" : "  (not this relay)");
                            break;
                        }
                    }
                }
                catch { ini = "FO4Relay.ini could not be read"; }
                _liIniHost = ini;
                UiInvalidate();

                string players = "not available";
                try
                {
#if OWNER_TEST
                    var m = Regex.Match(OwnerTest.Status(),
#else
                    var m = Regex.Match(RelayHttp.GetString(STATUS_URL, 6000),
#endif
                                        "\"online\"\\s*:\\s*(\\d+)");
                    if (m.Success)
                        players = m.Groups[1].Value + "  (" + (LocalTest.On ? "local" : "glowrp.online") + ", " + DateTime.Now.ToString("HH:mm") + ")";
                }
                catch { }
                _liPlayers = players;
                UiInvalidate();
            });
        }

        void DrawLinkInfo(Graphics g, RectangleF r)
        {
            Panel(g, r, "Connection", null);

            float[] pings;
            DateTime at;
            lock (_pingLock) { pings = _pings.ToArray(); at = _lastProbe; }
            int ok = 0, bad = 0;
            float sum = 0, min = float.MaxValue, max = 0, last = float.NaN;
            foreach (float v in pings)
            {
                if (float.IsNaN(v)) { bad++; continue; }
                ok++; sum += v; if (v < min) min = v; if (v > max) max = v;
            }
            if (pings.Length > 0) last = pings[pings.Length - 1];
            string checkedAt = at == default(DateTime) ? "" : "  (checked " + at.ToString("HH:mm:ss") + ")";
            string status = _linkUp == 1 ? "Online" + checkedAt : _linkUp == 0 ? "Not reachable" + checkedAt : "Checking...";
            Color sc = _linkUp == 1 ? ACCENT : _linkUp == 0 ? DANGER : SOFT;
            string inv = "0";
            string ping = ok == 0 ? "no answer yet"
                : (float.IsNaN(last) ? "lost" : last.ToString(inv, CultureInfo.InvariantCulture) + " ms")
                  + "   (average " + (sum / ok).ToString(inv, CultureInfo.InvariantCulture)
                  + ", lowest " + min.ToString(inv, CultureInfo.InvariantCulture)
                  + ", highest " + max.ToString(inv, CultureInfo.InvariantCulture)
                  + ", lost " + bad + " of " + pings.Length + ")";

            string[] keys = { "Game server", "Status", "Ping", "Players online", "Launcher version" };
            string[] vals = { "Glow RP", status, ping,
                              _liPlayers.Length > 0 ? _liPlayers : "asking...",
                              Application.ProductVersion + (_launcherNote.Length > 0 ? "  \u00B7  " + _launcherNote : "") };
            float y = r.Y + 58;
            for (int i = 0; i < keys.Length; i++, y += 31)
            {
                T(g, keys[i], F_LABEL, SOFT, r.X + 32, y);
                T(g, vals[i], F_BODY, i == 1 ? sc : WHITE, r.X + 270, y - 1);
            }
            DrawChart(g, new RectangleF(r.X + 32, r.Y + 226, r.Width - 64, 160), false);
            // for support only
            T(g, "For support: " + SERVER_HOST + "  \u00B7  game UDP " + GAME_PORT + "  \u00B7  updates TCP " + UPDATE_PORT +
                 (_liIniHost.Length > 0 ? "  \u00B7  game file " + _liIniHost : ""), F_TINY, SOFT, r.X + 32, r.Bottom - 34);
        }

        // ── Sample data for --screenshot only (never used by a real run) ──

        void FillSamplePing()
        {
            var rnd = new Random(7);
            lock (_pingLock)
            {
                _pings.Clear();
                for (int i = 0; i < PING_N; i++)
                    _pings.Add(41 + (float)rnd.NextDouble() * 9 + (i % 37 == 20 ? 30 : 0));
                _lastProbe = new DateTime(2026, 11, 22, 3, 12, 40);
            }
        }

        void FillSamplePingDown()
        {
            FillSamplePing();
            lock (_pingLock)
                for (int i = PING_N - 14; i < PING_N; i++) _pings[i] = float.NaN;
        }

        void FillSampleDownload()
        {
            var rnd = new Random(11);
            _rates.Clear();
            float v = 3.6f;
            for (int i = 0; i < RATE_N; i++)
            {
                v += ((float)rnd.NextDouble() - 0.5f) * 0.9f;
                v = Math.Max(1.2f, Math.Min(5.6f, v));
                float dip = (i > 150 && i < 172) ? 0.35f : 1f;
                _rates.Add(v * dip * 1048576f);
            }
            _sampMode = 2;
            _mDone = 87L * 1048576;
            _mTotal = 233L * 1048576;
        }

        void BuildSampleRows(string gamePath)
        {
            var rows = new List<FileRow>();
            foreach (var f in ExpectedFiles) rows.Add(new FileRow { Path = f });
            FillLocalSizes(rows, gamePath);
            _rows = rows;
            _rowsFromServer = false;
            _rowsHavePath = true;
        }

        void FillSampleLink()
        {
            _liPlayers = "128";
            _liIniHost = "ServerHost=" + SERVER_HOST;
            _launcherNote = "up to date";
        }
    }
}
