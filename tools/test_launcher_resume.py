"""Exercise launcher self-update handoff and file rollback without starting the launcher or game."""

from pathlib import Path
import shutil
import subprocess
import tempfile


ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "installer"
HARNESS = r'''
using System;
using System.IO;
using System.Collections.Generic;

namespace FO4Relay
{
    partial class LauncherForm
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
        }

        static void Main()
        {
            var mount = FileAttributes.Directory | FileAttributes.ReparsePoint;
            Check(CleanSteamFiles.IsAllowedDirectory(@"Z:\", mount, true), "Wine root mount");
            Check(CleanSteamFiles.IsAllowedDirectory(@"z:\", mount, true), "lowercase Wine root");
            Check(!CleanSteamFiles.IsAllowedDirectory(@"Z:\", mount, false), "native Windows Z drive remains protected");
            Check(!CleanSteamFiles.IsAllowedDirectory(@"Z:\", FileAttributes.ReparsePoint, true), "root must be a directory");
            foreach (var path in new[] { @"C:\", @"Z:\home", @"Z:\home\Steam\steamapps\common\Fallout 4\Data",
                                         @"Z:\home\Steam\steamapps\common\Glow RP Managed", @"\\host\share\" })
            {
                Check(!CleanSteamFiles.IsAllowedDirectory(path, mount, true), "unexpected linked directory " + path);
                Check(CleanSteamFiles.IsAllowedDirectory(path, FileAttributes.Directory, true), "normal directory " + path);
            }
            Check(LinuxPath(@"Z:\", "/home/test/Games/Steam/steamapps/common/Fallout 4") ==
                  @"Z:\home\test\Games\Steam\steamapps\common\Fallout 4", "Proton Steam path mapping");
            Console.WriteLine("Proton directory policy and Steam path checks passed.");
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var root = Path.GetFullPath("sandbox");
            Directory.CreateDirectory(root);
            // The harness owns only its temporary tree. Ignore a real game on the test machine.
            var processes = (string[])typeof(CleanProfile).GetField("GameProcessNames",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).GetValue(null);
            for (int i = 0; i < processes.Length; i++) processes[i] = "GlowLauncherTestNoGame";
            using (var game = CleanGame.Open(Path.Combine(root, "Fallout 4")))
            {
                foreach (var name in new[] { "FO4RelayLoader.log", "FO4RelayLoader-pid1.log",
                                              "fo4relayloader-PID4294967295.LOG" })
                    File.WriteAllText(Path.Combine(game.Root, name), "loader diagnostics");
                game.Audit(paths, paths, paths);
                foreach (var name in new[] { "FO4RelayLoader-pid.log", "FO4RelayLoader-pid32.log.dll",
                                              "FO4RelayLoader-pidX.log", "FO4RelayLoader-pid12345678901.log",
                                              @"Data\FO4RelayLoader-pid32.log", "other.log" })
                {
                    var path = Path.Combine(game.Root, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, "unexpected");
                    try { game.Audit(paths, paths, paths); throw new Exception("Unexpectedly accepted " + name); }
                    catch (IOException ex) { Check(ex.Message.Contains(name), "wrong audit error"); }
                    File.Delete(path);
                }
                Check(File.ReadAllText(Path.Combine(game.Root, "FO4RelayLoader-pid1.log")) == "loader diagnostics",
                      "loader log preserved");
            }
            var offline = new IOException("cloud unavailable", unchecked((int)0x8007016A));
            int calls = 0;
            bool ready = ProfileRecovery.Run(() => {
                if (++calls == 1) throw offline;
                return true;
            }, () => true);
            Check(ready && calls == 2, "retry after resuming OneDrive");
            try { ProfileRecovery.Run<bool>(() => { throw offline; }, () => false); throw new Exception("ignored cancel"); }
            catch (IOException ex) { Check(ex.InnerException == offline, "cloud error preserved"); }
            var other = new IOException("unrelated failure");
            try { ProfileRecovery.Run<bool>(() => { throw other; }, () => { throw new Exception("wrong retry"); }); }
            catch (IOException ex) { Check(ex == other, "keep unrelated errors intact"); }
            Check(ProfileRecovery.CloudUnavailable(new IOException("profile", offline)), "nested cloud error");
            Console.WriteLine("Managed log and cloud recovery checks passed.");
            const string source = @"X:\Bibliothèque de jeux\Steam Apps\Fallout 4";
            foreach (bool play in new[] { false, true })
            {
                var serialized = LauncherResumeArguments(new ManagedUpdate(source, play));
                var args = ("new.exe " + serialized).Split(' ');
                var resumed = ParseLauncherResume(args);
                Check(resumed != null && resumed.Source == source && resumed.Play == play,
                      "restart preserves validated source and Play vs. Install");
            }
            Check(LauncherResumeArguments(null) == "", "background restart does not start an install");
            Check(ParseLauncherResume(new[] { "new.exe", "--resume-glow", "bad-mode", "AQ==" }) == null,
                  "unknown resume mode is ignored");
            Check(ParseLauncherResume(new[] { "new.exe", "--resume-glow", "play", "?invalid?" }) == null,
                  "invalid path encoding is ignored");

            string exe = Path.GetFullPath("fake-launcher.exe"), staged = exe + ".staged";
            File.WriteAllText(exe, "current signed launcher fixture");
            File.WriteAllText(staged, "downloaded signed launcher fixture");
            bool propagated = false;
            try { SwapLauncher(exe, staged, () => { throw new IOException("fake restart rejected"); }); }
            catch (IOException ex) { propagated = ex.Message == "fake restart rejected"; }
            Check(propagated && File.ReadAllText(exe) == "current signed launcher fixture",
                  "failed restart restores the original executable");
            Check(File.ReadAllText(staged) == "downloaded signed launcher fixture", "failed download stays staged for cleanup");
            bool restarted = false;
            SwapLauncher(exe, staged, () =>
            {
                Check(File.ReadAllText(exe) == "downloaded signed launcher fixture", "child uses downloaded executable");
                restarted = true;
            });
            Check(restarted && File.ReadAllText(exe + ".old") == "current signed launcher fixture",
                  "successful restart retains the previous launcher as backup");
            Console.WriteLine("Launcher resume and rollback checks passed.");
        }
    }
}
'''


def main():
    detect = (SRC / "LauncherForm.Detect.cs").read_text(encoding="utf-8")
    setup = (SRC / "FO4RelayInstaller.cs").read_text(encoding="utf-8")
    install = (SRC / "LauncherForm.Install.cs").read_text(encoding="utf-8")
    assert detect.count('RelayHttp.GetString(baseUrl + "/launcher/manifest", LauncherManifestTimeoutMs)') == 1
    assert "LauncherManifestTimeoutMs = 3000" in detect
    assert "CheckLauncherUpdateSynchronous" not in detect + install
    assert "if (!resume && WaitForLauncherUpdate(request)) return;" in install
    shown = setup[setup.index("Shown += (s, ev)"):setup.index("FormClosed += (s, ev)")]
    assert shown.index("DetectAndVerify()") < shown.index("CheckLauncherUpdate()")

    csc = shutil.which("csc")
    if not csc:
        for edition in ("18", "2022"):
            candidate = Path(f"C:/Program Files/Microsoft Visual Studio/{edition}/Community/MSBuild/Current/Bin/Roslyn/csc.exe")
            if candidate.is_file():
                csc = str(candidate)
                break
    if not csc:
        raise SystemExit("The C# compiler is required for the launcher resume tests.")

    with tempfile.TemporaryDirectory(prefix="glow-launcher-resume-") as directory:
        cwd = Path(directory)
        harness = cwd / "Harness.cs"
        harness.write_text(HARNESS, encoding="utf-8")
        exe = cwd / "launcher-resume-harness.exe"
        subprocess.run([csc, "/nologo", "/target:exe", "/main:FO4Relay.LauncherForm", f"/out:{exe}",
                        "/reference:System.Drawing.dll", "/reference:System.Windows.Forms.dll",
                        *map(str, SRC.glob("*.cs")), str(harness)], cwd=cwd, check=True)
        subprocess.run([str(exe)], cwd=cwd, check=True)


if __name__ == "__main__":
    main()
