# A manifest-aware launcher -> loader -> manifest-unaware game.
# Run the game probe with a hidden 4K client, even on a smaller test desktop.
$ErrorActionPreference = 'Stop'
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$work = Join-Path $temp ('GlowDpi-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere)) { throw 'Install Visual Studio Build Tools with .NET desktop build tools.' }
$compiler = & $vswhere -latest -products * -find 'MSBuild\Current\Bin\Roslyn\csc.exe' | Select-Object -First 1
if (-not $compiler) { throw 'Cannot locate the Visual Studio C# compiler.' }
$probe = Join-Path $work 'Probe.cs'
$test = Join-Path $work 'Test.cs'
@'
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
class Probe {
    [DllImport("user32.dll")] static extern bool IsProcessDPIAware();
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int n);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern IntPtr CreateWindowEx(
        uint ex, string cls, string title, uint style, int x, int y, int w, int h,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr wnd);
    struct Rect { public int left, top, right, bottom; }
    [STAThread] static int Main(string[] args) {
        if (args.Length > 0) {
            using (var child = Process.Start(new ProcessStartInfo(args[0]) { UseShellExecute = false })) {
                child.WaitForExit();
                return child.ExitCode;
            }
        }
        Console.WriteLine("Game DPI aware = " + IsProcessDPIAware() + ", desktop " +
                          GetSystemMetrics(0) + "x" + GetSystemMetrics(1));
        if (!IsProcessDPIAware()) return 1;
        foreach (var pair in new[] { new[]{2560,1600}, new[]{2650,1600}, new[]{3440,1440}, new[]{5120,1440}, new[]{2560,1080}, new[]{3840,1600}, new[]{3840,2160}, new[]{3840,2400}, new[]{2560,1440}, new[]{1920,1080} }) {
            var hwnd = CreateWindowEx(0, "STATIC", "", 0x80000000, 0, 0, pair[0], pair[1],
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (hwnd == IntPtr.Zero) return 5;
            try {
                Rect r;
                if (!GetClientRect(hwnd, out r) || r.right != pair[0] || r.bottom != pair[1]) return 2;
                Console.WriteLine("PASS hidden client " + r.right + "x" + r.bottom);
            } finally { DestroyWindow(hwnd); }
        }
        return 0;
    }
}
'@ | Set-Content -LiteralPath $probe -Encoding UTF8
@'
using System;
using System.IO;
using System.Diagnostics;
namespace FO4Relay {
    class DpiCheck {
        static void Expect(int boundW, int boundH, int modeW, int modeH, int expectedW, int expectedH) {
            int w,h;
            GameSettings.ChooseDisplayPixels(boundW, boundH, modeW, modeH, out w, out h);
            if (w!=expectedW || h!=expectedH) throw new Exception("Selected " + w + "x" + h);
            Console.WriteLine("PASS monitor " + boundW+"x"+boundH+" mode "+modeW+"x"+modeH+" -> "+w+"x"+h);
        }
        static int Main(string[] args) {
            var flags = System.Reflection.BindingFlags.NonPublic;
            var mode = typeof(GameSettings).GetNestedType("DisplayMode",flags);
            if (System.Runtime.InteropServices.Marshal.SizeOf(mode)!=220 ||
                System.Runtime.InteropServices.Marshal.OffsetOf(mode,"width").ToInt32()!=172 ||
                System.Runtime.InteropServices.Marshal.SizeOf(typeof(GameSettings).GetNestedType("MonitorInfo",flags))!=104)
                throw new Exception("Display interop structure layout");
            Expect(3440,1440,6000,1440,3440,1440);
            foreach (int width in new[]{2560,2650}) {
                foreach (int pct in new[]{100,125,150,175,200})
                    Expect((int)Math.Round(width*100.0/pct), (int)Math.Round(1600*100.0/pct), width,1600,width,1600);
                Expect(width,1600,width+1920,1600,width,1600);
            }
            foreach (int hz in new[]{0,1,60,120,144,165,240,1001})
                if (GameSettings.PresentationOverride(hz)!=null) throw new Exception("Unneeded override at "+hz);
            foreach (int hz in new[]{241,250,280,360,480,540}) {
                var timing=GameSettings.PresentationOverride(hz);
                var k=System.Linq.Enumerable.Single(timing.Get("Display",false).Keys);
                if(k.Key!="iPresentInterval" || k.Value!="0") throw new Exception("Unsafe settings at "+hz);
            }
            Console.WriteLine("PASS high refresh session overrides, 60-240 Hz unchanged");
            Expect(3440,1440,3440,1440,3440,1440);
            Expect(5120,1440,7680,1440,5120,1440);
            Expect(3440,1440,3440,2880,3440,1440);
            Expect(2752,1152,3440,1440,3440,1440);
            Expect(2293,960,3440,1440,3440,1440);
            Expect(2560,1440,3840,2160,3840,2160);
            Expect(5120,1440,0,0,5120,1440);
            Expect(2560,1080,2560,1080,2560,1080);
            Expect(0,0,3440,1440,3440,1440);
            Expect(0,0,0,0,0,0);
            var prefs = new GameSettings.Ini();
            prefs.Set("Display","iSize W","6000");
            prefs.Set("Display","iSize H","1440");
            prefs.Set("Display","iPresentInterval","0");
            int w,h;
            GameSettings.EnforceFullscreenBorderless(prefs, out w, out h);
            if(w<640 || h<480) throw new Exception("No usable local monitor");
            var values = System.Linq.Enumerable.ToDictionary(prefs.Get("Display",false).Keys, k=>k.Key,k=>k.Value);
            if (values["iSize W"]!=w.ToString() || values["iSize H"]!=h.ToString() ||
                values["bFull Screen"]!="0" || values["bBorderless"]!="1" ||
                values["bMaximizeWindow"]!="1" || values["iPresentInterval"]!="0")
                throw new Exception("Display preference mismatch");
            Console.WriteLine("PASS real display query and existing preference repair "+w+"x"+h);
            const string key = "__COMPAT_LAYER";
            string before = Environment.GetEnvironmentVariable(key);
            var start = new ProcessStartInfo(Path.Combine(args[0], "Loader.exe"), "Game.exe") {
                UseShellExecute = false, WorkingDirectory = args[0]
            };
            start.EnvironmentVariables[key] = "~ DISABLEDXMAXIMIZEDWINDOWEDMODE DpiUnaware GdiDpiScaling HighDpiAware";
            LauncherForm.UseNativeGamePixels(start);
            LauncherForm.UseNativeGamePixels(start);
            if (start.EnvironmentVariables[key] != "~ DISABLEDXMAXIMIZEDWINDOWEDMODE HIGHDPIAWARE") return 3;
            start.EnvironmentVariables.Remove(key);
            LauncherForm.UseNativeGamePixels(start);
            if (start.EnvironmentVariables[key] != "HIGHDPIAWARE" || Environment.GetEnvironmentVariable(key) != before) return 4;
            using (var process = Process.Start(start)) {
                process.WaitForExit();
                return process.ExitCode;
            }
        }
    }
}
'@ | Set-Content -LiteralPath $test -Encoding UTF8
Push-Location (Join-Path (Split-Path $PSScriptRoot -Parent) 'installer')
try {
    & $compiler -nologo -target:exe "-out:$work\Loader.exe" -reference:System.Drawing.dll -reference:System.Windows.Forms.dll $probe
    if ($LASTEXITCODE) { throw 'DPI probe failed to compile' }
    Copy-Item -LiteralPath "$work\Loader.exe" -Destination "$work\Game.exe"
    & $compiler -nologo -target:exe "-out:$work\Test.exe" -win32manifest:GlowRP.manifest -main:FO4Relay.DpiCheck -reference:System.Net.dll -reference:System.Drawing.dll -reference:System.Windows.Forms.dll $test *.cs
    if ($LASTEXITCODE) { throw 'Launcher DPI test failed to compile' }
    & "$work\Test.exe" $work
    if ($LASTEXITCODE) { throw "Game DPI test failed at step $LASTEXITCODE" }
} finally {
    Pop-Location
    $path = (Resolve-Path -LiteralPath $work).Path
    if ([IO.Path]::GetDirectoryName($path) -eq $temp -and [IO.Path]::GetFileName($path) -match '^GlowDpi-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
