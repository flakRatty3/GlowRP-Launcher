$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$tempRoot = Join-Path $PSScriptRoot ("glow-profile-input-" + [guid]::NewGuid())
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
New-Item -ItemType Directory -Path $tempRoot | Out-Null
try {
    $harness = Join-Path $tempRoot 'Test.cs'
    $executable = Join-Path $tempRoot 'Test.exe'
    @'
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Linq;

namespace FO4Relay
{
    static class LocalTest
    {
        public static string Root;
        public static bool On { get { return true; } }
        public static string Folder(Environment.SpecialFolder folder)
        {
            return Path.Combine(Root, folder.ToString());
        }
    }

    static class ProfileInputTest
    {
        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        const string Prefs = "Fallout4Prefs.ini";

        static void Invoke(CleanProfile profile, string name, params object[] args)
        {
            typeof(CleanProfile).GetMethod(name, Private).Invoke(profile, args);
        }

        static string Setting(string path, string section, string name)
        {
            var entry = GameSettings.Ini.Load(path).Get(section, false);
            return entry == null ? null : entry.Keys.FirstOrDefault(k => k.Key == name).Value;
        }

        static void Expect(string expected, string actual, string test)
        {
            if (expected != actual) throw new Exception(test + ": expected " + expected + ", got " + actual);
        }

        static void Case(string test, string original, bool marker, string stored, string expected, bool toggle)
        {
            LocalTest.Root = Path.Combine(Path.GetDirectoryName(typeof(ProfileInputTest).Assembly.Location), test);
            string managed = Path.Combine(LocalTest.Root, "Managed");
            Directory.CreateDirectory(managed);
            Directory.CreateDirectory(GameSettings.MyGamesDir);
            string originalPath = Path.Combine(GameSettings.MyGamesDir, Prefs);
            string storedPath = Path.Combine(managed, Prefs);
            string templatePath = Path.Combine(LocalTest.Root, "Steam.ini");
            string sessionPath = Path.Combine(LocalTest.Root, "Session.ini");
            if (original != null) File.WriteAllText(originalPath, "[General]\r\nbGamepadEnable=" + original);
            if (marker) File.WriteAllText(Path.Combine(GameSettings.MyGamesDir, "GlowRP-gamepad-default.txt"), "legacy");
            if (stored != null)
                File.WriteAllText(storedPath, "[General]\r\nbGamepadEnable=" + stored +
                    "\r\n[Display]\r\niSize W=1920\r\n[Archive]\r\nbInvalidateOlderFiles=1");
            File.WriteAllText(templatePath, "[General]\r\nbGamepadEnable=1\r\n[Display]\r\niSize W=640");

            var profile = (CleanProfile)Activator.CreateInstance(typeof(CleanProfile), Private, null,
                new object[] { managed, null }, null);
            Invoke(profile, "PreparePreferences", templatePath, sessionPath);
            Expect(expected, Setting(sessionPath, "General", "bGamepadEnable"), test);
            Expect(stored != null ? "1920" : "640", Setting(sessionPath, "Display", "iSize W"), test);
            Expect(null, Setting(sessionPath, "Archive", "bInvalidateOlderFiles"), test);
            if (original != null)
                Expect("[General]\r\nbGamepadEnable=" + original, File.ReadAllText(originalPath), test);
            if (toggle)
            {
                // Simulate the game writing its changed Controller preference before exit.
                var session = GameSettings.Ini.Load(sessionPath);
                var changed = expected == "0" ? "1" : "0";
                session.Set("General", "bGamepadEnable", changed);
                session.Save(sessionPath);
                var targets = (string[])typeof(CleanProfile).GetField("targets", Private).GetValue(profile);
                targets[1] = sessionPath;
                Invoke(profile, "SavePreferences");
                targets[1] = originalPath;
                Invoke(profile, "PreparePreferences", templatePath, sessionPath);
                Expect(changed, Setting(sessionPath, "General", "bGamepadEnable"), test + " after toggle");
            }
            Console.WriteLine("PASS " + test);
        }

        static void Main()
        {
            // LocalTest redirects the profile into the harness directory. A game
            // using the real profile must not affect this isolated test.
            var processes = (string[])typeof(CleanProfile).GetField("GameProcessNames",
                BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            for (int i = 0; i < processes.Length; i++) processes[i] = "GlowProfileTestNoGame";
            Trace.Listeners.Add(new ConsoleTraceListener());
            Case("first launch defaults off", "1", false, null, "0", false);
            Case("legacy stock ON without marker", "1", false, "1", "0", true);
            Case("missing original defaults off", null, true, null, "0", false);
            Case("invalid original defaults off", "2", true, null, "0", false);
            Case("original ON imported", "1", true, null, "1", true);
            Case("legacy ON seeded in error", "0", true, "1", "0", true);
            Case("legacy ON with original ON", "1", true, "1", "1", false);
            Case("legacy OFF stays OFF", "1", true, "0", "0", false);
            Case("invalid stored falls back to original", "1", true, "NaN", "1", false);
            LeaseRoundTrip();
            LegacyRecovery();
        }

        static void LeaseRoundTrip()
        {
            LocalTest.Root = Path.Combine(Path.GetDirectoryName(typeof(ProfileInputTest).Assembly.Location), "lease");
            string game = Path.Combine(LocalTest.Root, "Game");
            string stock = Path.Combine(game, "Fallout4");
            Directory.CreateDirectory(stock);
            Directory.CreateDirectory(GameSettings.MyGamesDir);
            File.WriteAllText(Path.Combine(game, "Fallout4_Default.ini"), "[General]\r\nsLocalSavePath=Saves");
            File.WriteAllText(Path.Combine(stock, Prefs), "[General]\r\nbGamepadEnable=1");
            string vanilla = Path.Combine(GameSettings.MyGamesDir, Prefs);
            string custom = Path.Combine(GameSettings.MyGamesDir, "Fallout4Custom.ini");
            string marker = Path.Combine(GameSettings.MyGamesDir, "GlowRP-gamepad-default.txt");
            string vanillaText = "[General]\r\nbGamepadEnable=1\r\n; vanilla preference";
            string customText = "[General]\r\nbGamepadEnable=1\r\n; vanilla override";
            File.WriteAllText(vanilla, vanillaText, System.Text.Encoding.Unicode);
            File.WriteAllText(custom, customText, System.Text.Encoding.UTF8);
            byte[] vanillaBytes = File.ReadAllBytes(vanilla);
            byte[] customBytes = File.ReadAllBytes(custom);
            // Interrupted launches still dispose when no child game survives.
            // They must leave no marker that could look like a legacy opt-in.
            using (CleanProfile.Begin(game))
            {
                Expect("0", Setting(vanilla, "General", "bGamepadEnable"), "leased default before unsaved exit");
                if (!File.Exists(marker)) throw new Exception("Missing runtime marker during the lease.");
            }
            if (File.Exists(marker)) throw new Exception("Marker survived an unsaved launch.");
            using (var profile = CleanProfile.Begin(game))
            {
                Expect("0", Setting(vanilla, "General", "bGamepadEnable"), "leased default");
                Expect(null, Setting(custom, "General", "bGamepadEnable"), "no leased custom override");
                var prefs = GameSettings.Ini.Load(vanilla);
                prefs.Set("General", "bGamepadEnable", "1");
                prefs.Save(vanilla);
                profile.KeepPreferences();
            }
            Expect(Convert.ToBase64String(vanillaBytes), Convert.ToBase64String(File.ReadAllBytes(vanilla)), "restored vanilla prefs bytes");
            Expect(Convert.ToBase64String(customBytes), Convert.ToBase64String(File.ReadAllBytes(custom)), "restored vanilla custom bytes");
            File.Delete(vanilla);
            File.WriteAllText(marker, "original legacy marker");
            using (CleanProfile.Begin(game))
                Expect("1", Setting(vanilla, "General", "bGamepadEnable"), "remembered managed opt-in");
            if (File.Exists(vanilla)) throw new Exception("The session INI survived after restoring an absent vanilla file.");
            Expect("original legacy marker", File.ReadAllText(marker), "restored original legacy marker");
            Console.WriteLine("PASS isolated profile lease and restore");
        }

        static void LegacyRecovery()
        {
            LocalTest.Root = Path.Combine(Path.GetDirectoryName(typeof(ProfileInputTest).Assembly.Location), "old-journal");
            string local = LocalTest.Folder(Environment.SpecialFolder.LocalApplicationData);
            string app = Path.Combine(local, "Fallout4");
            string docs = GameSettings.MyGamesDir;
            string journal = Path.Combine(local, "GlowRP", "CleanProfile", "profile-restore");
            Directory.CreateDirectory(docs);
            Directory.CreateDirectory(journal);
            var targets = new[] {
                Path.Combine(docs, "Fallout4.ini"), Path.Combine(docs, Prefs), Path.Combine(docs, "Fallout4Custom.ini"),
                Path.Combine(app, "plugins.txt"), Path.Combine(app, "loadorder.txt"), Path.Combine(app, "DLCList.txt"),
                Path.Combine(app, "UserDownloadedContent.txt")
            };
            File.WriteAllLines(Path.Combine(journal, "targets"), targets);
            File.WriteAllLines(Path.Combine(journal, "attributes"), new[] { "-", "32", "-", "-", "-", "-", "-" });
            File.WriteAllText(Path.Combine(journal, "1.original"), "old journal prefs");
            File.WriteAllText(targets[1], "crashed game prefs");
            string marker = Path.Combine(docs, "GlowRP-gamepad-default.txt");
            File.WriteAllText(marker, "legacy marker");
            CleanProfile.RecoverIfNeeded();
            Expect("old journal prefs", File.ReadAllText(targets[1]), "recovered old journal prefs");
            Expect("legacy marker", File.ReadAllText(marker), "old journal never leased marker");
            if (Directory.Exists(journal)) throw new Exception("Legacy journal was never cleared.");
            Console.WriteLine("PASS legacy journal recovery");
        }
    }
}
'@ | Set-Content -LiteralPath $harness -Encoding UTF8

    & $compiler /nologo /define:TRACE "/out:$executable" $harness (Join-Path $repo 'installer/CleanProfile.cs') (Join-Path $repo 'installer/GameSettings.cs')
    if ($LASTEXITCODE -ne 0) { throw "Profile input test compilation failed ($LASTEXITCODE)." }
    & $executable
    if ($LASTEXITCODE -ne 0) { throw "Profile input test failed ($LASTEXITCODE)." }
}
finally {
    $resolvedRoot = (Resolve-Path -LiteralPath $tempRoot).Path
    if ((Split-Path $resolvedRoot -Parent) -eq (Convert-Path -LiteralPath $PSScriptRoot)) {
        Remove-Item -LiteralPath $resolvedRoot -Recurse -Force
    }
}
