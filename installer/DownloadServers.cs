using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace FO4Relay
{
    // 2026-12-21: the download servers. They only hand out files; everybody plays on the one game server.
    //
    // The list comes from the main source (GET /update/mirrors, key "servers", see relay_updatefetch.py). A relay
    // without it uses US as the main source. The manifest (names, sizes, sha256) is always read from the
    // main source and every file is checked against it, so a broken or outdated server can only cost time: the file
    // then comes from the next server, and last from the main source.
    sealed class DlServer
    {
        public string Id = "", Label = "", Note = "";
        public bool Enabled;
        public bool GzObjects;                           // true: z/<sha256> gzip objects; false: o/<sha256>, gzip over HTTP
        public List<string> Urls = new List<string>();   // none = the main source itself
        public int PingMs = -1;                          // quick test: connect + a small file; -1 = not measured / no answer
        public string State = "";
        internal int FailsInARow;

        public bool IsMain { get { return Urls.Count == 0; } }
        internal bool Benched { get { return FailsInARow >= DownloadServers.BenchAfter; } }
    }

    sealed class DownloadServers
    {
        public const string Auto = "auto";
        const string PrimaryId = "us", OceId = "aus";
        static readonly string[] RegionIds = { PrimaryId, "eu", OceId };
        static readonly string[] RegionLabels = { "US", "EU", "OCE" };
        public const int ProbeBudgetMs = 1500;
        internal const int BenchAfter = 3;               // failed files in a row before a server sits out the rest of the run

        public readonly List<DlServer> All = new List<DlServer>();
        public readonly string MainBase;
        public string Pick = Auto;                       // "auto" or a server id (launcher.ini [Download] Server=)
        public string ActiveId = PrimaryId;                   // the server tried first

        DownloadServers(string mainBase) { MainBase = mainBase; }

        public static bool IsRegionId(string id) { return Array.IndexOf(RegionIds, id) >= 0; }

        static readonly Regex ServerRe = new Regex(
            "\\{\\s*\"id\"\\s*:\\s*\"([a-z0-9]{1,8})\"\\s*,\\s*\"label\"\\s*:\\s*\"([^\"\\\\]{0,24})\"\\s*,\\s*" +
            "\"enabled\"\\s*:\\s*(true|false)\\s*,\\s*\"note\"\\s*:\\s*\"([^\"\\\\]{0,80})\"\\s*,\\s*" +
            "\"gz\"\\s*:\\s*(true|false)\\s*,\\s*\"urls\"\\s*:\\s*\\[([^\\]]{0,1200})\\]");
        static readonly Regex UrlRe = new Regex("\"(https?://[A-Za-z0-9._~:/\\-]{1,300})\"");
        static readonly Regex OldMirrorRe = new Regex(
            "\"base\"\\s*:\\s*\"(https?://[A-Za-z0-9._~:/\\-]{1,300})\"\\s*,\\s*\"gzip\"\\s*:\\s*(true|false)");

        // body = the answer of GET /update/mirrors ("" = 404 / no answer / mirrors switched off in launcher.ini).
        public static DownloadServers Parse(string mainBase, string body, string pick)
        {
            var ds = new DownloadServers(mainBase);
            body = body ?? "";
            foreach (Match m in ServerRe.Matches(body))
            {
                string id = m.Groups[1].Value;
                int region = Array.IndexOf(RegionIds, id);
                if (region < 0 || ds.Find(id) != null) continue;
                var s = new DlServer
                {
                    Id = id, Label = RegionLabels[region], Enabled = m.Groups[3].Value == "true",
                    Note = m.Groups[4].Value, GzObjects = m.Groups[5].Value == "true",
                };
                if (s.Enabled)
                    foreach (Match u in UrlRe.Matches(m.Groups[6].Value))
                    {
                        string b = u.Groups[1].Value.TrimEnd('/');
                        if (b.Contains("..") || s.Urls.Count >= 3) continue;
                        Uri uri;
                        if (id == OceId && (!Uri.TryCreate(b, UriKind.Absolute, out uri) || uri.Host.Length == 0))
                            continue;
                        s.Urls.Add(b);
                    }
                if (id == OceId && s.Enabled && s.Urls.Count == 0)
                {
                    s.Enabled = false;
                    s.Note = "Not available";
                }
                s.State = s.Enabled ? "" : (s.Note.Length > 0 ? s.Note : "Not available");
                ds.All.Add(s);
            }
            if (ds.All.Count == 0)
            {
                // a relay from before the picker: one server, with its CDN mirrors (if any) in front of the main source
                var us = new DlServer { Id = PrimaryId, Label = RegionLabels[0], Enabled = true };
                foreach (Match m in OldMirrorRe.Matches(body))
                {
                    string b = m.Groups[1].Value.TrimEnd('/');
                    if (b.Contains("..") || us.Urls.Count >= 3) continue;
                    us.Urls.Add(b);
                    us.GzObjects = m.Groups[2].Value == "true";
                }
                ds.All.Add(us);
            }
            for (int i = 0; i < RegionIds.Length; i++)
                if (ds.Find(RegionIds[i]) == null)
                    ds.All.Add(new DlServer { Id = RegionIds[i], Label = RegionLabels[i], State = "Not available" });
            ds.All.Sort((a, b) => Array.IndexOf(RegionIds, a.Id).CompareTo(Array.IndexOf(RegionIds, b.Id)));
            ds.SetPick(pick);
            return ds;
        }

        // "auto" or a server id; an unknown or disabled id counts as automatic.
        public void SetPick(string pick)
        {
            pick = (pick ?? "").Trim().ToLowerInvariant();
            var picked = Find(pick);
            Pick = picked != null && picked.Enabled ? pick : Auto;
            Choose();
        }

        // Never throws: no answer uses the main source.
        public static DownloadServers Load(string mainBase, bool askRelay, string pick)
        {
            string body = "";
            if (askRelay)
            {
                try { body = RelayHttp.GetString(mainBase + "/update/mirrors", 5000); } catch { }
            }
            return Parse(mainBase, body, pick);
        }

        public DlServer Find(string id)
        {
            foreach (var s in All) if (s.Id == id) return s;
            return null;
        }

        string ProbeUrl(DlServer s)
        {
            return s.IsMain ? MainBase + "/launcher/manifest" : s.Urls[0] + "/ping";
        }

        // Quick test of every enabled server, in parallel, at most ProbeBudgetMs in all. Call on a worker thread.
        public void Probe()
        {
            var live = All.FindAll(s => s.Enabled);
            var ms = new int[live.Count];
            var threads = new List<Thread>();
            for (int i = 0; i < live.Count; i++)
            {
                int k = i;
                string url = ProbeUrl(live[i]);
                ms[k] = -1;
                var t = new Thread(() =>
                {
                    try
                    {
                        var sw = Stopwatch.StartNew();
                        if (RelayHttp.GetString(url, ProbeBudgetMs).Length > 0)
                            Interlocked.Exchange(ref ms[k], (int)Math.Max(1, sw.ElapsedMilliseconds));
                    }
                    catch { }
                }) { IsBackground = true, Name = "dlprobe-" + live[i].Id };
                threads.Add(t);
                t.Start();
            }
            var budget = Stopwatch.StartNew();
            foreach (var t in threads) t.Join((int)Math.Max(1, ProbeBudgetMs - budget.ElapsedMilliseconds));
            for (int i = 0; i < live.Count; i++)
            {
                int v = Interlocked.CompareExchange(ref ms[i], -1, -1);     // a late answer is not counted
                live[i].PingMs = v <= ProbeBudgetMs ? v : -1;
                live[i].State = live[i].PingMs > 0 ? live[i].PingMs + " ms" : "No answer";
            }
            Choose();
        }

        // The picked server; on automatic the enabled one with the best quick test (untested = the main source).
        void Choose()
        {
            DlServer best = Pick == Auto ? null : Find(Pick);
            if (best == null)
                foreach (var s in All)
                    if (s.Enabled && s.PingMs > 0 && (best == null || s.PingMs < best.PingMs)) best = s;
            if (best == null) best = All.Find(s => s.Enabled && s.IsMain);
            ActiveId = best != null ? best.Id : PrimaryId;
        }

        // The mirror servers to try before the main source, in order: the active one, then the others by quick test.
        // Disabled servers and ones that failed BenchAfter files in a row are never in it. When the active server IS
        // the main source the list is empty: the main source is asked directly.
        public List<DlServer> MirrorOrder()
        {
            var order = new List<DlServer>();
            var active = Find(ActiveId);
            if (active == null || active.IsMain) return order;
            var rest = All.FindAll(s => s.Enabled && !s.IsMain && !s.Benched && s != active);
            rest.Sort((a, b) => (a.PingMs > 0 ? a.PingMs : int.MaxValue).CompareTo(b.PingMs > 0 ? b.PingMs : int.MaxValue));
            if (active.Enabled && !active.Benched) order.Add(active);
            order.AddRange(rest);
            return order;
        }

        // Downloads one manifest file into tmp: each mirror server in order, then the main source (twice). The bytes
        // count only when their sha256 is the manifest's. onBytes(+n) while reading, onBytes(-n) when a source is
        // dropped (the progress meter). Returns the id of the server that delivered it, or null (errs says why).
        public string Fetch(string rel, string sha, string tmp, RelayHttp.Session sess, bool httpGzip,
                            Action<int> onBytes, List<string> errs)
        {
            if (sha.Length > 0)
            {
                foreach (var s in MirrorOrder())
                {
                    bool ok = false;
                    foreach (string b in s.Urls)
                    {
                        string url = b + (s.GzObjects ? "/z/" : "/o/") + sha;
                        ok = TryOne(url, sha, tmp, sess, s.GzObjects, !s.GzObjects && httpGzip, onBytes, errs, s.Id);
                        if (ok) break;
                    }
                    if (ok) { Interlocked.Exchange(ref s.FailsInARow, 0); return s.Id; }
                    if (Interlocked.Increment(ref s.FailsInARow) == BenchAfter) s.State = "Not answering, skipped";
                }
            }
            string vurl = MainBase + "/update/file?path=" + Uri.EscapeDataString(rel);
            for (int attempt = 0; attempt < 2; attempt++)
                if (TryOne(vurl, sha, tmp, sess, false, httpGzip, onBytes, errs, "main")) return "main";
            return null;
        }

        static bool TryOne(string url, string sha, string tmp, RelayHttp.Session sess, bool gzBody, bool acceptGzip,
                           Action<int> onBytes, List<string> errs, string label)
        {
            int counted = 0;
            try
            {
                string got = RelayHttp.GetFile(url, tmp, sess, acceptGzip, gzBody, n =>
                {
                    counted += n;
                    if (onBytes != null) onBytes(n);
                });
                if (sha.Length > 0 && !string.Equals(got, sha, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("sha256 does not match the manifest");
                return true;
            }
            catch (Exception ex)
            {
                errs.Add(label + ": " + ex.Message);
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                if (counted > 0 && onBytes != null) onBytes(-counted);
                return false;
            }
        }

        // launcher.ini: sets [Download] Server=<id>, every other line kept.
        public static void SavePick(string iniPath, string id)
        {
            var lines = new List<string>(File.Exists(iniPath) ? File.ReadAllLines(iniPath) : new string[0]);
            int section = -1, end = lines.Count;
            for (int i = 0; i < lines.Count; i++)
            {
                string l = lines[i].Trim();
                if (l.Length == 0 || l[0] != '[') continue;
                if (section >= 0) { end = i; break; }
                if (l.Equals("[Download]", StringComparison.OrdinalIgnoreCase)) section = i;
            }
            if (section < 0)
            {
                lines.Add("[Download]");
                section = lines.Count - 1;
                end = lines.Count;
            }
            int at = -1;
            for (int i = section + 1; i < end; i++)
                if (lines[i].TrimStart().StartsWith("server", StringComparison.OrdinalIgnoreCase) &&
                    lines[i].Split('=')[0].Trim().Equals("server", StringComparison.OrdinalIgnoreCase)) at = i;
            if (at >= 0) lines[at] = "Server=" + id;
            else lines.Insert(section + 1, "Server=" + id);
            Directory.CreateDirectory(Path.GetDirectoryName(iniPath));
            File.WriteAllLines(iniPath, lines.ToArray());
        }
    }
}
