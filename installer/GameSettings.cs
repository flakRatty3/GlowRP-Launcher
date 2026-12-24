using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace FO4Relay
{
    // Fallout 4's own settings files (Documents\My Games\Fallout4\Fallout4Prefs.ini
    // and Fallout4Custom.ini), prepared before every launch (LaunchGame).
    //
    // Why this exists (2026-11-20):
    //  * The launcher used to save these files as UTF-8 WITH a byte-order mark.
    //    Fallout 4 reads its INIs through the ANSI profile API, which then sees
    //    "\xEF\xBB\xBF[Display]" as the first line: the first section is invisible
    //    to the game, so the launcher's "Borderless, not fullscreen" keys never
    //    applied, and the game appended a second [Display] section of its own
    //    (bFull Screen=1: exclusive fullscreen, the mode that crashes on alt-tab).
    //    Every write here is BOM-free, and Normalize() repairs files that already
    //    have a BOM or duplicate sections (later values win, which is what the
    //    game was effectively using).
    //  * Our loader starts Fallout4.exe directly, so players never see
    //    Bethesda's launcher and its "Detect" quality step. ApplyRecommendedOnce()
    //    does the equivalent once per PC: the game's own Low/Medium/High/Ultra.ini
    //    preset picked from the graphics card's memory. After that, a player's
    //    own changes (e.g. through Fallout4Launcher.exe) are left alone.
    //  * EnforceFullscreenBorderless() runs every launch: borderless window at the
    //    primary monitor's real resolution, which looks fullscreen and alt-tabs
    //    safely.
    static class GameSettings
    {
        static readonly Encoding NoBom = new UTF8Encoding(false);
        const string RegKey = @"Software\GlowRP\Launcher";
        const string RegPreset = "RecommendedGraphics";

        // The private owner launcher runs the real game. Only its temporary
        // session profile and restore journal need Windows' real known folders.
        public static string ProfileFolder(Environment.SpecialFolder folder)
        {
#if OWNER_TEST
            return Environment.GetFolderPath(folder);
#else
            return LocalTest.Folder(folder);
#endif
        }

        public static string MyGamesDir
        {
            get
            {
                return Path.Combine(ProfileFolder(Environment.SpecialFolder.MyDocuments),
                                    "My Games", "Fallout4");
            }
        }

        // Everything LaunchGame needs; returns a one-line summary for the log/status.
        public static string PrepareForLaunch(string gamePath)
        {
            string dir = MyGamesDir;
            Directory.CreateDirectory(dir);
            string prefsPath = Path.Combine(dir, "Fallout4Prefs.ini");
            string customPath = Path.Combine(dir, "Fallout4Custom.ini");

            Ini prefs;
            if (File.Exists(prefsPath)) prefs = Ini.Load(prefsPath);
            else
            {
                // First launch on this PC: start from the game's own default prefs,
                // the file Bethesda's launcher copies here.
                string template = Path.Combine(gamePath, "Fallout4", "Fallout4Prefs.ini");
                prefs = File.Exists(template) ? Ini.Load(template) : new Ini();
            }

            string applied = ApplyRecommendedOnce(prefs, gamePath);
            int w, h;
            EnforceFullscreenBorderless(prefs, out w, out h);
            prefs.Save(prefsPath);

            // Custom.ini: same BOM / duplicate-section repair, and the window at
            // the top-left (the dev two-window script moves it with iLocation).
            Ini custom = File.Exists(customPath) ? Ini.Load(customPath) : new Ini();
            custom.Set("Display", "iLocation X", "0");
            custom.Set("Display", "iLocation Y", "0");
            // No vanilla boot intro, on every launch (2026-11-22): an empty
            // sIntroSequence makes the engine skip the "Please Stand By" /
            // logo intro and its music and open straight on our title screen.
            // EnsureArchiveInvalidation only ADDS the key when the file has no
            // such text at all; this also repairs a file where it holds a value.
            custom.Set("General", "sIntroSequence", "");
            // No vanilla title theme (2026-11-22, agent survival-audio): the engine
            // starts MUS_MainTheme from the main-menu update while this is 1, before
            // our DLLs are injected. FO4RPChar.dll writes the same key at run time
            // (VanillaMenuMusic.cpp); here it also covers the very first launch.
            // In the built exe since 1.4.1.0.
            custom.Set("General", "bPlayMainMenuMusic", "0");
            custom.Save(customPath);

            return string.Format("display {0}x{1} borderless fullscreen{2}", w, h,
                                 applied == null ? "" : ", graphics preset " + applied);
        }

        public static void EnforceFullscreenBorderless(Ini prefs, out int w, out int h)
        {
            ScreenPixels(out w, out h);
            prefs.Set("Display", "bFull Screen", "0");      // Bethesda's key has a space
            prefs.Set("Display", "bBorderless", "1");
            prefs.Set("Display", "bMaximizeWindow", "1");
            prefs.Set("Display", "bTopMostWindow", "0");
            if (w >= 640 && h >= 480)
            {
                prefs.Set("Display", "iSize W", w.ToString());
                prefs.Set("Display", "iSize H", h.ToString());
            }
        }

        // Applies the recommended preset the first time this PC launches through
        // a launcher that has this code. Returns the preset name, or null.
        static string ApplyRecommendedOnce(Ini prefs, string gamePath)
        {
            if (LocalTest.On) return null;      // the preset is remembered in the registry
            string done = null;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RegKey))
                    if (k != null) done = k.GetValue(RegPreset) as string;
            }
            catch { }
            if (!string.IsNullOrEmpty(done)) return null;

            long vram = MaxVideoMemoryBytes();
            string preset = PresetFor(vram);
            string presetPath = Path.Combine(gamePath, preset + ".ini");
            if (!File.Exists(presetPath)) return null;

            Ini p = Ini.Load(presetPath);
            foreach (var sec in p.Sections)
                foreach (var kv in sec.Keys)
                    prefs.Set(sec.Name, kv.Key, kv.Value);
            // FO4's physics and scripts misbehave above 60 fps: keep vsync on.
            prefs.Set("Display", "iPresentInterval", "1");

            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RegKey))
                    k.SetValue(RegPreset, preset + " (" + (vram >> 20) + " MB VRAM, " +
                               DateTime.Now.ToString("yyyy-MM-dd") + ")");
            }
            catch { }
            return preset;
        }

        // Rough match of Bethesda's own detection, by video memory.
        // Cards report a little under their nominal size (an 8 GB RTX 4060
        // reports 8188 MB), so the cut-offs sit just below 8 / 4 / 2 GB.
        public static string PresetFor(long vramBytes)
        {
            long mb = vramBytes >> 20;
            if (vramBytes <= 0) return "High";      // unknown: a safe middle
            if (mb >= 7600) return "Ultra";
            if (mb >= 3600) return "High";
            if (mb >= 1800) return "Medium";
            return "Low";
        }

        // Largest dedicated video memory any graphics adapter reports, asked from
        // DXGI the way a game does (DXGI_ADAPTER_DESC.DedicatedVideoMemory, 64-bit
        // on a 64-bit process). 0 when unknown.
        // 1.4.1.0: this used to walk the display-adapter driver class under
        // HKLM\SYSTEM\CurrentControlSet\Control\Class; reading video-driver keys is
        // what sandbox / virtual-machine detection does, so scanners scored it.
        public static long MaxVideoMemoryBytes()
        {
            long best = 0;
            object fo = null;
            try
            {
                Guid iid = typeof(IDXGIFactory).GUID;
                if (CreateDXGIFactory(ref iid, out fo) < 0 || fo == null) return 0;
                var factory = (IDXGIFactory)fo;
                for (uint i = 0; i < 16; i++)
                {
                    IDXGIAdapter adapter;
                    if (factory.EnumAdapters(i, out adapter) < 0 || adapter == null) break;
                    try
                    {
                        DXGI_ADAPTER_DESC d;
                        if (adapter.GetDesc(out d) >= 0)
                        {
                            long v = (long)d.DedicatedVideoMemory.ToUInt64();
                            if (v > best) best = v;
                        }
                    }
                    finally { Marshal.ReleaseComObject(adapter); }
                }
            }
            catch { }
            finally { if (fo != null) try { Marshal.ReleaseComObject(fo); } catch { } }
            return best;
        }

        [DllImport("dxgi.dll")]
        static extern int CreateDXGIFactory(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object factory);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DXGI_ADAPTER_DESC
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
            public uint VendorId, DeviceId, SubSysId, Revision;
            public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
            public uint LuidLow; public int LuidHigh;
        }

        // Only the methods used are named; the others keep the vtable order.
        [ComImport, Guid("7b7166ec-21c7-44ae-b21a-c9ae321ae369"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDXGIFactory
        {
            [PreserveSig] int SetPrivateData(ref Guid name, uint size, IntPtr data);
            [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unk);
            [PreserveSig] int GetPrivateData(ref Guid name, ref uint size, IntPtr data);
            [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
            [PreserveSig] int EnumAdapters(uint index, out IDXGIAdapter adapter);
        }

        [ComImport, Guid("2411e7e1-12ac-4ccf-bd14-9798e8534dc0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDXGIAdapter
        {
            [PreserveSig] int SetPrivateData(ref Guid name, uint size, IntPtr data);
            [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unk);
            [PreserveSig] int GetPrivateData(ref Guid name, ref uint size, IntPtr data);
            [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
            [PreserveSig] int EnumOutputs(uint index, out IntPtr output);
            [PreserveSig] int GetDesc(out DXGI_ADAPTER_DESC desc);
        }

        // The primary monitor's real pixel size, even when Windows scaling is on
        // and this process isn't DPI-aware (Screen.Bounds would be scaled down).
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] static extern int GetDeviceCaps(IntPtr hdc, int index);
        const int DESKTOPVERTRES = 117, DESKTOPHORZRES = 118;

        public static void ScreenPixels(out int w, out int h)
        {
            w = h = 0;
            IntPtr dc = GetDC(IntPtr.Zero);
            try
            {
                w = GetDeviceCaps(dc, DESKTOPHORZRES);
                h = GetDeviceCaps(dc, DESKTOPVERTRES);
            }
            finally { ReleaseDC(IntPtr.Zero, dc); }
        }

        // ---- a small, order-keeping INI model -------------------------------
        public class Section
        {
            public string Name;
            public List<KeyValuePair<string, string>> Keys = new List<KeyValuePair<string, string>>();
            public List<string> Other = new List<string>();   // comments etc., kept as they are
        }

        public class Ini
        {
            public List<Section> Sections = new List<Section>();

            public Section Get(string name, bool create)
            {
                foreach (var s in Sections)
                    if (string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) return s;
                if (!create) return null;
                var n = new Section { Name = name };
                Sections.Add(n);
                return n;
            }

            public void Set(string section, string key, string value)
            {
                var s = Get(section, true);
                for (int i = 0; i < s.Keys.Count; i++)
                    if (string.Equals(s.Keys[i].Key, key, StringComparison.OrdinalIgnoreCase))
                    {
                        s.Keys[i] = new KeyValuePair<string, string>(s.Keys[i].Key, value);
                        return;
                    }
                s.Keys.Add(new KeyValuePair<string, string>(key, value));
            }

            // Reads any INI: strips a BOM, merges repeated sections into the first
            // one (later values win), keeps key order.
            public static Ini Load(string path)
            {
                var ini = new Ini();
                Section cur = null;
                foreach (string raw in File.ReadAllLines(path))
                {
                    string t = raw.Trim().TrimStart('﻿').Trim();
                    if (t.Length == 0) continue;
                    if (t.StartsWith("[") && t.EndsWith("]"))
                    {
                        cur = ini.Get(t.Substring(1, t.Length - 2).Trim(), true);
                        continue;
                    }
                    if (cur == null) cur = ini.Get("", true);
                    int eq = t.IndexOf('=');
                    if (eq <= 0 || t.StartsWith(";") || t.StartsWith("#"))
                    {
                        cur.Other.Add(t);
                        continue;
                    }
                    ini.Set(cur.Name, t.Substring(0, eq).Trim(), t.Substring(eq + 1));
                }
                return ini;
            }

            public void Save(string path)
            {
                var sb = new StringBuilder();
                foreach (var s in Sections)
                {
                    if (s.Keys.Count == 0 && s.Other.Count == 0) continue;
                    if (s.Name.Length > 0) sb.Append('[').Append(s.Name).Append("]\r\n");
                    foreach (var kv in s.Keys) sb.Append(kv.Key).Append('=').Append(kv.Value).Append("\r\n");
                    foreach (var o in s.Other) sb.Append(o).Append("\r\n");
                    sb.Append("\r\n");
                }
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), NoBom);
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
        }
    }
}
