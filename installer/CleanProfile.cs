using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FO4Relay
{
    // Fallout 4 reads these files from Windows' real profile folders. Lease
    // them only while Glow runs and journal the originals before any swap.
    sealed partial class CleanProfile : IDisposable
    {
        static readonly Encoding Utf8 = new UTF8Encoding(false);
        const string GamepadSetting = "bGamepadEnable";
        const string ManagedGamepadVersion = "; GlowRP managed Controller preference v1";
        const string GamepadMarker = "GlowRP-gamepad-default.txt";
        static readonly string[] PluginNames =
        {
            "FO4RPChar.esp", "FO4Relay.esp", "MasterRPmap.esp", "MasterRPLoot.esp", "MasterRPSpawns.esp"
        };
        static readonly string[] GameProcessNames = { "Fallout4", "Fallout4Launcher", "FO4RelayLoader" };
        static readonly HashSet<string> PreferenceSections = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Display", "Imagespace", "Pipboy", "VATS", "Main", "LightingShader", "Interface", "Controls",
            "Gameplay", "Particles", "SaveGame", "AudioMenu", "Water", "TerrainManager", "Grass", "Decals", "LOD"
        };
        const FileAttributes RestorableAttributes =
            FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive |
            FileAttributes.Temporary | FileAttributes.NotContentIndexed;

        readonly string root;
        readonly string journal;
        readonly string[] targets;
        GameSettings.Ini stockPreferences;
        FileStream lease;
        bool keepPreferences;
        bool importManualPreferences;
        string initialGamepad;

        CleanProfile(string root, FileStream lease)
        {
            this.root = root;
            this.lease = lease;
            journal = Path.Combine(root, "profile-restore");
            string docs = GameSettings.MyGamesDir;
            string app = Path.Combine(GameSettings.ProfileFolder(Environment.SpecialFolder.LocalApplicationData), "Fallout4");
            targets = new[]
            {
                Path.Combine(docs, "Fallout4.ini"),
                Path.Combine(docs, "Fallout4Prefs.ini"),
                Path.Combine(docs, "Fallout4Custom.ini"),
                Path.Combine(app, "plugins.txt"),
                Path.Combine(app, "loadorder.txt"),
                Path.Combine(app, "DLCList.txt"),
                Path.Combine(app, "UserDownloadedContent.txt"),
                Path.Combine(docs, GamepadMarker)
            };
        }

        public static bool GameRunning()
        {
            foreach (string name in GameProcessNames)
            {
                var matches = Process.GetProcessesByName(name);
                try
                {
                    if (matches.Any(p => !p.HasExited)) return true;
                }
                finally
                {
                    foreach (var process in matches) process.Dispose();
                }
            }
            return false;
        }

        static void RequireGameClosed()
        {
            if (GameRunning())
                throw new IOException("Close Fallout 4 and its loader before changing the Fallout 4 profile.");
        }

        static string ProfileRoot()
        {
            return Path.Combine(GameSettings.ProfileFolder(Environment.SpecialFolder.LocalApplicationData), "GlowRP", "CleanProfile");
        }

        static FileStream Acquire(string root)
        {
            Directory.CreateDirectory(root);
            try
            {
                return new FileStream(Path.Combine(root, "game-profile.lock"), FileMode.OpenOrCreate,
                                      FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                throw new IOException("Another Glow launcher owns the Fallout 4 profile, or its lock is unavailable.", ex);
            }
        }

        public static void RecoverIfNeeded()
        {
            string root = ProfileRoot();
            if (!Directory.Exists(Path.Combine(root, "profile-restore")) || GameRunning()) return;
            using (var lease = Acquire(root))
            {
                var profile = new CleanProfile(root, lease);
                if (Directory.Exists(profile.journal)) profile.Restore(true);
            }
        }

        public static CleanProfile Begin(string managedGamePath, bool importManualPreferences = false)
        {
            RequireGameClosed();
            string root = ProfileRoot();
            var lease = Acquire(root);

            try
            {
                var profile = new CleanProfile(root, lease);
                RequireGameClosed();
                if (Directory.Exists(profile.journal)) profile.Restore(true);
                profile.importManualPreferences = importManualPreferences;
                profile.Install(managedGamePath);
                return profile;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct FindData
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
            public uint SizeHigh, SizeLow, ReparseTag, Reserved;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternativeName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindFirstFile(string path, out FindData result);

        [DllImport("kernel32.dll")]
        static extern bool FindClose(IntPtr handle);

        static bool IsCloudFile(string name)
        {
            FindData data;
            IntPtr handle = FindFirstFile(name, out data);
            if (handle == new IntPtr(-1)) return false;
            FindClose(handle);
            // Windows Cloud Files tags, including OneDrive placeholders.
            return (data.ReparseTag & 0xffff0fffU) == 0x9000001aU;
        }

        static FileAttributes? ProfileAttributes(string name)
        {
            try
            {
                var attr = File.GetAttributes(name);
                if ((attr & FileAttributes.Directory) != 0 ||
                    ((attr & FileAttributes.ReparsePoint) != 0 && !IsCloudFile(name)))
                    throw new IOException("Expected a regular profile file at " + name);
                return attr & RestorableAttributes;
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        static void SetAttributes(string path, FileAttributes attributes)
        {
            File.SetAttributes(path, attributes == 0 ? FileAttributes.Normal : attributes);
        }

        static void MakeWritable(string target, FileAttributes attributes)
        {
            if ((attributes & FileAttributes.ReadOnly) != 0)
                SetAttributes(target, attributes & ~FileAttributes.ReadOnly);
        }

        static void WriteNew(string name, byte[] bytes)
        {
            using (var file = new FileStream(name, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes, 0, bytes.Length);
                file.Flush(true);
            }
        }

        static void ReplaceFile(string target, byte[] bytes)
        {
            string folder = Path.GetDirectoryName(target);
            Directory.CreateDirectory(folder);
            string temp = Path.Combine(folder, ".glowrp-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                WriteNew(temp, bytes);
                var previous = ProfileAttributes(target);
                if (previous.HasValue)
                {
                    MakeWritable(target, previous.Value);
                    File.Replace(temp, target, null);
                }
                else File.Move(temp, target);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        static string BackupName(string folder, int index)
        {
            return Path.Combine(folder, index + ".original");
        }

        static void RemoveSnapshot(string folder)
        {
            foreach (string file in Directory.EnumerateFiles(folder)) File.Delete(file);
            Directory.Delete(folder);
        }

        void Install(string game)
        {
            string stage = Path.Combine(root, "profile-build-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            byte[][] clean;
            try
            {
                string ini = Path.Combine(stage, "base.ini");
                var vanilla = GameSettings.Ini.Load(Path.Combine(game, "Fallout4_Default.ini"));
                vanilla.Set("General", "sLocalSavePath", @"GlowRP Saves\");
                vanilla.Save(ini);
                string prefs = Path.Combine(stage, "base-prefs.ini");
                PreparePreferences(Path.Combine(game, "Fallout4", "Fallout4Prefs.ini"), prefs);
                clean = new[]
                {
                    File.ReadAllBytes(ini),
                    File.ReadAllBytes(prefs),
                    Utf8.GetBytes("[General]\r\nsLocalSavePath=GlowRP Saves\\\r\n" +
                                  "[Archive]\r\nbInvalidateOlderFiles=1\r\nsResourceDataDirsFinal=\r\n"),
                    Lines(PluginNames.Select(x => "*" + x)),
                    Lines(PluginNames),
                    new byte[0],
                    new byte[0],
                    // The runtime uses this marker to skip its own one-time
                    // default. The launcher has already initialized this lease.
                    Utf8.GetBytes("Glow RP controller defaults are managed by the launcher during this session.\r\n")
                };
                File.Delete(ini);
                File.Delete(prefs);
                Directory.CreateDirectory(Path.Combine(GameSettings.MyGamesDir, "GlowRP Saves"));

                var attributes = new string[targets.Length];
                for (int i = 0; i < targets.Length; ++i)
                {
                    var attr = ProfileAttributes(targets[i]);
                    attributes[i] = attr.HasValue ? ((int)attr.Value).ToString() : "-";
                    if (attr.HasValue) WriteNew(BackupName(stage, i), File.ReadAllBytes(targets[i]));
                }
                WriteNew(Path.Combine(stage, "targets"), Lines(targets));
                WriteNew(Path.Combine(stage, "attributes"), Lines(attributes));
                RequireGameClosed();
                Directory.Move(stage, journal);
            }
            finally
            {
                if (Directory.Exists(stage)) RemoveSnapshot(stage);
            }

            try
            {
                for (int i = 0; i < targets.Length; ++i) ReplaceFile(targets[i], clean[i]);
            }
            catch (Exception installError)
            {
                try { Restore(false); }
                catch (Exception restoreError)
                {
                    throw new IOException("Glow could not prepare the profile or restore it. Recovery saved at " + journal,
                                          new AggregateException(installError, restoreError));
                }
                throw;
            }
        }

        string StoredPreferences
        {
            get {
#if OWNER_TEST
                return Path.Combine(LocalTest.Root, "OwnerPrefs.ini");
#else
                return Path.Combine(root, "Fallout4Prefs.ini");
#endif
            }
        }

        // A few settings are written by Fallout itself after the first launch,
        // even when the shipping template doesn't list them. Only these known
        // controls may join the stock key list. No archive or plugin paths.
        static readonly HashSet<string> AdditionalPreferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Display.iTexMipMapSkip", "Display.bEnableRainOcclusion", "Display.sAntiAliasing",
            "Display.iMaxAnisotropy", "Interface.uHUDActiveEffectWidget",
            "Display.fDefaultWorldFOV", "Display.fDefault1stPersonFOV",
            "Controls.fGamepadHeadingSensitivity", "Controls.fMouseHeadingSensitivity",
            "Controls.bGamePadRumble", "Controls.bInvertYValues",
            "GamePlay.bShowQuestMarkers", "GamePlay.bShowFloatingQuestMarkers",
            "Interface.bDialogueSubtitles", "Interface.bGeneralSubtitles",
            "Interface.bShowCompass", "Interface.bCrosshairEnabled", "Interface.fHUDOpacity",
            "AudioMenu.fAudioMasterVolume"
        };

        GameSettings.Ini FilterPreferences(GameSettings.Ini source)
        {
            var clean = new GameSettings.Ini();
            foreach (var section in source.Sections)
            {
                if (!PreferenceSections.Contains(section.Name)) continue;
                var stock = stockPreferences.Get(section.Name, false);
                foreach (var entry in section.Keys)
                {
                    string name = section.Name + "." + entry.Key;
                    if (!AdditionalPreferences.Contains(name) && (stock == null || !stock.Keys.Any(k =>
                        string.Equals(k.Key, entry.Key, StringComparison.OrdinalIgnoreCase)))) continue;
                    string value = entry.Value;
                    if (value == null || value.Length > 32) continue;
                    if (string.Equals(name, "Display.sAntiAliasing", StringComparison.OrdinalIgnoreCase))
                    {
                        string mode = value.Trim().ToUpperInvariant();
                        if (mode == "" || mode == "TAA" || mode == "FXAA" || mode == "OFF")
                            clean.Set(section.Name, entry.Key, mode);
                        continue;
                    }
                    double number;
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) &&
                        !double.IsNaN(number) && !double.IsInfinity(number))
                        clean.Set(section.Name, entry.Key, value);
                }
            }
            return clean;
        }

        static string ReadGamepad(GameSettings.Section general)
        {
            if (general == null) return null;
            string value = general.Keys.FirstOrDefault(k =>
                string.Equals(k.Key, GamepadSetting, StringComparison.OrdinalIgnoreCase)).Value;
            value = value == null ? null : value.Trim();
            return value == "0" || value == "1" ? value : null;
        }

        static GameSettings.Ini ReadOptionalPreferences(string path)
        {
            try
            {
                if (ProfileAttributes(path).HasValue) return GameSettings.Ini.Load(path);
            }
            catch (IOException ex) { Trace.TraceWarning("Glow profile preferences could not be read: " + ex.Message); }
            catch (UnauthorizedAccessException ex) { Trace.TraceWarning("Glow profile preferences unavailable: " + ex.Message); }
            return new GameSettings.Ini();
        }

        void PreparePreferences(string template, string target)
        {
            var prefs = GameSettings.Ini.Load(template);
            stockPreferences = prefs;
            // The previous Nexus setup wrote its preferences directly to Fallout4Prefs.ini.
            // Import safe presentation and control keys as defaults. Existing Glow values
            // always win. Never import an archive, load order, save path or plugin list.
            if (importManualPreferences)
                foreach (var section in FilterPreferences(ReadOptionalPreferences(targets[1])).Sections)
                    foreach (var key in section.Keys)
                        prefs.Set(section.Name, key.Key, key.Value);
            var stored = ReadOptionalPreferences(StoredPreferences);
            foreach (var section in FilterPreferences(stored).Sections)
                foreach (var key in section.Keys)
                    prefs.Set(section.Name, key.Key, key.Value);

            var general = stored.Get("General", false);
            string savedGamepad = ReadGamepad(general);
            bool versioned = general != null && general.Other.Contains(ManagedGamepadVersion);
            // Older clean launches could save the stock ON value. A managed
            // version stamp identifies preferences saved after applying our
            // own default; the legacy marker identifies the original profile's
            // earlier one-time Glow migration.
            if (savedGamepad == "0" || (savedGamepad == "1" && versioned))
                initialGamepad = savedGamepad;
            else
            {
                string marker = Path.Combine(Path.GetDirectoryName(targets[1]), GamepadMarker);
                initialGamepad = File.Exists(marker)
                    ? ReadGamepad(ReadOptionalPreferences(targets[1]).Get("General", false)) ?? "0"
                    : "0";
            }
            prefs.Set("General", GamepadSetting, initialGamepad);
            prefs.Save(target);
        }

        // Remember exactly the settings the preset overrides. The normal
        // profile can still retain unrelated changes such as volume or FOV.
        readonly GameSettings.Ini graphicsBase = new GameSettings.Ini();

        public void ApplyGraphics(GameSettings.Ini changes)
        {
            if (changes == null) return;
            var prefs = GameSettings.Ini.Load(targets[1]);
            foreach (var section in changes.Sections)
            {
                var current = prefs.Get(section.Name, true);
                foreach (var entry in section.Keys)
                {
                    var previous = current.Keys.FirstOrDefault(k =>
                        string.Equals(k.Key, entry.Key, StringComparison.OrdinalIgnoreCase));
                    graphicsBase.Set(section.Name, entry.Key, previous.Value);
                    prefs.Set(section.Name, entry.Key, entry.Value);
                }
            }
            prefs.Save(targets[1]);
        }

        public void KeepPreferences()
        {
            keepPreferences = true;
        }

        void SavePreferences()
        {
            try
            {
                if (!ProfileAttributes(targets[1]).HasValue) return;
                var current = GameSettings.Ini.Load(targets[1]);
                foreach (var section in graphicsBase.Sections)
                    foreach (var original in section.Keys)
                        current.Set(section.Name, original.Key, original.Value);
                // A truncated prefs file or a changed stock template must not
                // silently discard the rest of the player's saved choices.
                var clean = FilterPreferences(ReadOptionalPreferences(StoredPreferences));
                foreach (var section in FilterPreferences(current).Sections)
                    foreach (var item in section.Keys)
                        clean.Set(section.Name, item.Key, item.Value);
                clean.Set("General", GamepadSetting, ReadGamepad(current.Get("General", false)) ?? initialGamepad);
                clean.Get("General", true).Other.Add(ManagedGamepadVersion);
                var lines = clean.Sections.SelectMany(s => new[] { "[" + s.Name + "]" }
                    .Concat(s.Keys.Select(k => k.Key + "=" + k.Value)).Concat(s.Other));
                ReplaceFile(StoredPreferences, Lines(lines));
            }
            catch (IOException ex) { Trace.TraceWarning("Glow profile preferences could not be saved: " + ex.Message); }
            catch (UnauthorizedAccessException ex) { Trace.TraceWarning("Glow profile preferences unavailable: " + ex.Message); }
        }

        static byte[] Lines(IEnumerable<string> lines)
        {
            return Utf8.GetBytes(string.Join("\r\n", lines) + "\r\n");
        }

        void Restore(bool recovery)
        {
            RequireGameClosed();
            var savedTargets = File.ReadAllLines(Path.Combine(journal, "targets"), Utf8);
            var attributes = File.ReadAllLines(Path.Combine(journal, "attributes"), Utf8);
            // A launcher interrupted before the controller marker was leased
            // left the same journal with one fewer target.
            int count = savedTargets.Length;
            if ((count != targets.Length && count != targets.Length - 1) ||
                !targets.Take(count).SequenceEqual(savedTargets, StringComparer.OrdinalIgnoreCase) ||
                attributes.Length != count)
                throw new IOException("Glow's Fallout 4 profile recovery files are incomplete or refer to a different profile. Backup at " + journal);

            // Read and check every original before changing anything. Keep the
            // journal until the final restore write succeeds.
            var originals = new byte[count][];
            var originalAttributes = new FileAttributes[count];
            for (int i = 0; i < count; ++i)
            {
                if (attributes[i] == "-") continue;
                int attr;
                if (!int.TryParse(attributes[i], out attr) || (attr & ~(int)RestorableAttributes) != 0)
                    throw new IOException("Glow's Fallout 4 profile journal has invalid attributes. Backup at " + journal);
                originalAttributes[i] = (FileAttributes)attr;
                originals[i] = File.ReadAllBytes(BackupName(journal, i));
            }

            if (recovery)
            {
                string snapshot = Path.Combine(root, "profile-recovered-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(snapshot);
                WriteNew(Path.Combine(snapshot, "targets"), Lines(savedTargets));
                for (int i = 0; i < count; ++i)
                    if (ProfileAttributes(targets[i]).HasValue)
                        WriteNew(BackupName(snapshot, i), File.ReadAllBytes(targets[i]));
            }

            RequireGameClosed();
            for (int i = 0; i < count; ++i)
            {
                if (originals[i] != null)
                {
                    ReplaceFile(targets[i], originals[i]);
                    SetAttributes(targets[i], originalAttributes[i]);
                }
                else
                {
                    var current = ProfileAttributes(targets[i]);
                    if (!current.HasValue) continue;
                    MakeWritable(targets[i], current.Value);
                    File.Delete(targets[i]);
                }
            }
            string completed = Path.Combine(root, "profile-restored-" + Guid.NewGuid().ToString("N"));
            Directory.Move(journal, completed);
            RemoveSnapshot(completed);
        }

        public void Dispose()
        {
            FileStream held = Interlocked.Exchange(ref lease, null);
            if (held == null) return;
            try
            {
                RequireGameClosed();
                if (keepPreferences) SavePreferences();
            }
            finally
            {
                try { Restore(false); }
                finally { held.Dispose(); }
            }
        }
    }
}
