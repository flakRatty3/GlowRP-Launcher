using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms;

namespace FO4Relay
{
    partial class LauncherForm
    {
        static readonly string[] Scenes = { "Sunset", "Skyline", "Creek", "Overpass" };
        const int HoldMs = 9000, FadeMs = 3500, SlideMs = HoldMs + FadeMs;
        readonly List<Bitmap> _scenes = new List<Bitmap>();
        readonly Stopwatch _sceneTime = new Stopwatch();
        readonly Timer _fadeTimer = new Timer { Interval = 33 };
        bool _skinOk, _forcePlain;
        int _scene;
        float _blend;

        // Resample once per change in the window's pixel dimensions. Only the
        // photograph changes, so the logo, text and controls stay sharp.
        Bitmap LoadScene(string name)
        {
            var image = new Bitmap(_cw, _ch, PixelFormat.Format32bppPArgb);
            try
            {
                using (var g = Graphics.FromImage(image))
                using (var stream = typeof(LauncherForm).Assembly.GetManifestResourceStream(name + ".jpg"))
                using (var photo = Image.FromStream(stream))
                using (var edges = new ImageAttributes())
                {
                    g.Clear(BG_0);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    edges.SetWrapMode(WrapMode.TileFlipXY);
                    float scale = Math.Max((float)_cw / photo.Width, (float)_ch / photo.Height);
                    float w = _cw / scale, h = _ch / scale;
                    var bounds = new Rectangle(0, 0, _cw, _ch);
                    g.DrawImage(photo, bounds, (photo.Width - w) / 2, (photo.Height - h) / 2,
                                w, h, GraphicsUnit.Pixel, edges);

                    // Leave the centre-right open for the landscape. The cool wash is
                    // strongest under the controls and fades to the photo's own colours.
                    using (var tint = new SolidBrush(Color.FromArgb(32, 0, 54, 34)))
                        g.FillRectangle(tint, bounds);
                    using (var left = new LinearGradientBrush(bounds, Color.Black, Color.Transparent, 0f))
                    {
                        left.InterpolationColors = new ColorBlend {
                            Positions = new[] { 0f, .34f, .64f, 1f },
                            Colors = new[] { Shade(207), Shade(154), Shade(16), Shade(5) }
                        };
                        g.FillRectangle(left, bounds);
                    }
                    using (var rim = new LinearGradientBrush(bounds, Color.Black, Color.Transparent, 90f))
                    {
                        rim.InterpolationColors = new ColorBlend {
                            Positions = new[] { 0f, .20f, .55f, .80f, 1f },
                            Colors = new[] { Shade(174), Shade(15), Shade(0), Shade(96), Shade(230) }
                        };
                        g.FillRectangle(rim, bounds);
                    }
                }
                return image;
            }
            catch { image.Dispose(); throw; }
        }

        static Color Shade(int alpha) { return Color.FromArgb(alpha, 1, 16, 13); }

        Bitmap _logo;
        bool _backgroundReady;
        void EnsureBackground()
        {
            if (_backgroundReady) return;
            _backgroundReady = true;
            if (_forcePlain) return;
            foreach (string name in Scenes)
            {
                try { _scenes.Add(LoadScene(name)); }
                catch (Exception ex) { Debug.WriteLine(name + ": " + ex.Message); }
            }
            try
            {
                using (var stream = typeof(LauncherForm).Assembly.GetManifestResourceStream("GlowRPLogo.png"))
                using (var logo = Image.FromStream(stream))
                {
                    int width = (int)Math.Round(260 * S * K);
                    _logo = new Bitmap(logo, width, width * logo.Height / logo.Width);
                    _skinOk = true;
                }
            }
            catch (Exception ex) { Debug.WriteLine(ex.Message); }
            if (!_shotMode && _scenes.Count > 1 && !_sceneTime.IsRunning)
            {
                _fadeTimer.Tick += (s, e) => AnimateScenes();
                _sceneTime.Start();
            }
        }

        void SeekScene(long ms)
        {
            if (_scenes.Count < 2) return;
            _scene = (int)(ms / SlideMs % _scenes.Count);
            float t = Math.Max(0, ms % SlideMs - HoldMs) / (float)FadeMs;
            _blend = t * t * (3f - 2f * t);
        }

        // The meter's 100 ms tick wakes the fade. No repaint loop on a still,
        // and no decoding, disk reads or per-frame bitmap allocation.
        void AnimateScenes()
        {
            if (!_sceneTime.IsRunning) return;
            if (!Visible || WindowState == FormWindowState.Minimized)
            {
                _fadeTimer.Stop();
                return;
            }
            int last = _scene;
            float opacity = _blend;
            SeekScene(_sceneTime.ElapsedMilliseconds);
            _fadeTimer.Enabled = _blend > 0;
            if (opacity != _blend || last != _scene) Invalidate();
        }

        void DrawBackground(Graphics g)
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            if (_scenes.Count > 0) g.DrawImageUnscaled(_scenes[_scene], 0, 0);
            else g.Clear(BG_0);
            g.CompositingMode = CompositingMode.SourceOver;
            if (_blend > 0)
            {
                using (var blend = new ImageAttributes())
                {
                    blend.SetColorMatrix(new ColorMatrix { Matrix33 = _blend });
                    g.DrawImage(_scenes[(_scene + 1) % _scenes.Count], new Rectangle(0, 0, _cw, _ch),
                                0, 0, _cw, _ch, GraphicsUnit.Pixel, blend);
                }
            }
            if (_logo != null) g.DrawImageUnscaled(_logo, (int)(32 * S * K), (int)(80 * S * K) - _logo.Height / 2);
        }

        void ResetBackground()
        {
            foreach (var scene in _scenes) scene.Dispose();
            _scenes.Clear();
            if (_logo != null) { _logo.Dispose(); _logo = null; }
            _scene = 0;
            _blend = 0;
            _skinOk = _backgroundReady = false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _fadeTimer.Dispose();
                if (_ambientTimer != null) _ambientTimer.Dispose();
                if (_launcherUpdateTimer != null) _launcherUpdateTimer.Dispose();
                ResetBackground();
            }
            base.Dispose(disposing);
        }

        static GraphicsPath RR(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
