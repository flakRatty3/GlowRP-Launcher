# No real game directory or Windows profile can be selected by this harness.
param([string]$Fixture = '')
$ErrorActionPreference = 'Stop'
$parent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$work = Join-Path $parent ('GlowUninstall-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$src = Join-Path $work 'Check.cs'
$exe = Join-Path $work 'Check.exe'
$compiler = 'C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\Roslyn\csc.exe'
@'
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Runtime.InteropServices;
namespace FO4Relay {
  static class RemoveCheck {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)]
    static extern bool CreateHardLink(string to, string from, IntPtr reserved);
    static void Check(bool ok, string name) {
        if (!ok) throw new Exception(name);
        Console.WriteLine("PASS " + name);
    }
    static void Put(string path, string text) {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, text);
    }
    static CleanGame.Removal Run(string game) {
        var r=CleanGame.Uninstall(game, (i,s)=>{});
        Check(r.Errors.Count==0, "cleanup " + string.Join(", ", r.Errors));
        return r;
    }
    static int Main(string[] args) {
        if (!LocalTest.Start("17788",args[0])) return 1;
        // This executable only uses a temp Steam tree and a redirected LocalTest profile.
        // As in test_launcher_resume.py, keep a real Fallout session out of the fixture.
        var names=(string[])typeof(CleanProfile).GetField("GameProcessNames",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).GetValue(null);
        for (int i=0; i<names.Length; ++i) names[i]="GlowUninstallTestNoGame";
        var game=Path.Combine(args[0],"Fallout 4");
        var managed=CleanGame.InstallPath(game);
        var data=game+@"\Data\";
        var menu=data+@"Interface\MainMenu.swf";
        var plugin=Path.Combine(LocalTest.Folder(Environment.SpecialFolder.LocalApplicationData), @"Fallout4\plugins.txt");
        var custom=Path.Combine(GameSettings.MyGamesDir, "Fallout4Custom.ini");
        var esm=data+"Fallout4.esm";
        Put(esm,"Fallout");
        Put(game+@"\Fallout4.exe","Steam EXE");
        Put(menu,"custom menu");
        Put(custom,"[General]\r\nbPlayMainMenuMusic=0\r\n");
        Put(data+@"F4SE\Plugins\Other.dll","mod");
        Put(data+@"Video\GameIntro_V3_B.bk2","intro");
        Put(data+@"Video\MainMenuLoop.bk2","vanilla");
        Check(Run(game).Count==0 && File.Exists(menu) && File.ReadAllText(custom).Contains("bPlay"),"untouched vanilla and unrelated mod");
        Put(plugin,"# mine\r\n*FO4Relay.esp\r\nFO4RPChar.esp\r\n*MasterRPmap.esp\nMasterRPLoot.esp\n*MasterRPSpawns.esp\n*Other.esp\r\n");
        Put(custom,"[General]\r\nsIntroSequence=\r\nbPlayMainMenuMusic=0\r\nbGamepadEnable=1\r\n[Other]\nsIntroSequence=\n");
        Put(data+@"Interface\RPCharTitle.swf","glow");
        Put(data+@"F4SE\Plugins\FO4Relay.dll","glow");
        var old=Run(game);
        Check(old.Count==2 && !old.SteamRepair && File.ReadAllText(menu)=="custom menu","legacy only, shared menu preserved");
        Check(File.ReadAllText(plugin)=="# mine\r\n*Other.esp\r\n","all five plugins removed, other entries preserved");
        Check(File.ReadAllText(custom)=="[General]\r\nbGamepadEnable=1\r\n[Other]\nsIntroSequence=\n","only legacy menu settings removed");
        Check(File.Exists(old.Backup+@"\Data\Interface\RPCharTitle.swf"), "recoverable legacy files");
        using (var g=CleanGame.Open(game)) {
            Put(managed+@"\Data\F4SE\Plugins\FO4RPChar.ini","ini");
            Put(managed+@"\Data\Textures\Interface\RPPortraits\1234567890abcdef_d.dds","face");
            Put(managed+@"\FO4RelayLoader-pid456.log","log");
            Put(managed+@"\.glow-content-pending","partial");
            Check(CreateHardLink(managed+@"\Data\Fallout4.esm",esm,IntPtr.Zero),"fixture Steam hardlink");
            const string archive = @"Data\Fallout4 - Meshes.ba2";
            Put(Path.Combine(game,archive), "Steam meshes");
            string stage = Directory.CreateDirectory(Path.Combine(args[0],"stage")).FullName;
            CleanSteamFiles.PrepareFiles(game, managed, stage, null, null,
                new System.Collections.Generic.HashSet<string>{archive}, null, (count,bytes,error)=>true, (temp,from)=>17);
            Check(File.Exists(Path.Combine(managed,archive)), "fixture Steam copy");
        }
        Put(data+@"Video\GameIntro_V3_B.bk2","");
        Put(data+@"Video\GameIntro_V3_B.bk2.bak","");
        Put(data+@"Music\Special\MUS_MainTheme.xwm","");
        if (args.Length>1) {
            foreach (string rel in new[]{@"Interface\MainMenu.swf",@"Video\MainMenuLoop.bk2",@"Video\MainMenuLoop.vanilla.bk2"})
                File.Copy(Path.Combine(args[1],rel),data+rel,true);
        } else {
            byte[] raw=Encoding.ASCII.GetBytes("FWSx....RPChar.PollTitleAction");
            BitConverter.GetBytes(raw.Length).CopyTo(raw,4);
            File.WriteAllBytes(menu,raw);
        }
        var both=Run(game);
        Check(!File.Exists(menu) && !File.Exists(data+@"Music\Special\MUS_MainTheme.xwm"),"older title movie and silent music override removed");
        Check(both.SteamRepair && !File.Exists(data+@"Video\GameIntro_V3_B.bk2"),"invalid video backup prompts Steam repair");
        if(args.Length>1) Check(new FileInfo(data+@"Video\MainMenuLoop.bk2").Length==322255456,"original Steam video restored");
        Check(!Directory.Exists(managed) && File.ReadAllText(esm)=="Fallout" && File.Exists(data+@"F4SE\Plugins\Other.dll"),"unlink only managed copy");
        Check(!File.Exists(managed+@"\Data\Fallout4 - Meshes.ba2") && File.ReadAllText(data+"Fallout4 - Meshes.ba2")=="Steam meshes",
            "uninstall cleans managed copy while preserving Steam");
        Check(Run(game).Count==0, "repeat cleanup");
        using(var g=CleanGame.Open(game)) {
            Put(managed+@"\ScreenShot123.png","user");
            Put(managed+@"\unknown.txt","mine");
        }
        Run(game);
        Check(File.Exists(managed+@"\ScreenShot123.png") && File.Exists(managed+@"\unknown.txt"),"preserve screenshots and unowned files");
        File.WriteAllText(managed+@"\.glow-managed","not Glow");
        Put(managed+@"\FO4RelayLoader.exe","untouched");
        var invalid=CleanGame.Uninstall(game,(i,s)=>{});
        Check(invalid.Errors.Count>0 && File.Exists(managed+@"\FO4RelayLoader.exe"),"reject foreign managed folder");
        return 0;
    }
  }
}
'@ | Set-Content -LiteralPath $src -Encoding UTF8
Push-Location (Join-Path (Split-Path $PSScriptRoot -Parent) 'installer')
try {
    & $compiler -nologo -target:exe "-out:$exe" -main:FO4Relay.RemoveCheck -reference:System.Net.dll -reference:System.Drawing.dll -reference:System.Windows.Forms.dll $src *.cs
    if ($LASTEXITCODE) {throw 'Uninstall test compile failed'}
    if ($Fixture) { & $exe $work $Fixture } else { & $exe $work }
    if ($LASTEXITCODE) {throw 'Uninstall test failed'}
} finally {
    Pop-Location
    $resolved = (Resolve-Path -LiteralPath $work).Path
    if ([IO.Path]::GetDirectoryName($resolved) -eq $parent -and [IO.Path]::GetFileName($resolved) -match '^GlowUninstall-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
