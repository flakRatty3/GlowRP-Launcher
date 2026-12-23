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
    static class Program
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            // Draw at the monitor's real pixel density (the window scales its own
            // layout) instead of letting Windows stretch a blurry bitmap.
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // Debug only: "--local-test <port> <folder>" = a dry run against a test server on this PC (see LocalTest).
            if (args != null && args.Length >= 3 && args[0] == "--local-test" && LocalTest.Start(args[1], args[2]))
            {
                LauncherForm.UseLocalTestServer();
                if (!RecoverInterruptedProfile()) return;
                Application.Run(new LauncherForm());
                return;
            }
            // Debug only: "--screenshot <out.png> [state] [scale] [scene-ms]" paints the window
            // into a PNG with made-up sample data and exits. No window is shown,
            // nothing is downloaded, detected, updated or launched.
            if (args != null && args.Length >= 2 && args[0] == "--screenshot")
            {
                float sc = 0.7464f;
                if (args.Length >= 4)
                    float.TryParse(args[3], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out sc);
                int sceneMs = 0;
                if (args.Length > 4) int.TryParse(args[4], out sceneMs);
                try { LauncherForm.RenderScreenshot(args[1], args.Length >= 3 ? args[2] : "ready", sc, sceneMs); }
                catch (Exception ex) { try { File.WriteAllText(args[1] + ".error.txt", ex.ToString()); } catch { } }
                return;
            }
            // 2026-11-22: every Defender hit on this launcher
            // (Behavior:Win32/DefenseEvasion.A!ml, 7 on the owner's PC) fired while it
            // ran from an archive tool's temp folder (WinRAR %TEMP%\Rar$EX..., same for
            // 7-Zip / Explorer's "run from zip"): an unsigned exe started from temp that
            // then downloads and swaps an exe next to itself is what the behaviour model
            // scores as evasion. Refuse to run from there and ask for a real extract.
            if (RunningFromTempFolder())
            {
                MessageBox.Show(
                    "The Glow RP launcher is running from inside the zip (a temporary folder).\n\n" +
                    "Please extract it first:\n" +
                    "  1. Right-click GlowRP-Launcher.zip and choose \"Extract All...\"\n" +
                    "  2. Open the extracted folder (for example in Documents or on the Desktop)\n" +
                    "  3. Run Glow RP.exe from there.\n\n" +
                    "The launcher updates itself in its own folder, so it needs a real folder to live in.",
                    "Glow RP Launcher - extract the zip first",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (RecoverInterruptedProfile()) Application.Run(new LauncherForm());
        }

        static bool RecoverInterruptedProfile()
        {
            try { CleanProfile.RecoverIfNeeded(); return true; }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Restore Fallout 4 profile", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        // True when the exe sits anywhere under the user's temp folder (archive tools
        // and Explorer's zip preview extract there) or in the browser cache.
        static bool RunningFromTempFolder()
        {
            try
            {
                string exeDir = Path.GetFullPath(Path.GetDirectoryName(Application.ExecutablePath))
                                    .TrimEnd('\\') + "\\";
                // %TEMP% can be an 8.3 short path (C:\Users\LONGNA~1\...), so also check the
                // long LocalAppData\Temp form.
                string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\') + "\\";
                string localTemp = Path.Combine(LocalTest.Folder(
                    Environment.SpecialFolder.LocalApplicationData), "Temp").TrimEnd('\\') + "\\";
                if (exeDir.StartsWith(temp, StringComparison.OrdinalIgnoreCase) ||
                    exeDir.StartsWith(localTemp, StringComparison.OrdinalIgnoreCase)) return true;
                string lower = exeDir.ToLowerInvariant();
                return lower.Contains("\\rar$ex") || lower.Contains("\\inetcache\\")
                    || lower.Contains("\\temporary internet files\\");
            }
            catch { return false; }   // never block a launch on a path quirk
        }
    }

    partial class LauncherForm : Form
    {
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern IntPtr FindWindow(string className, string windowName);

        // ── Glow palette (GlowRP theme: main glow #9DFF3A, red #FF3347 for danger only) ──
        static readonly Color BG_0 = Color.FromArgb(7, 10, 6);
        static readonly Color BG_2 = Color.FromArgb(20, 28, 17);     // wells / empty bar

        static readonly Color ACCENT = Color.FromArgb(0x9D, 0xFF, 0x3A);  // main glow
        static readonly Color AMBER  = Color.FromArgb(255, 176, 58);      // busy / warning
        static readonly Color DANGER = Color.FromArgb(0xFF, 0x33, 0x47);  // danger only

        static readonly Color TEXT_100 = Color.FromArgb(233, 245, 222);
        static readonly Color TEXT_200 = Color.FromArgb(169, 191, 160);
        static readonly Color TEXT_300 = Color.FromArgb(111, 132, 104);
        static readonly Color TEXT_400 = Color.FromArgb(70, 86, 63);

        static readonly Color LINE = Color.FromArgb(56, 157, 255, 58);   // panel borders

        // ── UI state holders (painted by LauncherForm.UI.cs; no child controls) ──
        Readout txtPath;
        Readout lblHeroTitle, lblHeroSubtitle, lblPathValue, lblPathStatus;
        Readout lblStatusLine, lblProgressPct;
        MetalButton btnPlay, btnInstall, btnChange, btnUninstall;
        MetalButton btnStat, btnData, btnLink, btnMin, btnClose;
        MetalButton btnMain, btnAuto;      // the one main button; the Auto switch of the download location
        MetalButton btnRetest;             // CONNECTION: TEST AGAIN
        readonly MetalButton[] btnDl = new MetalButton[3];   // download server cards
        readonly List<MetalButton> _buttons = new List<MetalButton>();
        BackgroundWorker installWorker, updateWorker, uninstallWorker;

        // ── State ──
        LauncherState _state = LauncherState.Detecting;
        Timer _ambientTimer, _launcherUpdateTimer;
        int _progressValue;
        bool _launcherUpdateInProgress = false;
        readonly bool _shotMode;      // --screenshot: no timers, no network, no detection

        // The VPS since 2026-11-20.
        static string SERVER_HOST = "135.148.218.81";
        static int UPDATE_PORT = 7780;
        static string STATUS_URL = "https://glowrp.online/status.json";   // players online + news

        internal static void UseLocalTestServer()
        {
            SERVER_HOST = "127.0.0.1";
            UPDATE_PORT = LocalTest.Port;
            STATUS_URL = "http://127.0.0.1:" + LocalTest.Port + "/status.json";
        }
#if OWNER_TEST
        const int GAME_PORT = 17779;
#else
        const int GAME_PORT = 7779;
#endif

        // Every file the mod needs on a player's machine. This MUST mirror the
        // server manifest (relay_config.py UPDATE_FILES, the entries that are
        // present on the host): a file missing from this list lets a friend
        // reach "Ready" without it, and a file listed here that the host does
        // not serve keeps the launcher stuck at NeedsInstall forever.
        // Everything here is OUR content (FO4RelayLoader, FO4Relay/FO4RPChar
        // DLLs + ESPs, our SWFs/assets) plus the Address Library bin the
        // CommonLibF4 build reads. No F4SE, Buffout or other third-party mod
        // is required.
        static readonly string[] ExpectedFiles = BuildExpectedFiles();

        static string[] BuildExpectedFiles()
        {
            var l = new List<string>
            {
                "FO4RelayLoader.exe",
            // Lets FO4RelayLoader.exe launch Fallout4.exe directly instead of
            // Steam bouncing to the vanilla launcher (un-injected game = custom
            // SWFs but no plugins / no server). Loader also writes it at runtime.
            "steam_appid.txt",
            @"Data\F4SE\Plugins\FO4Relay.dll",
            @"Data\F4SE\Plugins\FO4RPChar.dll",
            // Address Library for the current Steam build (1.11.240).
            // CommonLibF4 builds the bin filename from the running EXE's
            // version and loads only that file; without the matching bin it
            // resolves no engine address, the plugin stalls at "waiting for
            // RE::Main", and the game boots effectively vanilla. Required so
            // VerifyFiles reports NeedsInstall (not a false "Ready") when
            // absent. The server also serves the 1.11.221 bin, and
            // LaunchGame's version check covers whichever EXE is installed.
            @"Data\F4SE\Plugins\version-1-11-240-0.bin",
            @"version-1-11-240-0.bin",
            @"Data\F4SE\Plugins\FO4Relay.ini",
            @"Data\F4SE\Plugins\FO4RPChar.ini",
                @"Data\F4SE\Plugins\RPLootContainers.txt",
                @"Data\FO4Relay.esp",
                @"Data\FO4RPChar.esp",
                @"Data\MasterRPmap.esp",
                @"Data\MasterRPLoot.esp",
                @"Data\MasterRPSpawns.esp",
                // Menus / overlays (SWFs). Each one is a kAlwaysOpen or
                // RegisterMenu'd movie: a missing SWF = that menu silently
                // never shows for this player.
                @"Data\Interface\MainMenu.swf",
                @"Data\Interface\LoadingMenu.swf",
                @"Data\Interface\ContainerMenu.swf",
                @"Data\Interface\fonts_en.swf",
                @"Data\Interface\RPCharInventory.swf",
                @"Data\Interface\RPCharMap.swf",
                @"Data\Interface\RPCharNamePrompt.swf",
                @"Data\Interface\RPCharSMChargen.swf",
                @"Data\Interface\RPCharSMHotkeyHint.swf",
                @"Data\Interface\RPCharStatsGrid.swf",
                @"Data\Interface\RPCharScrapper.swf",
                @"Data\Interface\RPCharScrapperPrompt.swf",
                @"Data\Interface\RPCharIntroducePrompt.swf",
                @"Data\Interface\RPCharToast.swf",
                @"Data\Interface\RPCharTrade.swf",
                @"Data\Interface\RPCharTradePrompt.swf",
                @"Data\Interface\RPCharRevivePrompt.swf",
                @"Data\Interface\RPCharBank.swf",
                @"Data\Interface\RPCharBankPrompt.swf",
                @"Data\Interface\RPCharCivics.swf",
                @"Data\Interface\RPCharWeaponBench.swf",
                @"Data\Interface\RPCharWeaponBenchPrompt.swf",
                @"Data\Interface\RPCharCrosshair.swf",   // ADS centre dot (2026-11-19)
                @"Data\Interface\RPCharSpeaker.swf",     // overhead speaker icon (voice-icon, 2026-11-19)
                @"Data\Interface\RPCharVoice.swf",       // voice chat settings, F7 (2026-11-19)
                // Menu video + music (menu movie player ignores audio; the
                // song is a looped PCM wav played by FO4RPChar.dll).
                @"Data\Video\MainMenuLoop.bk2",
                @"Data\Video\GameIntro_V3_B.bk2",
                @"Data\Music\Special\MUS_MainTheme.xwm",
                @"Data\Music\Special\RPMenuTheme.wav",
                // Textures, WMQ tower sign, behavior graph.
                @"Data\Textures\Interface\RPCharMap\WorldMap_d.DDS",
                @"Data\Textures\Interface\RPMainMenu\mainmenubg_d.DDS",
                @"Data\Meshes\Actors\Character\Behaviors\WeaponBehavior.hkx",
                @"Data\Meshes\WMQ\wmqsign.nif",
                @"Data\Materials\WQM\wqmsign.bgsm",
                @"Data\Textures\WMQ\wmq.dds",
                @"Data\Meshes\Actors\Character\Behaviors\RaiderRootBehavior.hkx",
                @"Data\Meshes\GlowRP\HeldBucket.nif",    // daily tools held by the handle (2026-11-19)
                @"Data\Meshes\GlowRP\HeldBroom.nif",
                @"Data\F4SE\Plugins\RPLootStripContainers.txt",
            };
            // Super Mutant look v2: 24 tinted BGSMs + 24 recoloured DDS.
            foreach (var kind in new[] { "SMBody_b", "SMHead_h" })
            {
                for (int v = 0; v <= 2; v++)
                for (int t = 1; t <= 4; t++)
                {
                    string stem = kind + v + "_t" + t;
                    l.Add(@"Data\Materials\RPChar\SM\" + stem + ".BGSM");
                    l.Add(@"Data\Textures\RPChar\SM\" + stem + "_d.dds");
                }
            }
            return l.ToArray();
        }

        enum LauncherState
        {
            Detecting, NotFound, Ready, NeedsInstall, Installing, Checking,
            Downloading, Launching, Offline, Error
        }

        public LauncherForm() : this(false, 0f) { }

        LauncherForm(bool shotMode, float forceScale)
        {
            _shotMode = shotMode;
            Text = "Glow RP Launcher";
            // 2026-11-25: taskbar / title icon = the exe's embedded Glow RP icon (csc -win32icon).
            try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BG_0;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.Opaque, true);

            S = forceScale > 0 ? forceScale : PickScale();
            _cw = (int)Math.Round(DW * S);
            _ch = (int)Math.Round(DH * S);
            ClientSize = new Size(_cw, _ch);

            // ── Build UI ──
            BuildUi();

            // ── Workers ──
            installWorker = new BackgroundWorker { WorkerReportsProgress = true };
            installWorker.DoWork += InstallWorker_DoWork;
            installWorker.ProgressChanged += InstallWorker_ProgressChanged;
            installWorker.RunWorkerCompleted += InstallWorker_Completed;

            updateWorker = new BackgroundWorker { WorkerReportsProgress = true };
            updateWorker.DoWork += UpdateWorker_DoWork;
            updateWorker.ProgressChanged += UpdateWorker_ProgressChanged;
            updateWorker.RunWorkerCompleted += UpdateWorker_Completed;

            uninstallWorker = new BackgroundWorker { WorkerReportsProgress = true };
            uninstallWorker.DoWork += UninstallWorker_DoWork;
            uninstallWorker.ProgressChanged += UninstallWorker_ProgressChanged;
            uninstallWorker.RunWorkerCompleted += UninstallWorker_Completed;

            // ── Timers ──
            // 10 Hz: samples the transfer meter and repaints while something moves.
            _ambientTimer = new Timer { Interval = 100 };
            _ambientTimer.Tick += (s, e) => AmbientTick();

            _launcherUpdateTimer = new Timer { Interval = 60000 };
            _launcherUpdateTimer.Tick += (s, e) =>
            {
                // Never self-swap-and-restart while a game-file update is
                // running — it would abort a half-finished download (the big
                // menu videos take minutes). The next tick after the worker
                // finishes picks the launcher update up.
                if (updateWorker != null && updateWorker.IsBusy) return;
                if (installWorker != null && installWorker.IsBusy) return;
                // Likewise never while the game is running: the restart pops a
                // new window, steals foreground focus, and fullscreen Fallout 4
                // minimizes on focus loss. Update next time the game is closed.
                // (The game's main window class is "Fallout4"; asking for that one
                // window replaces a walk over every process on the PC.)
                try
                {
                    if (FindWindow("Fallout4", null) != IntPtr.Zero)
                        return;
                }
                catch { }
                System.Threading.ThreadPool.QueueUserWorkItem(_ => CheckLauncherUpdate());
            };

            SetState(LauncherState.Detecting, "Looking for Fallout 4...");
            if (shotMode) return;

            _ambientTimer.Start();

            // ── Init ──
            Shown += (s, ev) =>
            {
                CleanupStaleLauncherBackup();
                StartLinkProbe();
                StartPlayersPoll();
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    CheckLauncherUpdate();
                    // review3 2026-11-22: the window can be gone by now (closed, or the
                    // self-update is restarting); an exception on this pool thread
                    // would be an unhandled crash.
                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            DetectAndVerify();
                            _launcherUpdateTimer.Start();
                        }));
                    }
                    catch { }
                });
            };
            FormClosed += (s, ev) => { StopLinkProbe(); StopPlayersPoll(); };
        }

        // Borderless, but still minimizable from the taskbar.
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style |= 0x00020000;   // WS_MINIMIZEBOX
                return cp;
            }
        }
    }

    // Debug only (--local-test): the launcher run against a test server on 127.0.0.1. Everything it would keep under
    // Documents or AppData goes into the test folder, the registry is left alone, it never updates itself, and each
    // step is written to trace.log there. Nothing of this is active in a normal start.
    static class LocalTest
    {
        public static string Root;
        public static int Port;
        public static bool On { get { return Root != null; } }

        public static bool Start(string port, string folder)
        {
            if (!int.TryParse(port, out Port) || Port < 1024 || Port > 65535 || !Directory.Exists(folder)) return false;
            Root = Path.GetFullPath(folder);
            return true;
        }

        public static string Folder(Environment.SpecialFolder f)
        {
            if (!On) return Environment.GetFolderPath(f);
            string dir = Path.Combine(Root, f.ToString());
            Directory.CreateDirectory(dir);
            return dir;
        }

        static readonly object _lock = new object();
        public static void Trace(string line)
        {
            if (!On) return;
            lock (_lock)
            {
                try { File.AppendAllText(Path.Combine(Root, "trace.log"), DateTime.Now.ToString("HH:mm:ss.fff ") + line + "\r\n"); } catch { }
            }
        }
    }

    // A piece of launcher text + colour. The logic files set these exactly like
    // the Labels they replace; the form repaints when one changes.
    class Readout
    {
        string _text = "";
        Color _color = Color.White;
        public Action Changed;
        public string Text
        {
            get { return _text; }
            set
            {
                value = value ?? "";
                if (_text == value) return;
                _text = value;
                if (Changed != null) Changed();
            }
        }
        public Color ForeColor
        {
            get { return _color; }
            set
            {
                if (_color == value) return;
                _color = value;
                if (Changed != null) Changed();
            }
        }
    }

    // A clickable region of the window. The form paints its hover / pressed /
    // disabled state and routes the mouse and the keyboard to it.
    class MetalButton
    {
        public RectangleF R;
        public int Kind;          // 0 button, 1 danger button, 2 tab, 3 window button, 4 close, 5 server card
        public bool Active;       // rail tab: this view is shown
        public bool Visible = true;
        public bool Hover, Down;
        public Action Changed;
        bool _enabled = true;
        public bool Enabled
        {
            get { return _enabled; }
            set
            {
                if (_enabled == value) return;
                _enabled = value;
                if (Changed != null) Changed();
            }
        }
        public event EventHandler Click;
        public void Fire()
        {
            var h = Click;
            if (h != null) h(this, EventArgs.Empty);
        }
    }
}
