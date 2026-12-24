using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace FO4Relay
{
    // The whole window is ONE painted surface: the artwork + logo (LauncherForm.Skin.cs) and everything live, drawn
    // here. The layout is written in the design's logical pixels (1180 x 740, "mock px"); M() / MK() turn them into
    // design units (1581 wide, kept so the FILES / CONNECTION lists keep their measures) and S maps those to the
    // screen: 1180 x 740 at 100 % display scaling, larger on scaled displays, smaller on small screens.
    partial class LauncherForm
    {
        const int DW = 1581, DH = 991;
        const float BASE_SCALE = 0.7464f;
        float S = BASE_SCALE;
        int _cw, _ch;

        const float K = DW / 1180f;
        static RectangleF M(float x, float y, float w, float h) { return new RectangleF(x * K, y * K, w * K, h * K); }
        static float MK(float v) { return v * K; }

        static readonly RectangleF R_LEFT   = M(40, 146, 1100, 330);      // FILES list / CONNECTION facts
        static readonly RectangleF R_LOWER  = M(40, 490, 1100, 199);      // FILES: game folder; CONNECTION: download servers
        static readonly RectangleF R_MAIN   = M(43.5f, 286.5f, 425.5f, 95.5f);
        static readonly RectangleF R_DL     = M(40, 495.5f, 720, 193.5f);
        static readonly RectangleF R_NEWS   = M(780, 495.5f, 360, 193.5f);
        static RectangleF CardRect(int i) { return M(64 + i * 230, 589, 212, 73); }
        const float TITLE_H = 110 * K;      // the window is dragged by the header

        static readonly Color WHITE = Color.FromArgb(244, 248, 244);
        static readonly Color SOFT  = Color.FromArgb(190, 205, 202);      // secondary text on the artwork
        static readonly Color DIM   = Color.FromArgb(120, 138, 134);      // disabled text
        static readonly Color WARN  = Color.FromArgb(255, 150, 158);      // error sentence: readable on the artwork
        static readonly Color INK   = Color.FromArgb(8, 14, 6);           // text on the lime button

        // Fonts: Bahnschrift (the SemiCondensed cut matches the design's widths) for headings and buttons, Segoe UI for
        // the rest; both ship with Windows 10+.
        // Pixel-unit fonts so they scale with the layout transform. Never disposed.
        static string PickFamily(params string[] names)
        {
            foreach (var n in names)
            {
                try { using (var ff = new FontFamily(n)) return ff.Name; } catch { }
            }
            return FontFamily.GenericSansSerif.Name;
        }
        static readonly string FAM_HEAD = PickFamily("Bahnschrift SemiCondensed", "Bahnschrift Condensed", "Bahnschrift", "Segoe UI", "Arial");
        static readonly string FAM_TEXT = PickFamily("Segoe UI", "Arial");
        static readonly string FAM_SEMI = PickFamily("Segoe UI Semibold", "Segoe UI", "Arial");
        static Font Head(float mockPx) { return new Font(FAM_HEAD, mockPx * K, FontStyle.Bold, GraphicsUnit.Pixel); }
        static Font Txt(float mockPx) { return new Font(FAM_TEXT, mockPx * K, FontStyle.Regular, GraphicsUnit.Pixel); }
        static Font Semi(float mockPx) { return new Font(FAM_SEMI, mockPx * K, FontStyle.Regular, GraphicsUnit.Pixel); }
        static Font Bold(float mockPx) { return new Font(FAM_TEXT, mockPx * K, FontStyle.Bold, GraphicsUnit.Pixel); }

        // Lists of the FILES / CONNECTION views (design px).
        static Font Px(float px, bool semi) { return new Font(semi ? FAM_SEMI : FAM_TEXT, px, FontStyle.Regular, GraphicsUnit.Pixel); }
        static readonly Font F_TINY  = Px(17f, true);
        static readonly Font F_LABEL = Px(19.5f, true);
        static readonly Font F_HEAD  = new Font(FAM_HEAD, 30f, FontStyle.Bold, GraphicsUnit.Pixel);
        static readonly Font F_BODY  = Px(21f, false);
        static readonly Font F_ROW   = Px(19f, false);

        static readonly Font F_TAB    = Head(22f);
        static readonly Font F_LABELH = Head(19f);     // GAME SERVER
        static readonly Font F_STATE  = Bold(16f);
        static readonly Font F_PLAY   = Head(74f);
        static readonly Font F_WORK   = Head(43f);     // UPDATING, CHECKING, 68 %
        static readonly Font F_LINE   = Txt(16f);
        static readonly Font F_LINEB  = Bold(16f);
        static readonly Font F_TITLE  = Head(26f);     // panel titles
        static readonly Font F_SUB    = Txt(16f);
        static readonly Font F_CODE   = Head(24f);
        static readonly Font F_META   = Txt(14.5f);
        static readonly Font F_DATE   = Head(17f);
        static readonly Font F_NEWS   = Txt(16f);
        static readonly Font F_VER    = Txt(13f);
        static readonly Font F_BTN    = Head(19f);
        static readonly Font F_SMBTN  = Head(16f);
        static readonly Font F_PATH   = Txt(15f);

        static readonly StringFormat SF_LINE = MakeSf(false);
        static readonly StringFormat SF_WRAP = MakeSf(true);
        static readonly StringFormat SF_ELL = MakeEll();
        static StringFormat MakeSf(bool wrap)
        {
            var sf = new StringFormat(StringFormat.GenericTypographic);
            sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
            if (wrap) sf.Trimming = StringTrimming.EllipsisCharacter;
            else sf.FormatFlags |= StringFormatFlags.NoWrap;
            return sf;
        }
        static StringFormat MakeEll()
        {
            var sf = new StringFormat(StringFormat.GenericTypographic);
            sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
            sf.Trimming = StringTrimming.EllipsisCharacter;
            return sf;
        }

        int _view;            // 0 HOME, 1 FILES, 2 CONNECTION
        float _shakeDx;       // error shake of the main button
        bool _dragging;
        Point _dragCursor, _dragLoc;
        MetalButton _pressed;
        MetalButton _focus;   // keyboard focus (Tab); null until Tab is used

        // GlowRP.manifest opts both launcher entry points into per-monitor DPI
        // before any HWND exists. The entire borderless form uses this same
        // scale for painting and hit testing, with WinForms autoscaling off.
        [DllImport("user32.dll")]
        static extern uint GetDpiForWindow(IntPtr hwnd);

        static float ScaleForDisplay(float dpi, Rectangle area)
        {
            float fit = Math.Min((area.Width - 24f) / DW, (area.Height - 24f) / DH);
            return Math.Min(BASE_SCALE * dpi / 96f, Math.Max(0.1f, fit));
        }

        void FitToDisplay(float dpi, Rectangle suggested, bool center)
        {
            Rectangle area = Screen.GetWorkingArea(suggested);
            float scale = ScaleForDisplay(dpi, area);
            int width = (int)Math.Round(DW * scale), height = (int)Math.Round(DH * scale);
            if (_cw != width || _ch != height) ResetBackground();
            _cw = width;
            _ch = height;
            S = scale;
            int left = center ? area.Left + (area.Width - width) / 2 : suggested.Left;
            int top = center ? area.Top + (area.Height - height) / 2 : suggested.Top;
            Bounds = new Rectangle(Math.Max(area.Left, Math.Min(left, area.Right - width)),
                                   Math.Max(area.Top, Math.Min(top, area.Bottom - height)), width, height);
            if (_dragging)
            {
                _dragLoc = Location;
                _dragCursor = Cursor.Position;
            }
            Invalidate();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            if (_shotMode) return;
            float dpi;
            try { dpi = GetDpiForWindow(Handle); }
            catch (EntryPointNotFoundException) { using (var g = CreateGraphics()) dpi = g.DpiX; }
            FitToDisplay(dpi > 0 ? dpi : 96f, Bounds, true);
        }

        bool titlePickerOpen;
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x8000 + 0x475) // WM_APP + 0x475, RPChar.TitleGraphics
            {
                if (!titlePickerOpen && Enabled && !Disposing && IsHandleCreated)
                {
                    titlePickerOpen = true;
                    BeginInvoke((Action)(() => {
                        try
                        {
                            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                            Activate();
                            ChooseGraphics(true);
                        }
                        finally { titlePickerOpen = false; }
                    }));
                }
                return;
            }
            const int WM_DPICHANGED = 0x02E0;
            if (m.Msg == WM_DPICHANGED && m.LParam != IntPtr.Zero && !_shotMode && _cw > 0)
            {
                var rect = m.LParam;
                var suggested = Rectangle.FromLTRB(Marshal.ReadInt32(rect), Marshal.ReadInt32(rect, 4),
                                                   Marshal.ReadInt32(rect, 8), Marshal.ReadInt32(rect, 12));
                FitToDisplay((int)(m.WParam.ToInt64() & 0xffff), suggested, false);
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        // ── Live data from the website's public status.json, once a minute: players online and the news ──
        volatile int _players = -1;
        volatile KeyValuePair<string, string>[] _news = new KeyValuePair<string, string>[0];   // date, text; newest first
        System.Threading.Timer _playersTimer;

        void StartPlayersPoll()
        {
            if (_shotMode) return;
            _playersTimer = new System.Threading.Timer(_ => FetchPlayers(), null, 1500, 60000);
        }

        void StopPlayersPoll()
        {
            try { if (_playersTimer != null) _playersTimer.Dispose(); } catch { }
        }

        void FetchPlayers()
        {
            try
            {
#if OWNER_TEST
                string body = OwnerTest.Status();
#else
                string body = RelayHttp.GetString(STATUS_URL, 6000);
#endif
                var m = Regex.Match(body, "\"online\"\\s*:\\s*(\\d+)");
                if (m.Success) _players = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                _news = ParseNews(body);
                UiInvalidate();
            }
            catch { }
            // the download servers and their quick test, unless a download is using them right now
            if (_mMode != 2)
            {
                RefreshDownloadServers(string.Format("http://{0}:{1}", SERVER_HOST, UPDATE_PORT));
                UiInvalidate();
            }
        }

        // "news": [{"date": "DEC 21", "text": "..."}, ...] in status.json, newest first. No key = nothing new.
        static KeyValuePair<string, string>[] ParseNews(string body)
        {
            var list = new List<KeyValuePair<string, string>>();
            var block = Regex.Match(body ?? "", "\"news\"\\s*:\\s*\\[(.{0,2000}?)\\]", RegexOptions.Singleline);
            if (block.Success)
                foreach (Match m in Regex.Matches(block.Groups[1].Value,
                    "\"date\"\\s*:\\s*\"([^\"\\\\]{1,12})\"\\s*,\\s*\"text\"\\s*:\\s*\"([^\"\\\\]{1,90})\""))
                {
                    list.Add(new KeyValuePair<string, string>(m.Groups[1].Value.ToUpperInvariant(), m.Groups[2].Value));
                    if (list.Count == 2) break;
                }
            return list.ToArray();
        }

        float LastPing()
        {
            lock (_pingLock)
            {
                if (_pings.Count == 0) return float.NaN;
                return _pings[_pings.Count - 1];
            }
        }

        // ── Construction ──

        MetalButton AddButton(RectangleF r, int kind, Action onClick)
        {
            var b = new MetalButton { R = r, Kind = kind };
            b.Changed = () => InvalidateD(b.R);
            if (onClick != null) b.Click += (s, e) => onClick();
            _buttons.Add(b);
            return b;
        }

        void BuildUi()
        {
            Action all = () => Invalidate();
            txtPath = new Readout();
            lblHeroTitle = new Readout { Changed = all };
            lblHeroSubtitle = new Readout { Changed = all };
            lblPathValue = new Readout { Changed = all };
            lblPathStatus = new Readout { Changed = all };
            lblStatusLine = new Readout { Changed = all };
            lblProgressPct = new Readout { Changed = all };
            lblPathValue.Text = "Detecting...";
            lblStatusLine.Text = "Ready.";

            // Kind: 0 button, 1 danger button, 2 tab, 3 window button, 4 close, 5 download server card
            // (the order is the Tab order)
            btnStat      = AddButton(M(318, 40, 66, 48), 2, () => SetView(0));
            btnData      = AddButton(M(400, 40, 62, 48), 2, () => SetView(1));
            btnLink      = AddButton(M(478, 40, 116, 48), 2, () => SetView(2));
#if OWNER_TEST
            btnMain      = AddButton(R_MAIN, 0, OwnerPlay);
#else
            btnMain      = AddButton(R_MAIN, 0, MainAction);
#endif
            btnAuto      = AddButton(M(286, 514, 96, 30), 0, ToggleAutoServer);
            for (int i = 0; i < btnDl.Length; i++)
            {
                int k = i;
                btnDl[i] = AddButton(CardRect(i), 5, () => PickCard(k));
            }
            btnChange    = AddButton(M(64, 625, 150, 40), 0, BrowseForGame);
            btnInstall   = AddButton(M(226, 625, 170, 40), 0, StartInstall);
            btnGraphics  = AddButton(M(408, 625, 145, 40), 0, () => ChooseGraphics(true));
            btnUninstall = AddButton(M(976, 625, 140, 40), 1, ConfirmAndStartUninstall);
            btnRetest    = AddButton(M(976, 504, 140, 36), 0, RetestServers);
            btnMin       = AddButton(M(1071, 8, 34, 34), 3, () => WindowState = FormWindowState.Minimized);
            btnClose     = AddButton(M(1124, 8, 34, 34), 4, Close);
            // the logic files switch this one on and off; it is never drawn: the main button shows what it allows
            btnPlay      = new MetalButton { Visible = false, Enabled = false };
            btnPlay.Changed = SyncMain;
            btnStat.Active = true;
            SetView(0);
        }

        void SetView(int v)
        {
            _view = v;
            btnStat.Active = v == 0;
            btnData.Active = v == 1;
            btnLink.Active = v == 2;
            btnMain.Visible = btnAuto.Visible = v == 0;
            foreach (var b in btnDl) b.Visible = v == 0;
            btnChange.Visible = btnInstall.Visible = btnUninstall.Visible = v == 1;
            btnGraphics.Visible = v == 1;
            btnRetest.Visible = v == 2;
#if OWNER_TEST
            btnChange.Visible = btnInstall.Visible = btnUninstall.Visible = btnAuto.Visible = false;
            foreach (var b in btnDl) b.Visible = false;
#endif
            if (_focus != null && !_focus.Visible) _focus = null;
            if (!_shotMode)
            {
                if (v == 1) RefreshFileRows();
                if (v == 2) RefreshLinkInfo();
            }
            Invalidate();
        }

        // ── The one main button ──

        // What the button says and does right now. PLAY is offered only when every needed file is there.
        string MainCaption()
        {
            switch (_state)
            {
                case LauncherState.Ready: return "PLAY";
                case LauncherState.NeedsInstall:
#if OWNER_TEST
                    return "UPDATE";
#else
                    return "SET UP GLOW";
#endif
                case LauncherState.Installing:
                case LauncherState.Downloading: return "UPDATING";
                case LauncherState.Launching:
                case LauncherState.Offline: return "STARTING";
                case LauncherState.NotFound:
                case LauncherState.Error: return "RETRY";
                default: return "CHECKING";
            }
        }

        void SyncMain()
        {
            bool on;
            switch (_state)
            {
                case LauncherState.Ready: on = btnPlay.Enabled; break;
                case LauncherState.NeedsInstall:
                case LauncherState.NotFound:
                case LauncherState.Error: on = true; break;
                default: on = false; break;
            }
            btnMain.Enabled = on;
            InvalidateD(btnMain.R);
        }

        void MainAction()
        {
            switch (_state)
            {
                case LauncherState.Ready: StartUpdateAndPlay(); break;
                // PLAY's own sync fetches what is missing when the loader is there; else the full install
                case LauncherState.NeedsInstall: if (btnPlay.Enabled) StartUpdateAndPlay(); else StartInstall(); break;
                case LauncherState.NotFound:
                case LauncherState.Error: DetectAndVerify(); break;
            }
        }

        // One plain sentence under the button: what is wrong, or what is going on.
        string MainSentence(out Color c)
        {
            c = SOFT;
            switch (_state)
            {
                case LauncherState.Ready: return _linkUp == 0 ? "The game server does not answer right now." : "";
                case LauncherState.NotFound: c = WARN; return "Fallout 4 was not found. Choose its folder under FILES.";
                case LauncherState.Error: c = WARN; return lblHeroSubtitle.Text ?? "";
                default: return lblHeroSubtitle.Text ?? "";
            }
        }

        // ── Download location ──

        void ToggleAutoServer()
        {
            var v = GetDownloadView();
            string active = "us";
            foreach (var s in v.Servers) if (s.Selected) active = s.Id;
            SelectDownloadServer(v.Automatic ? active : DownloadServers.Auto);
            Invalidate();
        }

        void PickCard(int i)
        {
            var v = GetDownloadView();
            if (i >= v.Servers.Length || !v.Servers[i].Enabled) return;
            SelectDownloadServer(v.Servers[i].Id);      // a click on a server switches Auto off
            Invalidate();
        }

        // 0..4 bars from the quick test.
        static int SignalBars(int ms)
        {
            return ms <= 0 ? 0 : ms < 60 ? 4 : ms < 120 ? 3 : ms < 220 ? 2 : 1;
        }

        // ── Helpers ──

        void InvalidateD(RectangleF r)
        {
            if (!IsHandleCreated) return;
            Invalidate(Rectangle.FromLTRB((int)(r.Left * S) - 4, (int)(r.Top * S) - 4,
                (int)(r.Right * S) + 5, (int)(r.Bottom * S) + 5));
        }

        static float TW(Graphics g, string s, Font f)
        {
            return g.MeasureString(s, f, PointF.Empty, SF_LINE).Width;
        }

        static void T(Graphics g, string s, Font f, Color c, float x, float y)
        {
            using (var b = new SolidBrush(c)) g.DrawString(s, f, b, x, y, SF_LINE);
        }

        static void TRight(Graphics g, string s, Font f, Color c, float right, float y)
        {
            T(g, s, f, c, right - TW(g, s, f), y);
        }

        // Letter-spaced caps (GDI+ has no tracking): one glyph at a time.
        static float TSW(Graphics g, string s, Font f, float track)
        {
            float w = 0;
            foreach (char ch in s) w += TW(g, ch.ToString(), f) + track;
            return Math.Max(0, w - track);
        }

        static void TS(Graphics g, string s, Font f, Color c, float x, float y, float track)
        {
            using (var b = new SolidBrush(c))
                foreach (char ch in s)
                {
                    string one = ch.ToString();
                    g.DrawString(one, f, b, x, y, SF_LINE);
                    x += TW(g, one, f) + track;
                }
        }

        // Text plus a soft halo.
        static void TGlow(Graphics g, string s, Font f, Color c, float x, float y)
        {
            using (var b = new SolidBrush(Color.FromArgb(34, c)))
            {
                g.DrawString(s, f, b, x - 1.4f, y, SF_LINE);
                g.DrawString(s, f, b, x + 1.4f, y, SF_LINE);
                g.DrawString(s, f, b, x, y - 1.4f, SF_LINE);
                g.DrawString(s, f, b, x, y + 1.4f, SF_LINE);
            }
            T(g, s, f, c, x, y);
        }

        static void TWrap(Graphics g, string s, Font f, Color c, RectangleF r)
        {
            using (var b = new SolidBrush(c)) g.DrawString(s, f, b, r, SF_WRAP);
        }

        // Shortens a path in the middle so its end (the folder name) stays readable.
        static string MidEllipsis(Graphics g, string s, Font f, float maxW)
        {
            if (string.IsNullOrEmpty(s) || TW(g, s, f) <= maxW) return s ?? "";
            int keepL = Math.Min(3, s.Length), keepR = s.Length - keepL;
            while (keepR > 1)
            {
                keepR--;
                string t = s.Substring(0, keepL) + "..." + s.Substring(s.Length - keepR);
                if (TW(g, t, f) <= maxW) return t;
            }
            return "...";
        }

        static void HLine(Graphics g, float x0, float x1, float y)
        {
            using (var p = new Pen(LINE, 1.4f)) g.DrawLine(p, x0, y, x1, y);
        }

        static void Dot(Graphics g, float cx, float cy, float r, Color c)
        {
            using (var b = new SolidBrush(Color.FromArgb(46, c))) g.FillEllipse(b, cx - r - 3, cy - r - 3, r * 2 + 6, r * 2 + 6);
            using (var b = new SolidBrush(c)) g.FillEllipse(b, cx - r, cy - r, r * 2, r * 2);
        }

        static readonly Color PANEL_FILL = Color.FromArgb(150, 3, 16, 15);
        static readonly Color PANEL_EDGE = Color.FromArgb(64, 150, 190, 170);

        static readonly Color PANEL_DARK = Color.FromArgb(224, 3, 14, 13);     // side pages: small text never fights the picture

        static void Glass(Graphics g, RectangleF r, Color border) { Glass(g, r, border, PANEL_FILL); }

        static void Glass(Graphics g, RectangleF r, Color border, Color fill)
        {
            using (var b = new SolidBrush(fill)) g.FillRectangle(b, r);
            using (var pen = new Pen(border, 1.4f)) g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
        }

        // Panel of the FILES / CONNECTION views (design px offsets).
        static void Panel(Graphics g, RectangleF r, string title, string right)
        {
            Glass(g, r, PANEL_EDGE, PANEL_DARK);
            T(g, title, F_HEAD, WHITE, r.X + 32, r.Y + 10);
            if (right != null) TRight(g, right, F_TINY, SOFT, r.Right - 32, r.Y + 20);
        }

        bool Busy()
        {
            return _state == LauncherState.Installing || _state == LauncherState.Checking ||
                   _state == LauncherState.Downloading || _state == LauncherState.Launching;
        }

        // ── Painting ──

        // review3 2026-11-22: the whole window is one OnPaint. An exception escaping it
        // (a GDI+ quirk on some machine, a bad font, a degenerate path) would put the
        // .NET error dialog in front of every player 10 times a second after the
        // self-update, with no way back. Never let one out: fall back to a plain
        // drawing of the same buttons and texts, which keeps the main button usable.
        bool _paintErrorLogged;
        bool _shotPaintFail;   // --screenshot "paintfail" only

        protected override void OnPaint(PaintEventArgs e)
        {
            try { PaintAll(e.Graphics); }
            catch (Exception ex) { PaintFallback(e.Graphics, ex); }
        }

        void PaintFallback(Graphics g, Exception ex)
        {
            if (!_paintErrorLogged)
            {
                _paintErrorLogged = true;
                try
                {
                    File.WriteAllText(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "GlowRP-launcher-paint-error.txt"),
                        DateTime.Now.ToString("s") + " v" + Application.ProductVersion + " scale " + S +
                        Environment.NewLine + ex);
                }
                catch { }
            }
            try
            {
                g.ResetClip();
                g.ResetTransform();
                g.CompositingMode = CompositingMode.SourceOver;
                g.Clear(BG_0);
                g.ScaleTransform(S, S);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using (var f = new Font(FontFamily.GenericMonospace, 22f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    foreach (var btn in _buttons)
                    {
                        if (!btn.Visible) continue;
                        string cap = btn == btnMain ? MainCaption() : btn == btnInstall ? "REPAIR" :
                                     btn == btnGraphics ? "GRAPHICS" :
                                     btn == btnUninstall ? "UNINSTALL" : btn == btnChange ? "CHANGE" :
                                     btn == btnStat ? "HOME" : btn == btnData ? "FILES" : btn == btnLink ? "CONNECTION" :
                                     btn == btnAuto ? "AUTO" : btn == btnRetest ? "TEST AGAIN" : btn == btnMin ? "_" : btn == btnClose ? "X" : "";
                        Color c = !btn.Enabled ? TEXT_400 : (btn.Kind == 1 || btn.Kind == 4) ? DANGER : ACCENT;
                        using (var fill = new SolidBrush(Color.FromArgb(btn.Hover && btn.Enabled ? 70 : 30, c)))
                            g.FillRectangle(fill, btn.R);
                        using (var pen = new Pen(c, 2f)) g.DrawRectangle(pen, btn.R.X, btn.R.Y, btn.R.Width, btn.R.Height);
                        using (var b = new SolidBrush(c)) g.DrawString(cap, f, b, btn.R, sf);
                    }
                    using (var b = new SolidBrush(TEXT_200))
                    {
                        g.DrawString(lblHeroSubtitle.Text ?? "", f, b, M(44, 395, 1000, 60));
                        g.DrawString(lblPathValue.Text ?? "", f, b, M(44, 150, 1000, 60));
                        g.DrawString((lblProgressPct.Text ?? "") + "   " + (lblStatusLine.Text ?? ""), f, b, M(44, 700, 1100, 34));
                    }
                }
            }
            catch { }
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        void PaintAll(Graphics g)
        {
            EnsureBackground();
            if (_shotPaintFail) throw new InvalidOperationException("paint failure test");
            DrawBackground(g);

            var world = g.Save();
            g.ScaleTransform(S, S);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            // FILES / CONNECTION: the same artwork, darkened, with the logo left bright
            if (_view != 0)
            {
                Color dark = Color.FromArgb(150, 0, 6, 6);
                var fade = new RectangleF(0, MK(136), DW, MK(11));
                using (var lg = new LinearGradientBrush(fade, Color.FromArgb(0, dark), dark, 90f)) g.FillRectangle(lg, 0, MK(137), DW, MK(10));
                using (var b = new SolidBrush(dark)) g.FillRectangle(b, 0, MK(147), DW, DH - MK(147));
            }

            DrawHeader(g);
            if (_view == 1) { DrawFileList(g, R_LEFT); DrawFolderPanel(g); }
            else if (_view == 2) { DrawLinkInfo(g, R_LEFT); DrawServersPanel(g); }
            else DrawHome(g);
            DrawFooter(g);
            if (_focus != null && _focus.Visible)
                using (var pen = new Pen(Color.FromArgb(230, 255, 255, 255), MK(1.5f)) { DashStyle = DashStyle.Dash })
                    g.DrawRectangle(pen, _focus.R.X - MK(3), _focus.R.Y - MK(3), _focus.R.Width + MK(6), _focus.R.Height + MK(6));
            g.Restore(world);
        }

        // ── Header: logo (static layer), tabs, window buttons ──
        void DrawHeader(Graphics g)
        {
            if (!_skinOk) T(g, "GLOW ROLEPLAY", F_TITLE, ACCENT, MK(44), MK(60));
            DrawTab(g, btnStat, "HOME");
            DrawTab(g, btnData, "FILES");
            DrawTab(g, btnLink, "CONNECTION");

            foreach (var b in new[] { btnMin, btnClose })
            {
                bool close = b == btnClose;
                if (b.Hover)
                    using (var br = new SolidBrush(close ? DANGER : Color.FromArgb(40, 255, 255, 255))) g.FillRectangle(br, b.R);
                if (b.Down) using (var br = new SolidBrush(Color.FromArgb(70, 0, 0, 0))) g.FillRectangle(br, b.R);
                float cx = b.R.X + b.R.Width / 2, cy = b.R.Y + b.R.Height / 2, h = MK(7f);
                using (var pen = new Pen(WHITE, MK(1.8f)))
                {
                    if (close)
                    {
                        g.DrawLine(pen, cx - h, cy - h, cx + h, cy + h);
                        g.DrawLine(pen, cx - h, cy + h, cx + h, cy - h);
                    }
                    else g.DrawLine(pen, cx - h - 1, cy, cx + h + 1, cy);
                }
            }
        }

        void DrawTab(Graphics g, MetalButton b, string label)
        {
            float x = b.R.X + MK(8);
            Color c = b.Active ? ACCENT : b.Hover ? Color.FromArgb(205, 255, 150) : WHITE;
            if (b.Down) c = Color.FromArgb(170, c);
            T(g, label, F_TAB, c, x, MK(52));
            if (b.Active)
                using (var br = new SolidBrush(ACCENT)) g.FillRectangle(br, x, MK(83.5f), TW(g, label, F_TAB), MK(2.5f));
        }

        // ── HOME ──
        void DrawHome(Graphics g)
        {
            // game server line
            T(g, "GAME SERVER", F_LABELH, WHITE, MK(44), MK(253.5f));
            Color sc = _linkUp == 1 ? ACCENT : _linkUp == 0 ? DANGER : SOFT;
            string st = _linkUp == 1 ? "Online" : _linkUp == 0 ? "Offline" : "Checking...";
            using (var b = new SolidBrush(sc)) g.FillEllipse(b, MK(172.5f), MK(258.5f), MK(9), MK(9));
            T(g, st, F_STATE, sc, MK(190), MK(252));
            float x = MK(190) + TW(g, st, F_STATE) + MK(23);
            if (_players >= 0)
            {
                using (var pen = new Pen(Color.FromArgb(90, 255, 255, 255), 1.3f)) g.DrawLine(pen, x, MK(253), x, MK(273));
                T(g, _players + (_players == 1 ? " player online" : " players online"), F_STATE, WHITE, x + MK(21), MK(252));
            }

            var st2 = g.Save();
            g.TranslateTransform(_shakeDx, 0);
            DrawMainButton(g);
            g.Restore(st2);
            DrawUnderButton(g);
#if OWNER_TEST
            OwnerPanels(g);
#else
            DrawDownloadPanel(g);
            DrawNewsPanel(g);
#endif
        }

        static GraphicsPath CutCorner(RectangleF r, float cut)
        {
            var p = new GraphicsPath();
            p.AddPolygon(new[]
            {
                new PointF(r.X, r.Y), new PointF(r.Right - cut, r.Y), new PointF(r.Right, r.Y + cut),
                new PointF(r.Right, r.Bottom), new PointF(r.X, r.Bottom),
            });
            return p;
        }

        // Text centred on cx, with its capitals centred on the button's middle line.
        static void CapText(Graphics g, string s, Font f, Color c, float cx, RectangleF r)
        {
            T(g, s, f, c, cx - TW(g, s, f) / 2, r.Y + r.Height / 2 - f.Size * 0.435f);
        }

        void DrawMainButton(Graphics g)
        {
            var b = btnMain;
            var r = b.R;
            string cap = MainCaption();
            bool working = cap == "UPDATING";
            bool solid = b.Enabled;                      // PLAY / UPDATE / RETRY: a lime plate
            Color plate = cap == "RETRY" ? Color.FromArgb(255, 196, 70) : ACCENT;
            using (var p = CutCorner(r, MK(22)))
            {
                if (solid)
                {
                    using (var br = new SolidBrush(b.Hover ? ControlPaint.Light(plate, 0.35f) : plate)) g.FillPath(br, p);
                    if (b.Down) using (var br = new SolidBrush(Color.FromArgb(60, 0, 0, 0))) g.FillPath(br, p);
                }
                else
                {
                    using (var br = new SolidBrush(Color.FromArgb(236, 12, 30, 25))) g.FillPath(br, p);
                    if (working && _progressValue > 0)
                    {
                        // fills from the left with the real progress
                        var clip = g.Clip;
                        g.SetClip(new RectangleF(r.X, r.Y, r.Width * _progressValue / 100f, r.Height), CombineMode.Intersect);
                        using (var br = new SolidBrush(ACCENT)) g.FillPath(br, p);
                        g.Clip = clip;
                    }
                    using (var pen = new Pen(ACCENT, MK(1.5f))) g.DrawPath(pen, p);
                }
            }

            if (cap == "PLAY")
            {
                float tw = TW(g, cap, F_PLAY), tri = MK(32), gap = MK(24);
                float x = r.X + (r.Width - tw - tri - gap) / 2 - MK(8), cy = r.Y + r.Height / 2;
                using (var br = new SolidBrush(INK))
                    g.FillPolygon(br, new[] { new PointF(x, cy - MK(20.5f)), new PointF(x + tri, cy), new PointF(x, cy + MK(20.5f)) });
                CapText(g, cap, F_PLAY, INK, x + tri + gap + tw / 2, r);
            }
            else if (solid) CapText(g, cap, F_PLAY, INK, r.X + r.Width / 2, r);
            else if (working)
            {
                // the word and the number change colour where the fill passes under them
                float split = r.X + r.Width * _progressValue / 100f;
                string pct = _progressValue + " %";
                for (int pass = 0; pass < 2; pass++)
                {
                    var clip = g.Clip;
                    g.SetClip(pass == 0 ? new RectangleF(r.X, r.Y, split - r.X, r.Height)
                                        : new RectangleF(split, r.Y, r.Right - split, r.Height), CombineMode.Intersect);
                    Color c = pass == 0 ? INK : ACCENT;
                    CapText(g, cap, F_WORK, c, r.X + MK(145), r);
                    CapText(g, pct, F_WORK, c, r.X + MK(356), r);
                    g.Clip = clip;
                }
            }
            else CapText(g, cap, F_WORK, ACCENT, r.X + r.Width / 2, r);
        }

        static string FmtEta(int s)
        {
            return s < 0 ? "\u2014" : string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00} left", s / 60, s % 60);
        }

        // Under the button: speed, time left and file while downloading; else one sentence.
        void DrawUnderButton(Graphics g)
        {
            float y = MK(396);
            var v = GetDownloadView();
            if (v.Active && MainCaption() == "UPDATING")
            {
                T(g, FmtRate(v.BytesPerSecond), F_LINEB, WHITE, MK(44), y);
                T(g, FmtEta(v.EtaSeconds), F_LINE, WHITE, MK(174), y);
                string name = Path.GetFileName((v.File ?? "").Replace('/', '\\'));
                using (var b = new SolidBrush(WHITE))
                using (var sf = new StringFormat(SF_ELL) { Alignment = StringAlignment.Far })
                    g.DrawString(name, F_LINEB, b, new RectangleF(MK(270), y, MK(198.5f), MK(24)), sf);
                return;
            }
            Color c;
            string s = MainSentence(out c);
            if (s.Length > 0) TWrap(g, s, c == WARN ? F_LINEB : F_LINE, c, M(44, 396, 426, 66));
        }

        void DrawDownloadPanel(Graphics g)
        {
            Glass(g, R_DL, PANEL_EDGE);
            var v = GetDownloadView();
            T(g, "Download location", F_TITLE, WHITE, MK(64), MK(516.5f));

            // Auto switch
            var sw = M(291, 521, 36, 18);
            using (var p = RR(sw, sw.Height / 2))
            {
                using (var br = new SolidBrush(v.Automatic ? ACCENT : Color.FromArgb(70, 90, 86))) g.FillPath(br, p);
                if (btnAuto.Hover) using (var pen = new Pen(WHITE, 1.2f)) g.DrawPath(pen, p);
            }
            float kx = v.Automatic ? sw.Right - MK(15.5f) : sw.X + MK(2.5f);
            using (var br = new SolidBrush(v.Automatic ? INK : WHITE)) g.FillEllipse(br, kx, sw.Y + MK(2.5f), MK(13), MK(13));
            T(g, "Auto", F_STATE, WHITE, MK(337), MK(519));
            T(g, "Downloads only. Everyone plays on the same server.", F_SUB, SOFT, MK(64), MK(551));

            for (int i = 0; i < btnDl.Length; i++)
            {
                bool have = i < v.Servers.Length;
                btnDl[i].Enabled = have && v.Servers[i].Enabled;
                if (have) DrawCard(g, btnDl[i], v.Servers[i]);
            }
            if (v.Servers.Length == 0) T(g, "Reading the server list...", F_META, SOFT, MK(64), MK(615));
        }

        void DrawCard(Graphics g, MetalButton b, DownloadServerView s)
        {
            var r = b.R;
            if (s.Selected)
            {
                using (var lg = new LinearGradientBrush(r, Color.FromArgb(120, 34, 70, 20), Color.FromArgb(150, 10, 30, 14), 0f))
                    g.FillRectangle(lg, r);
                using (var pen = new Pen(ACCENT, MK(1.5f))) g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
            }
            else
            {
                using (var br = new SolidBrush(Color.FromArgb(b.Hover && s.Enabled ? 170 : 120, 4, 20, 20))) g.FillRectangle(br, r);
                Color edge = b.Hover && s.Enabled ? Color.FromArgb(200, ACCENT) : Color.FromArgb(70, 160, 200, 180);
                using (var pen = new Pen(edge, 1.3f)) g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
            }
            if (b.Down && s.Enabled) using (var br = new SolidBrush(Color.FromArgb(70, 0, 0, 0))) g.FillRectangle(br, r);

            float x = r.X + MK(16);
            T(g, s.Label, F_CODE, s.Selected ? ACCENT : s.Enabled ? WHITE : DIM, x, r.Y + MK(10.5f));
            using (var br = new SolidBrush(s.Enabled ? SOFT : DIM))
                g.DrawString(s.State ?? "", F_META, br, new RectangleF(x, r.Y + MK(42), r.Width - MK(32), MK(25)), SF_ELL);

            if (!s.Enabled)
            {
                // lock
                float lx = r.Right - MK(41), ly = r.Y + MK(21);
                using (var pen = new Pen(DIM, MK(2.4f))) g.DrawArc(pen, lx + MK(3.5f), ly, MK(11), MK(14), 180, 180);
                using (var br = new SolidBrush(DIM)) g.FillRectangle(br, lx, ly + MK(8), MK(18), MK(14));
                using (var br = new SolidBrush(Color.FromArgb(4, 20, 20))) g.FillEllipse(br, lx + MK(7), ly + MK(13), MK(4), MK(4));
                return;
            }
            // four bars
            int bars = SignalBars(s.PingMs);
            for (int i = 0; i < 4; i++)
            {
                float h = MK(6 + i * 5), bx = r.Right - MK(47) + i * MK(7.5f);
                Color c = i < bars ? (s.Selected ? ACCENT : WHITE) : Color.FromArgb(70, 110, 104);
                using (var br = new SolidBrush(c)) g.FillRectangle(br, bx, r.Y + MK(39) - h, MK(5), h);
            }
        }

        void DrawNewsPanel(Graphics g)
        {
            Glass(g, R_NEWS, PANEL_EDGE);
            T(g, "News", F_TITLE, WHITE, MK(804), MK(516.5f));
            var news = _news;
            if (news.Length == 0)
            {
                T(g, "Nothing new right now.", F_NEWS, SOFT, MK(804), MK(575));
                return;
            }
            for (int i = 0; i < news.Length && i < 2; i++)
            {
                float y = MK(577 + i * 50);
                T(g, news[i].Key, F_DATE, ACCENT, MK(804), y + MK(1.5f));
                using (var b = new SolidBrush(WHITE))
                    g.DrawString(news[i].Value, F_NEWS, b, new RectangleF(MK(873), y, MK(246), MK(24)), SF_ELL);
                if (i == 0 && news.Length > 1)
                    using (var pen = new Pen(Color.FromArgb(60, 190, 220, 200), 1.2f)) g.DrawLine(pen, MK(804), MK(611), MK(1116), MK(611));
            }
        }

        // ── FILES: the game folder, repair, uninstall ──
        void DrawFolderPanel(Graphics g)
        {
            Glass(g, R_LOWER, PANEL_EDGE, PANEL_DARK);
            T(g, "Game folder", F_TITLE, WHITE, MK(64), MK(508));
            TRight(g, lblPathStatus.Text ?? "", F_LINEB, lblPathStatus.ForeColor, MK(1116), MK(512));
            var well = M(64, 550, 1052, 40);
            using (var b = new SolidBrush(Color.FromArgb(150, 0, 0, 0))) g.FillRectangle(b, well);
            T(g, MidEllipsis(g, lblPathValue.Text ?? "", F_PATH, well.Width - MK(28)), F_PATH, WHITE, well.X + MK(14), well.Y + MK(10));
            DrawGhost(g, btnChange, "CHANGE FOLDER", false);
            DrawGhost(g, btnInstall, "REPAIR ALL FILES", false);
            DrawGhost(g, btnGraphics, "GRAPHICS", false);
            DrawGhost(g, btnUninstall, "UNINSTALL", true);
#if OWNER_TEST
            T(g, "Private game copy", F_LINE, SOFT, MK(64), MK(636));
#else
            T(g, "Uninstall also cleans older Steam installs.", F_META, SOFT, MK(569), MK(636));
#endif
        }

        // ── CONNECTION: the download servers, one row each ──
        static string ServerWords(DownloadServerView s)
        {
            if (!s.Enabled) return string.IsNullOrEmpty(s.State) ? "not available" : s.State.ToLowerInvariant();
            if (s.Selected) return "used now";
            if (s.PingMs > 0) return "ready";
            return s.State == "No answer" ? "not reachable" : "not tested yet";
        }

        void DrawServersPanel(Graphics g)
        {
            Glass(g, R_LOWER, PANEL_EDGE, PANEL_DARK);
            T(g, "Download servers", F_TITLE, WHITE, MK(64), MK(508));
            DrawGhost(g, btnRetest, _retesting ? "TESTING..." : "TEST AGAIN", false);
            var v = GetDownloadView();
            if (v.Servers.Length == 0) T(g, "Reading the server list...", F_LINE, SOFT, MK(64), MK(560));
            for (int i = 0; i < v.Servers.Length; i++)
            {
                var s = v.Servers[i];
                float y = MK(556 + i * 40);
                string words = ServerWords(s);
                Color c = !s.Enabled ? DIM : s.Selected ? ACCENT : words == "not reachable" ? AMBER : WHITE;
                T(g, s.Label, F_CODE, !s.Enabled ? DIM : s.Selected ? ACCENT : WHITE, MK(64), y);
                T(g, s.PingMs > 0 ? s.PingMs + " ms" : "\u2014", F_LINE, s.Enabled ? WHITE : DIM, MK(340), y + MK(6));
                T(g, words, F_LINEB, c, MK(450), y + MK(6));
                if (i + 1 < v.Servers.Length) using (var pen = new Pen(Color.FromArgb(40, 190, 220, 200), 1.2f)) g.DrawLine(pen, MK(64), y + MK(35), MK(1116), y + MK(35));
            }
        }

        volatile bool _retesting;

        // TEST AGAIN: reads the list and runs the quick test once more, off the UI thread.
        void RetestServers()
        {
            if (_retesting || _mMode == 2) return;
            _retesting = true;
            Invalidate();
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try { RefreshDownloadServers(string.Format("http://{0}:{1}", SERVER_HOST, UPDATE_PORT)); }
                finally { _retesting = false; UiInvalidate(); }
            });
        }

        void DrawGhost(Graphics g, MetalButton b, string label, bool danger)
        {
            if (!b.Visible) return;
            Color c = !b.Enabled ? DIM : danger ? DANGER : ACCENT;
            using (var br = new SolidBrush(Color.FromArgb(b.Enabled && b.Hover ? 60 : 24, c))) g.FillRectangle(br, b.R);
            if (b.Down) using (var br = new SolidBrush(Color.FromArgb(70, 0, 0, 0))) g.FillRectangle(br, b.R);
            using (var pen = new Pen(Color.FromArgb(b.Enabled ? (b.Hover ? 255 : 170) : 80, c), 1.4f))
                g.DrawRectangle(pen, b.R.X, b.R.Y, b.R.Width, b.R.Height);
            CapText(g, label, F_BTN, b.Enabled ? (danger ? Color.FromArgb(255, 150, 158) : WHITE) : DIM, b.R.X + b.R.Width / 2, b.R);
        }

        // ── Footer: what the launcher did last (quiet) and the version ──
        void DrawFooter(Graphics g)
        {
            using (var b = new SolidBrush(Color.FromArgb(150, SOFT)))
                    g.DrawString(lblStatusLine.Text ?? "", F_VER, b, new RectangleF(MK(44), MK(705), MK(900), MK(18)), SF_ELL);
            TRight(g, "v" + Application.ProductVersion, F_VER, Color.FromArgb(150, SOFT), MK(1140), MK(705));
        }

        void ShakeHeroCard()
        {
            if (_shotMode) return;
            int[] offsets = { 6, -6, 4, -4, 3, -3, 1, -1, 0 };
            int step = 0;
            var t = new Timer { Interval = 40 };
            t.Tick += (s, e) =>
            {
                if (step >= offsets.Length) { t.Stop(); t.Dispose(); _shakeDx = 0; Invalidate(); return; }
                _shakeDx = offsets[step++];
                Invalidate();
            };
            t.Start();
        }

        void AmbientTick()
        {
            SampleMeter();
            if (!_fadeTimer.Enabled) AnimateScenes();
            if (WindowState == FormWindowState.Minimized) return;
            if (Busy() || _view != 0) Invalidate();
        }

        // ── Keyboard: Tab / Shift+Tab walk the controls, Enter or Space press; Enter alone = the main button ──
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys k = keyData & Keys.KeyCode;
            if (k == Keys.Tab)
            {
                var can = _buttons.FindAll(b => b.Visible && b.Enabled);
                if (can.Count > 0)
                {
                    int i = can.IndexOf(_focus);
                    int step = (keyData & Keys.Shift) != 0 ? -1 : 1;
                    _focus = can[((i < 0 ? (step > 0 ? -1 : 0) : i) + step + can.Count) % can.Count];
                    Invalidate();
                }
                return true;
            }
            if (k == Keys.Enter || k == Keys.Space)
            {
                var b = _focus != null && _focus.Visible ? _focus : (k == Keys.Enter && _view == 0 ? btnMain : null);
                if (b != null && b.Enabled) b.Fire();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // ── Mouse ──

        PointF ToDesign(Point p) { return new PointF(p.X / S, p.Y / S); }

        MetalButton HitButton(PointF d)
        {
            foreach (var b in _buttons)
                if (b.Visible && b.R.Contains(d)) return b;
            return null;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging)
            {
                var c = Cursor.Position;
                Location = new Point(_dragLoc.X + c.X - _dragCursor.X, _dragLoc.Y + c.Y - _dragCursor.Y);
                return;
            }
            var hit = HitButton(ToDesign(e.Location));
            foreach (var b in _buttons)
            {
                bool h = b == hit;
                if (b.Hover == h) continue;
                b.Hover = h;
                InvalidateD(b.R);
            }
            Cursor = (hit != null && hit.Enabled) ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            var d = ToDesign(e.Location);
            var hit = HitButton(d);
            if (hit != null)
            {
                if (!hit.Enabled) return;
                _pressed = hit;
                hit.Down = true;
                InvalidateD(hit.R);
            }
            else if (d.Y < TITLE_H)
            {
                _dragging = true;
                _dragCursor = Cursor.Position;
                _dragLoc = Location;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            _dragging = false;
            var was = _pressed;
            _pressed = null;
            if (was == null) return;
            was.Down = false;
            InvalidateD(was.R);
            if (was.Enabled && HitButton(ToDesign(e.Location)) == was) was.Fire();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            foreach (var b in _buttons)
                if (b.Hover) { b.Hover = false; Invalidate(); }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_view == 1) ScrollFileRows(e.Delta > 0 ? -5 : 5);
        }

        // ── Offscreen render for screenshots (debug switch, sample data only) ──

        internal static void RenderScreenshot(string outPath, string state, float scale, int sceneMs)
        {
            if (scale < 0.3f || scale > 3f) scale = BASE_SCALE;
            using (var f = new LauncherForm(true, scale))
            {
                f.ApplyShotState((state ?? "ready").ToLowerInvariant());
                f.EnsureBackground();
                f.SeekScene(Math.Max(0, sceneMs));
                using (var bmp = new Bitmap(f._cw, f._ch, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        try { f.PaintAll(g); }
                        catch (Exception ex) { if (!f._shotPaintFail) throw; f.PaintFallback(g, ex); }
                    }
                    bmp.Save(outPath, ImageFormat.Png);
                }
            }
        }

        // States: ready, updating, checking, error, files, connection (+ update, offline, notfound, starting, manual,
        // oce, oce-disabled, nonews, plain, paintfail).
        void ApplyShotState(string state)
        {
            string path = @"C:\Program Files (x86)\Steam\steamapps\common\Fallout 4";
            txtPath.Text = path;
            lblPathValue.Text = path;
            _linkUp = 1;
            _players = 128;
            _news = new[]
            {
                new KeyValuePair<string, string>("DEC 21", "Night market opens Friday"),
                new KeyValuePair<string, string>("DEC 18", "New trading routes are live"),
            };
            string oce = state == "oce-disabled"
                ? "{\"id\": \"aus\", \"label\": \"OCE\", \"enabled\": false, \"note\": \"Not available\", \"gz\": false, \"urls\": []}"
                : "{\"id\": \"aus\", \"label\": \"OCE\", \"enabled\": true, \"note\": \"\", \"gz\": false, \"urls\": [\"http://sample-oce\"]}";
            DlServerPick = state == "oce" ? "aus" : state == "manual" ? "eu" : DownloadServers.Auto;
            var ds = DownloadServers.Parse("http://sample",
                "{\"id\": \"us\", \"label\": \"US\", \"enabled\": true, \"note\": \"\", \"gz\": false, \"urls\": []}" +
                "{\"id\": \"eu\", \"label\": \"EU\", \"enabled\": true, \"note\": \"\", \"gz\": false, \"urls\": [\"http://sample-eu\"]}" + oce,
                DlServerPick);
            ds.Find("us").PingMs = 32; ds.Find("us").State = "32 ms";
            ds.Find("eu").PingMs = 94; ds.Find("eu").State = "94 ms";
            var oceServer = ds.Find("aus");
            if (oceServer.Enabled) { oceServer.PingMs = 165; oceServer.State = "165 ms"; }
            _dlServers = ds;
            FillSamplePing();
            SetState(LauncherState.Ready, "");
            btnPlay.Enabled = true;
            SetStatusLine("All files checked.", TEXT_200);
            SetProgressValue(100);
            switch (state)
            {
                case "updating":
                case "downloading":
                    SetState(LauncherState.Downloading, "3 files to download (233 MB).");
                    FillSampleDownload();
                    _mMode = 2;
                    _fetchName = "Data/GlowAssets.ba2";
                    SetProgressValue(68);
                    SetStatusLine("Downloading: Data/GlowAssets.ba2 (158 / 233 MB)", TEXT_200);
                    break;
                case "checking":
                    SetState(LauncherState.Checking, "Comparing your files with the server...");
                    SetProgressValue(12);
                    break;
                case "starting":
                    SetState(LauncherState.Launching, "");
                    break;
                case "offline":
                    _linkUp = 0;
                    _players = -1;
                    FillSamplePingDown();
                    SetState(LauncherState.Offline, "");
                    SetStatusLine("Update check failed: unable to connect to the server", AMBER);
                    break;
                case "update":
                    SetState(LauncherState.NeedsInstall, "4 of 112 files are missing.");
                    SetProgressValue(0);
                    break;
                case "error":
                    SetState(LauncherState.Error, "The download stopped: the server closed the connection. Check your internet and try again.");
                    SetProgressValue(0);
                    break;
                case "notfound":
                    lblPathValue.Text = "Not detected";
                    SetState(LauncherState.NotFound, "");
                    SetProgressValue(0);
                    break;
                case "nonews":
                    _news = new KeyValuePair<string, string>[0];
                    break;
                case "files":
                case "data":
                    BuildSampleRows(path);
                    SetView(1);
                    break;
                case "connection":
                case "link":
                    FillSampleLink();
                    SetView(2);
                    break;
                case "plain":       // artwork / logo missing -> dark window, text title
                    _forcePlain = true;
                    break;
                case "paintfail":   // review3: PaintAll throws -> PaintFallback
                    _forcePlain = true;
                    _shotPaintFail = true;
                    break;
            }
        }
    }
}
