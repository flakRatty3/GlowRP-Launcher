using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace FO4Relay
{
    enum GraphicsMode { Unset, Performance, Vanilla, High }

    static class GraphicsOptions
    {
        // Keep this path stable across updates. Its presence also records
        // that this Windows profile already saw the automatic picker.
        static string Config
        {
            get { return Path.Combine(LocalTest.Folder(Environment.SpecialFolder.LocalApplicationData),
                                      "GlowRP", "graphics-v1.txt"); }
        }

        public static GraphicsMode Read()
        {
            if (!File.Exists(Config)) return GraphicsMode.Unset;
            switch (File.ReadAllText(Config).Trim())
            {
                case "Vanilla": return GraphicsMode.Vanilla;
                case "High": return GraphicsMode.High;
                case "Performance": return GraphicsMode.Performance;
                default: return GraphicsMode.Vanilla;
            }
        }

        public static bool ShouldShow(bool edit, out GraphicsMode current)
        {
            current = Read();
            if (current != GraphicsMode.Unset) return edit;
            // Claim first play before opening the window. Escape, closing the
            // launcher or a second simultaneous launch must not prompt again.
            try { Save(GraphicsMode.Vanilla, true); }
            catch (IOException) when (File.Exists(Config))
            {
                current = Read();
                return edit;
            }
            return true;
        }

        public static void Save(GraphicsMode mode, bool firstOnly = false)
        {
            if (mode < GraphicsMode.Performance || mode > GraphicsMode.High)
                throw new ArgumentOutOfRangeException("mode");
            string path = Config;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(tmp, mode.ToString());
                if (!firstOnly && File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        // Planning estimates for the current pixel count, not a GPU benchmark.
        public static int Estimate(GraphicsMode mode, int w, int h)
        {
            long pixels = (long)w * h;
            int band = pixels <= 2304000 ? 0 : pixels <= 4100000 ? 1 : pixels <= 9000000 ? 2 : 3;
            if (mode == GraphicsMode.High) return 6 + 2 * band;
            return (mode == GraphicsMode.Performance ? 2 : 4) + band;
        }

        public static GameSettings.Ini Overrides(GraphicsMode mode)
        {
            if (mode != GraphicsMode.High && mode != GraphicsMode.Performance) return null;
            bool high = mode == GraphicsMode.High;
            var p = new GameSettings.Ini();
            string on = high ? "1" : "0";
            // Quality settings only. Timing, screen size, archive lists, controls
            // and actor fade distance stay independent of this selection.
            p.Set("Display", "iTexMipMapSkip", high ? "0" : "1");
            p.Set("Display", "iMaxAnisotropy", high ? "16" : "4");
            p.Set("Display", "sAntialiasing", high ? "TAA" : "FXAA");
            p.Set("Display", "iShadowMapResolution", high ? "4096" : "1024");
            p.Set("Display", "fShadowDistance", high ? "10000" : "3000");
            p.Set("Display", "fDirShadowDistance", high ? "10000" : "3000");
            p.Set("Display", "iDirShadowSplits", high ? "3" : "2");
            p.Set("Display", "uiShadowFilter", high ? "3" : "1");
            p.Set("Display", "iMaxFocusShadows", high ? "4" : "0");
            p.Set("Display", "bVolumetricLightingEnable", on);
            p.Set("Display", "iVolumetricLightingQuality", high ? "2" : "0");
            p.Set("Display", "bSAOEnable", on);
            p.Set("Display", "bEnableWetnessMaterials", on);
            p.Set("Display", "bEnableRainOcclusion", on);
            p.Set("LightingShader", "bScreenSpaceReflections", on);
            p.Set("LightingShader", "bScreenSpaceSubsurfaceScattering", on);
            p.Set("Grass", "fGrassStartFadeDistance", high ? "7000" : "2500");
            p.Set("TerrainManager", "fTreeLoadDistance", high ? "75000" : "25000");
            p.Set("LOD", "fLODFadeOutMultObjects", high ? "30" : "6");
            p.Set("Display", "iMaxDecalsPerFrame", high ? "100" : "10");
            p.Set("Decals", "uMaxDecals", high ? "1000" : "150");
            return p;
        }
    }

    partial class LauncherForm
    {
        MetalButton btnGraphics;
        GraphicsMode graphicsMode;

        GraphicsAssets LoadGraphics(string game)
        {
            string folder = Path.Combine(game, @"Data\GlowGraphics");
            if (graphicsMode != GraphicsMode.Performance || !File.Exists(Path.Combine(folder, "Performance.idx")) ||
                Directory.Exists(Path.Combine(folder, "Cache")))
                return GraphicsAssets.Mount(game, graphicsMode);

            using (var window = new Form { Text = "Glow RP", StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog, ShowInTaskbar = false, ControlBox = false,
                BackColor = Color.FromArgb(11,23,21), ClientSize = new Size(480,115) })
            using (var worker = new System.ComponentModel.BackgroundWorker())
            {
                window.Controls.Add(new Label { ForeColor = Color.White, Bounds = new Rectangle(22,18,445,55),
                    Text = "Preparing Performance textures from your Fallout 4 files.\r\nThis may take a moment on first launch." });
                window.Controls.Add(new ProgressBar { Style = ProgressBarStyle.Marquee,
                    Bounds = new Rectangle(22,78,436,10) });
                Exception error = null;
                GraphicsAssets result = null;
                worker.DoWork += (s,e) => e.Result = GraphicsAssets.Mount(game, GraphicsMode.Performance);
                worker.RunWorkerCompleted += (s,e) => {
                    error = e.Error;
                    if (error == null) result = (GraphicsAssets)e.Result;
                    window.DialogResult = DialogResult.OK;
                };
                window.Shown += (s,e) => worker.RunWorkerAsync();
                window.FormClosing += (s,e) => { if (worker.IsBusy) e.Cancel = true; };
                window.ShowDialog(this);
                if (error != null) throw new IOException("Could not prepare graphics. " + error.Message, error);
                if (result == null) throw new IOException("Graphics preparation was interrupted.");
                return result;
            }
        }

        bool ChooseGraphics(bool edit)
        {
#if !OWNER_TEST
            if (LocalTest.On) return true; // unattended launcher harness
#endif
            try
            {
                if (!GraphicsOptions.ShouldShow(edit, out graphicsMode)) return true;
                int w, h;
                GameSettings.ScreenPixels(out w, out h);
                using (var picker = new GraphicsPicker(graphicsMode, w, h, GameSettings.MaxVideoMemoryBytes()))
                {
                    if (picker.ShowDialog(this) != DialogResult.OK) return false;
                    GraphicsOptions.Save(picker.Choice);
                    graphicsMode = picker.Choice;
                }
                return true;
            }
            catch (Exception e)
            {
                MessageBox.Show(this, "Glow couldn't save a graphics preference. Your normal settings will be used.\n\n" +
                    e.Message, "Glow RP", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                graphicsMode = GraphicsMode.Vanilla;
                return true;
            }
        }
    }

    sealed class GraphicsPicker : Form
    {
        public GraphicsMode Choice { get; private set; }
        static readonly Color Lime = Color.FromArgb(184, 248, 104);
        static readonly Color Soft = Color.FromArgb(183, 204, 193);
        readonly float scale;
        readonly int width, height;
        readonly long memory;
        readonly GraphicsMode current;
        int S(int v) { return (int)Math.Round(v * scale); }

        public GraphicsPicker(GraphicsMode selected, int w, int h, long vram)
        {
            width = w; height = h; memory = vram; current = selected;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = MaximizeBox = ShowInTaskbar = ShowIcon = false;
            StartPosition = FormStartPosition.CenterParent;
            Text = "Glow RP   /   Graphics";
            BackColor = Color.FromArgb(11, 23, 21);
            DoubleBuffered = true;
            var area = Screen.PrimaryScreen.WorkingArea;
            using (var g = CreateGraphics())
                scale = Math.Min(Math.Max(g.DpiX / 96f, 1f), Math.Min((area.Height - 80) / 470f, (area.Width - 36) / 660f));
            ClientSize = new Size(S(660), S(470));
            AddChoice(GraphicsMode.Vanilla, 110, "Vanilla graphics", "Keep your regular Fallout 4 graphics settings.");
            AddChoice(GraphicsMode.High, 201, "High graphics", "Richer lighting, detailed rocks, a starry sky and sharper shadows.");
            AddChoice(GraphicsMode.Performance, 292, "Performance", "Lower VRAM use. Builds a 460 MiB cache from your game files.");
            ActiveControl = Controls[selected == GraphicsMode.High ? 1 : selected == GraphicsMode.Performance ? 2 : 0];
        }

        void Line(Graphics g, string text, int left, int top, int size, Color color, bool bold = false)
        {
            using (var f = new Font("Segoe UI", size * scale, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(color)) g.DrawString(text, f, brush, S(left), S(top));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            string resolution = width > 0 && height > 0 ? width + " × " + height : "Display size unknown";
            string gpu = memory > 0 ? (memory / 1073741824.0).ToString("0.#") + " GB dedicated VRAM detected" : "VRAM unknown";
            Line(g, "GLOW RP     /     VIDEO", 25, 17, 13, Lime, true);
            Line(g, "Choose your graphics", 23, 35, 29, Color.White, true);
            Line(g, resolution + "     •     " + gpu, 26, 77, 15, Soft);
            Line(g, "VRAM estimates vary by area and player count.", 26, 390, 14, Soft);
            Line(g, "Change this later in Files  ›  Graphics. Applies on the next launch.", 26, 418, 15, Color.White);
        }

        void AddChoice(GraphicsMode mode, int y, string title, string note)
        {
            int gb = GraphicsOptions.Estimate(mode, width, height);
            var b = new Button {
                AccessibleName = title + ", estimated " + gb + " GB VRAM", AccessibleDescription = note,
                Bounds = new Rectangle(S(26), S(y), S(608), S(81)), Cursor = Cursors.Hand,
                BackColor = Color.FromArgb(23, 43, 37), FlatStyle = FlatStyle.Flat, TabIndex = Controls.Count
            };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(36, 64, 47);
            b.FlatAppearance.MouseDownBackColor = Color.FromArgb(50, 78, 55);
            b.Paint += (s, e) => {
                var g = e.Graphics;
                bool hot = b.Focused || b.ClientRectangle.Contains(b.PointToClient(Cursor.Position));
                using (var pen = new Pen(hot ? Lime : Color.FromArgb(58, 84, 70), Math.Max(1, S(2))))
                    g.DrawRectangle(pen, 1, 1, b.Width - 3, b.Height - 3);
                Line(g, title, 17, 12, 21, Color.White, true);
                if (current == mode) Line(g, "SAVED", 235, 17, 13, Lime, true);
                Line(g, "Est. " + gb + " GB VRAM", 451, 16, 16,
                     memory > 0 && memory / 1073741824.0 + 0.25 < gb ? Color.FromArgb(255, 199, 93) : Lime, true);
                Line(g, note, 18, 45, 15, Soft);
            };
            b.Click += (s, e) => { Choice = mode; DialogResult = DialogResult.OK; };
            Controls.Add(b);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys key)
        {
            if (key == Keys.Escape) { DialogResult = DialogResult.Cancel; return true; }
            if (key == Keys.Down || key == Keys.Up)
                return SelectNextControl(ActiveControl, key == Keys.Down, true, true, true);
            return base.ProcessCmdKey(ref msg, key);
        }
    }
}
