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

        static void CheckProtonPaths()
        {
            const string apps = @"Z:\home\test\Games\Steam\steamapps";
            const string game = apps + @"\common\Fallout 4";
            const string managed = apps + @"\common\Glow RP Managed";
            var mount = FileAttributes.Directory | FileAttributes.ReparsePoint;
            var boundary = CleanSteamFiles.SteamBoundary(game, true);
            Check(boundary == apps, "Proton library boundary");
            Check(CleanSteamFiles.SteamBoundary(game, false) == null, "native Windows still checks the drive");
            Check(CleanSteamFiles.SteamBoundary(@"Z:\home\test\common\Fallout 4", true) == null, "foreign path");
            Check(CleanSteamFiles.SteamBoundary(@"z:\mnt\ssd\Library\steamapps\common\Fallout 4", true)
                  == @"z:\mnt\ssd\Library\steamapps", "secondary Linux library");
            Func<string, FileAttributes> mounted = p => p == @"Z:\" || p == @"Z:\home" ||
                p == @"Z:\home\test\Games" ? mount : FileAttributes.Directory;
            foreach (string path in new[] {game, game + @"\Data", managed, managed + @"\Data", managed + ".glow-steam-stage-test"})
                CleanSteamFiles.CheckDirectory(path, false, boundary, mounted);
            try { CleanSteamFiles.CheckDirectory(game, false, null, mounted); throw new Exception("accepted mounted Windows path"); }
            catch (IOException) {}
            try { CleanSteamFiles.CheckDirectory(@"Z:\home\elsewhere", false, boundary, mounted); throw new Exception("accepted foreign path"); }
            catch (IOException) {}
            foreach (string link in new[] {apps, apps + @"\common", game, game + @"\Data", managed, managed + @"\Data"})
            {
                var path = (link.StartsWith(managed) ? managed : game) + @"\Data\Textures";
                try {
                    CleanSteamFiles.CheckDirectory(path, false, boundary, p => p == link ? mount : mounted(p));
                    throw new Exception("accepted linked directory " + link);
                } catch (IOException ex) { Check(ex.Message.EndsWith(link), "wrong linked directory rejected"); }
            }
            Check(LinuxPath(@"Z:\", "/home/test/Games/Steam/steamapps/common/Fallout 4") ==
                  @"Z:\home\test\Games\Steam\steamapps\common\Fallout 4", "Proton Steam path mapping");
            Console.WriteLine("Proton directory policy and Steam path checks passed.");
        }

        static void CheckUserPreferences(string root)
        {
            // Isolated Steam sibling, Documents and LocalAppData. Rehearse a real
            // manifest handoff, including missing and obsolete game files.
            LocalTest.Root = Path.Combine(root, "existing-profile");
            try
            {
                string source = Path.Combine(LocalTest.Root, "Steam", "Fallout 4");
                Directory.CreateDirectory(source);
                string local = Path.Combine(LocalTest.Folder(Environment.SpecialFolder.LocalApplicationData), "GlowRP");
                Directory.CreateDirectory(local);
                string launcher = Path.Combine(local, "launcher.ini");
                File.WriteAllText(launcher, "[Download]\r\nServer=oce\r\n");
                GraphicsOptions.Save(GraphicsMode.High);
                var files = new[] { "FO4RelayLoader.exe", @"Data\F4SE\Plugins\FO4Relay.dll",
                    @"Data\F4SE\Plugins\FO4RPChar.dll", @"Data\FO4RPChar.esp", @"Data\FO4Relay.esp",
                    @"Data\MasterRPmap.esp", @"Data\MasterRPLoot.esp", @"Data\MasterRPSpawns.esp" };
                string line = "|" + new string('a', 64) + "|3";
                var entries = new List<string>();
                foreach (string file in files) entries.Add(file + line);
                string manifest = string.Join("\n", entries);
                var current = CleanGame.ParseManifest(manifest);
                var previous = CleanGame.ParseManifest(manifest + "\n" + @"Data\Interface\OldMenu.swf" + line);
                const string folder = @"Data\F4SE\Plugins";
                var settings = new Dictionary<string,string> {
                    {"FO4Relay.ini", "[Relay]\r\nPlayerID=97\r\n[Voice]\r\nPttVk=78\r\nMicGain=72\r\n"},
                    {"FO4RPChar.ini", "; original comment\n[RPChar]\nCleanOldSaves=0\n[Custom]\nS=custom value\n"},
                    {"FO4RPChar-settings.ini", "[Meta]\nVersion=1\n[Settings]\ninv.view=1\nchat.fade=0\n;end-of-settings\n"},
                    {"FO4RPChar-keybinds.ini", "[Keys]\nvoice.ptt=78\n[Pad]\nvoice.ptt=64\n"},
                    {"FO4RPChar-notify.ini", "[Notify]\nVolume=40\n"},
                    {"FO4RPChar-invgrid.ini", "[Inventory]\nGrid=0\n"},
                    {"FO4RPChar-emotefavs.ini", "[Favorites]\nSlot1=Wave\n"},
                    {"FO4RPChar-settings.ini.bad", "old backup"},
                    {"FO4RPChar-settings.ini.tmp", "cut write"},
                    {"FO4RPChar-notify.ini.5172.tmp", "cut write"},
                    {"FO4RPChar-keybinds.ini.221.tmp", "cut write"}
                };
                using (var game = CleanGame.Open(source))
                {
                    foreach (string row in previous)
                    {
                        string file = Path.Combine(game.Root, CleanGame.RowPath(row));
                        Directory.CreateDirectory(Path.GetDirectoryName(file));
                        File.WriteAllText(file, "old");
                    }
                    game.FinishUpdate(previous);
                    foreach (var v in settings)
                        File.WriteAllText(Path.Combine(game.Root, folder, v.Key), v.Value);
                    game.StartUpdate(current);
                }
                using (var game = CleanGame.Open(source))
                {
                    var old = game.PriorPaths();
                    var active = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
                    var stock = new HashSet<string>();
                    game.Audit(stock, active, old, true);
                    foreach (string file in files) File.WriteAllText(Path.Combine(game.Root, file), "new");
                    game.RemoveObsolete(old, active, stock);
                    game.InitializeIni("127.0.0.1", 7780);
                    game.Audit(stock, active, stock);
                    game.FinishUpdate(current);
                    Check(!File.Exists(Path.Combine(game.Root, @"Data\Interface\OldMenu.swf")), "retired SWF not removed");
                    CleanGame.InitializePluginIni(game.Root, "127.0.0.1", 7780);
                    foreach (var v in settings)
                        Check(File.ReadAllText(Path.Combine(game.Root, folder, v.Key)) == v.Value, "lost " + v.Key);
                    foreach (string name in new[] {"FO4RPChar.ini", "FO4Relay.ini", "FO4RPChar-settings.ini"})
                    {
                        try { CleanGame.ParseManifest(manifest + "\n" + folder + "\\" + name + line);
                              throw new Exception("manifest accepted personal settings"); }
                        catch (InvalidDataException) { }
                    }
                    var bad = Path.Combine(game.Root, folder, "FO4RPChar-settings.ini.tmp.exe");
                    File.WriteAllText(bad, "foreign");
                    try { game.Audit(stock, active, stock); throw new Exception("foreign file accepted"); }
                    catch (IOException e) { Check(e.Message.Contains("Unexpected file"), "wrong error"); }
                    File.Delete(bad);
                    string character = Path.Combine(game.Root, folder, "FO4RPChar.ini");
                    File.WriteAllText(character, "[RPChar]\r\nCleanOldSaves=1\r\nCustomHUD=1\r\n");
                    game.InitializeIni("127.0.0.1", 7780);
                    string text = File.ReadAllText(character);
                    Check(text.Contains("CustomHUD=1") && text.Contains("CleanOldSaves=0"), "legacy safety migration");
                    GraphicsMode mode;
                    Check(!GraphicsOptions.ShouldShow(false, out mode) && mode == GraphicsMode.High, "graphics selection");
                    Check(File.ReadAllText(launcher).Contains("Server=oce"), "download server");

                    string template = Path.Combine(game.Root, "Fallout4", "Fallout4Prefs.ini");
                    Directory.CreateDirectory(Path.GetDirectoryName(template));
                    File.WriteAllText(template, "[General]\nbGamepadEnable=1\n[AudioMenu]\nfAudioMasterVolume=1.0\n");
                    File.WriteAllText(Path.Combine(game.Root, "Fallout4_Default.ini"), "[General]\nsLocalSavePath=Saves\n");
                    Directory.CreateDirectory(GameSettings.MyGamesDir);
                    string prefs = Path.Combine(GameSettings.MyGamesDir, "Fallout4Prefs.ini");
                    File.WriteAllText(prefs, "[Display]\nvanilla=untouched");
                    using (var p = CleanProfile.Begin(game.Root))
                    {
                        var i = GameSettings.Ini.Load(prefs);
                        i.Set("General", "bGamepadEnable", "1");
                        i.Set("AudioMenu", "fAudioMasterVolume", "0.28");
                        i.Set("Interface", "bGeneralSubtitles", "1");
                        i.Set("Interface", "uHUDActiveEffectWidget", "0");
                        i.Set("Display", "sAntiAliasing", "FXAA");
                        i.Set("Display", "iTexMipMapSkip", "1");
                        i.Set("Controls", "fMouseHeadingSensitivity", "0.028");
                        i.Set("Archive", "sResourceDataDirsFinal", "foreign");
                        i.Set("Controls", "bForeignPlugin", "1");
                        i.Save(prefs);
                        p.ApplyGraphics(GraphicsOptions.Overrides(GraphicsMode.High));
                        p.KeepPreferences();
                    }
                    using (var p = CleanProfile.Begin(game.Root))
                    {
                        string text2 = File.ReadAllText(prefs);
                        foreach (string s in new[] { "bGamepadEnable=1", "fAudioMasterVolume=0.28", "bGeneralSubtitles=1",
                            "uHUDActiveEffectWidget=0", "sAntiAliasing=FXAA", "iTexMipMapSkip=1", "fMouseHeadingSensitivity=0.028" })
                            Check(text2.Contains(s), "lost game preference " + s);
                        Check(!text2.Contains("Foreign") && !text2.Contains("foreign"), "foreign key crossed profiles");
                        File.WriteAllText(prefs, "[AudioMenu]\nfAudioMasterVolume=0.45\n");
                        p.KeepPreferences();
                    }
                    using (CleanProfile.Begin(game.Root))
                    {
                        string text2 = File.ReadAllText(prefs);
                        Check(text2.Contains("bGamepadEnable=1") && text2.Contains("fAudioMasterVolume=0.45") &&
                              text2.Contains("bGeneralSubtitles=1"), "partial writer cleared preferences");
                    }
                    Check(File.ReadAllText(prefs) == "[Display]\nvanilla=untouched", "changed vanilla profile");
                }
                Console.WriteLine("Existing-player update, recovery, managed and vanilla preferences passed.");
            }
            finally { LocalTest.Root = null; }
        }

        static void CheckSteamCopies(string root)
        {
            string source = Path.Combine(root, "Steam", "Fallout 4");
            string stage = Path.Combine(root, "staging");
            Directory.CreateDirectory(stage);
            Directory.CreateDirectory(Path.Combine(source, "Data"));
            const string meshes = @"Data\Fallout4 - Meshes.ba2", other = @"Data\Textures.ba2";
            var catalog = new HashSet<string> { meshes, other, "Fallout4.exe" };
            foreach (string rel in catalog) File.WriteAllText(Path.Combine(source, rel), "abcd");
            File.WriteAllText(Path.Combine(source, "mod.dll"), "foreign");
            using (var game = CleanGame.Open(source))
            {
                string to = Path.Combine(game.Root, meshes), original = Path.Combine(source, meshes);
                Func<string, string, int> link = (temp, from) =>
                    from.EndsWith(".ba2") ? 17 : CleanSteamFiles.TryLink(temp, from);
                Func<Func<int,long,int,bool>,HashSet<string>> run = ask =>
                    CleanSteamFiles.PrepareFiles(source, game.Root, stage, null, null, catalog, null, ask, link);
                try { run(null); throw new Exception("unexpected silent copy"); }
                catch (IOException ex) { Check(ex.Message.Contains("17"), "link error missing"); }
                try { run((count, size, error) => false); throw new Exception("ignored cancel"); }
                catch (IOException ex) { Check(ex.Message.Contains("cancelled"), "cancel failed"); }
                Check(!File.Exists(to), "cancel leaves failed file untouched");
                int asks = 0;
                var official = run((count, size, error) => { ++asks; return count == 2 && size == 8 && error == 17; });
                Check(asks == 1 && File.ReadAllText(to) == "abcd" && !CleanSteamFiles.SameFile(original, to),
                      "failed links copied with one confirmation");
                Check(CleanSteamFiles.SameFile(Path.Combine(source, "Fallout4.exe"),Path.Combine(game.Root,"Fallout4.exe")),
                      "working links retained");
                Check(!File.Exists(Path.Combine(game.Root,"mod.dll")), "extra mod excluded");
                run((count,size,error) => { throw new Exception("asked again for unchanged copies"); });
                File.WriteAllText(original, "new archive");
                run((count,size,error) => count == 1 && size == 11);
                Check(File.ReadAllText(to) == "new archive", "Steam changes refreshed");
                File.WriteAllText(to, "modified");
                Check(!CleanSteamFiles.MatchesCopy(to, CleanSteamFiles.ReadCopies(game.Root)[meshes]),
                      "uninstall preserves changed copy");
                run((count,size,error) => count == 1 && size == 11);
                Check(File.ReadAllText(to) == "new archive" && File.ReadAllText(original) == "new archive",
                      "managed changes repaired without editing Steam");
                game.Audit(official, new HashSet<string>(), new HashSet<string>());
                Check(Directory.GetFileSystemEntries(stage).Length == 0, "no staged files left");
            }
            Console.WriteLine("Mixed hard links, copy approval, reuse, repair and managed audit passed.");
        }

        static void CheckCreations(string root)
        {
            string library = Directory.CreateDirectory(Path.Combine(root, "Creations")).FullName;
            string source = Directory.CreateDirectory(Path.Combine(library, "Fallout 4")).FullName;
            var empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string backup = Path.Combine(library, "Glow RP Creation Backups");
            using (var game = CleanGame.Open(source))
            {
                Directory.CreateDirectory(Path.Combine(game.Root, "Data"));
                const string stale = @"Data\ccacxfo4001-vsuit - main.ba2";
                const string active = @"Data\ccBGSFO4001-PipBoy(Black) - Main.ba2";
                string[] leftovers = {stale, @"Data\ccACXFO4001-VSuit - Textures.ba2", @"Data\ccACXFO4001-VSuit.esl"};
                var official = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { active };
                File.WriteAllText(Path.Combine(game.Root,active),"current");
                string steam = Path.Combine(source,"stock.ba2");
                File.WriteAllText(steam,"unchanged");
                Check(CleanSteamFiles.TryLink(Path.Combine(game.Root,stale),steam)==0, "test link");
                for(int i=1;i<leftovers.Length;i++) File.WriteAllText(Path.Combine(game.Root,leftovers[i]),leftovers[i]);
                Action recover = () => game.Audit(official,empty,empty,recoverStaleFiles:true);
                try { game.Audit(official,empty,empty); throw new Exception("strict audit accepted an orphan"); }
                catch(IOException) {}
                foreach (string foreign in new[]{@"Data\ccacxfo4001-vsuit - main.ba2.dll",@"Data\other - main.ba2",
                    @"Data\ccacxfo4001-vsuit.txt",@"Data\fake\ccacxfo4001-vsuit - main.ba2", @"Data\ccabcFO4001-bad.ba2"})
                {
                    string p=Path.Combine(game.Root,foreign);
                    Directory.CreateDirectory(Path.GetDirectoryName(p));
                    File.WriteAllText(p,"keep");
                    try { recover(); throw new Exception("accepted " + foreign); }
                    catch (IOException ex) { Check(ex.Message.Contains(foreign),"wrong audit failure"); }
                    Check(!Directory.Exists(backup) && File.Exists(p),"audit mutated files before finishing");
                    File.Delete(p);
                }
                recover();
                game.Audit(official,empty,empty);
                recover();
                Check(Directory.GetDirectories(backup).Length==1,"duplicate backup");
                string first=Directory.GetDirectories(backup)[0];
                foreach (string rel in leftovers)
                    Check(!File.Exists(Path.Combine(game.Root,rel)) && File.Exists(Path.Combine(first,rel)), "lost "+rel);
                Check(CleanSteamFiles.SameFile(steam,Path.Combine(first,stale)) && File.ReadAllText(steam)=="unchanged"
                    && File.ReadAllText(Path.Combine(game.Root,active))=="current", "Steam or official file changed");
            }
            Console.WriteLine("Creation Club leftover, hard link, strict audit, unrelated files and retry passed.");
        }

        static byte[] TestManifest(byte[] suffix)
        {
            byte[] path = System.Text.Encoding.UTF8.GetBytes(@"Data\Fallout4.esm");
            using (var bytes=new MemoryStream())
            using (var w=new BinaryWriter(bytes))
            {
                w.Write(0x71f617d0u); w.Write(4+path.Length+suffix.Length);
                w.Write((byte)10); w.Write((byte)(2+path.Length+suffix.Length));
                w.Write((byte)10); w.Write((byte)path.Length); w.Write(path); w.Write(suffix);
                w.Write(0x1f4812beu); w.Write(4); w.Write(new byte[]{8, 12, 16, 13});
                w.Write(0x32c415abu);
                return bytes.ToArray();
            }
        }

        static void CheckDepotRecovery(string root)
        {
            string a=Directory.CreateDirectory(Path.Combine(root,"bad-cache")).FullName;
            string b=Directory.CreateDirectory(Path.Combine(root,"next-cache")).FullName;
            const ulong exe=4737695048810094469;
            var caches=new[]{a,b};
            Check(CleanSteamFiles.ResolveDepot(caches,377162,exe)[0]=="Fallout4.exe","no fallback");
            File.WriteAllBytes(Path.Combine(a,"377162_"+exe+".manifest"),new byte[]{42});
            Check(CleanSteamFiles.ResolveDepot(caches,377162,exe)[0]=="Fallout4.exe","broken metadata");
            try { CleanSteamFiles.ResolveDepot(caches,377162,exe+1); throw new Exception("used wrong revision"); }
            catch(IOException ex){ Check(ex.Message.Contains((exe+1).ToString()),"missing version details"); }
            File.WriteAllBytes(Path.Combine(a,"12_13.manifest"),new byte[]{1,2,3});
            string secondary = Path.Combine(b,"12_13.manifest");
            File.WriteAllBytes(secondary,TestManifest(new byte[]{58,0}));
            Check(CleanSteamFiles.ResolveDepot(caches,12,13)[0]==@"Data\Fallout4.esm","second cache and empty target");
            foreach(byte[] suffix in new[]{new byte[]{58,1,65},new byte[]{24,128,4},new byte[]{56,0}})
            {
                File.WriteAllBytes(secondary,TestManifest(suffix));
                try{ CleanSteamFiles.ResolveDepot(new[]{b},12,13);throw new Exception("link metadata accepted"); }
                catch(IOException ex){ Check(ex.Message.Contains("Unexpected Steam depot file metadata"),"wrong metadata error"); }
            }
            Console.WriteLine("Steam manifest recovery, alternate cache, version and link validation passed.");
        }

        static void CheckLanguageChange(string root)
        {
            string library = Path.Combine(root, "Second library");
            string source = Path.Combine(library, "Fallout 4");
            string backup = Path.Combine(library, "Glow RP Language Backups");
            string stage = Path.Combine(library, "stage");
            Directory.CreateDirectory(stage);
            Directory.CreateDirectory(Path.Combine(source, @"Data\Video"));
            const string pl = @"Data\Video\Endgame_FEMALE_A_PL.bk2", en = @"Data\Video\Endgame_FEMALE_A.bk2";
            const string vfr = @"Data\DLCCoast - Voices_fr.ba2", ven = @"Data\DLCCoast - Voices_en.ba2";
            const string intro = @"Data\Video\GameIntro_V3_B.bk2", oldIntro = @"Data\Video\GameIntro_V3_B_PL.bk2";
            var content = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { intro };
            var empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var polish = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { pl, oldIntro };
            var english = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { en, ven, intro };
            foreach (var item in new[] { pl, en, oldIntro, intro, ven })
                File.WriteAllText(Path.Combine(source, item), item);
            using (var game = CleanGame.Open(source))
            {
                Func<HashSet<string>,HashSet<string>> prepare = catalog => CleanSteamFiles.PrepareFiles(
                    source, game.Root, stage, null, CleanGame.OfficialOverrides(content), catalog,
                    null, null, CleanSteamFiles.TryLink);
                prepare(polish);
                File.WriteAllText(Path.Combine(game.Root, vfr), "old copy");
                File.WriteAllText(Path.Combine(game.Root, intro), "Glow video");
                // Steam removed the old intro link, but the managed entry is still present.
                File.Delete(Path.Combine(source, oldIntro));
                var current = prepare(english);
                Action recover = () => game.Audit(current, content, empty, recoverStaleFiles: true);
                foreach (var name in new[] { @"Data\Video\Custom_PL.bk2", @"Data\Video\Endgame_FEMALE_A_PL.bk2.dll",
                        @"Data\Video\Endgame_MALE_A_PL.bk2", @"Data\Video\Endgame_FEMALE_A_XX.bk2",
                        @"Data\Fallout4 - Textures_pl.ba2", @"Data\Endgame_FEMALE_A_PL.bk2" })
                {
                    string file = Path.Combine(game.Root, name);
                    File.WriteAllText(file, "foreign");
                    try { recover(); throw new Exception("accepted " + name); }
                    catch (IOException ex) { Check(ex.Message.Contains(name), "unexpected audit failure " + ex); }
                    Check(!Directory.Exists(backup) && File.Exists(file), "no partial recovery on unknown entries");
                    File.Delete(file);
                }
                try { game.Audit(current, content, empty); throw new Exception("final audit ignored old media"); }
                catch (IOException) {}
                recover();
                game.Audit(current, content, empty);
                string first = Directory.GetDirectories(backup)[0];
                Check(File.ReadAllText(Path.Combine(first, pl)) == pl &&
                      File.ReadAllText(Path.Combine(first, vfr)) == "old copy" &&
                      File.ReadAllText(Path.Combine(first, oldIntro)) == oldIntro, "old videos and voices preserved");
                Check(CleanSteamFiles.SameFile(Path.Combine(first, pl), Path.Combine(source, pl)) &&
                      CleanSteamFiles.SameFile(Path.Combine(game.Root, en), Path.Combine(source, en)) &&
                      File.ReadAllText(Path.Combine(game.Root, intro)) == "Glow video", "Steam and Glow files untouched");
                recover();
                Check(Directory.GetDirectories(backup).Length == 1, "retry is a no-op");
                var switched = prepare(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { pl, ven });
                game.Audit(switched, content, empty, recoverStaleFiles: true);
                game.Audit(switched, content, empty);
                Check(!File.Exists(Path.Combine(game.Root, en)) && File.Exists(Path.Combine(game.Root, pl)) &&
                      File.Exists(Path.Combine(source, en)) && File.Exists(Path.Combine(first, pl)), "reverse switch");
            }
            Console.WriteLine("Steam language changes, backup, retry and strict audit checks passed.");
        }

        static void CheckInterruptedGraphics(string root)
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "Interrupted", "Fallout 4")).FullName;
            const string pack = @"Data\GlowGraphics\High\";
            const string texture = @"textures\landscape\rocks\blastedforestrocksgrain_d.dds";
            const string stars = @"Meshes\Sky\Stars.nif";
            var empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { pack + texture, pack + stars };
            var old = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { pack + @"textures\old.dds" };
            using (var game = CleanGame.Open(source))
            {
                foreach (var path in new[] {pack + texture, pack + stars, pack + @"textures\old.dds"})
                {
                    string tmp = Path.Combine(game.Root, path + ".fo4dl");
                    Directory.CreateDirectory(Path.GetDirectoryName(tmp));
                    File.WriteAllText(tmp, "partial");
                }
                var hash = Path.Combine(game.Root, pack + texture);
                var nif = Path.Combine(game.Root, pack + stars);
                File.WriteAllText(nif, "valid");
                string foreign = hash + ".bad.fo4dl";
                File.WriteAllText(foreign, "unrelated");
                GraphicsAssets.Recover(game.Root);
                try { game.Audit(empty, active, old, recoverStaleFiles: true); throw new Exception("accepted foreign partial"); }
                catch (IOException ex) { Check(ex.Message.Contains("bad.fo4dl"), "wrong unexpected file"); }
                Check(File.Exists(foreign) && File.Exists(hash + ".fo4dl"), "failed audit changed files");
                File.Delete(foreign);
                game.Audit(empty, active, old, recoverStaleFiles: true);
                Check(Directory.GetFiles(game.Root, "*.fo4dl", SearchOption.AllDirectories).Length == 0 &&
                      !File.Exists(hash) && File.ReadAllText(nif) == "valid", "remove only abandoned downloads");
                File.WriteAllText(hash, "verified replacement");
                game.Audit(empty, active, empty);
                var mounted = Path.Combine(game.Root, "Data", texture);
                using (GraphicsAssets.Mount(game.Root, GraphicsMode.High))
                    Check(CleanSteamFiles.SameFile(hash, mounted), "mount repaired texture");
                Check(!File.Exists(mounted) && File.Exists(hash), "unmount repaired texture");
                File.WriteAllText(hash + ".exe", "foreign");
                try { GraphicsAssets.Recover(game.Root); throw new Exception("unsupported asset accepted"); }
                catch (IOException ex) { Check(ex.Message.Contains("Unsupported graphics asset"), "unexpected graphics error"); }
            }
            Console.WriteLine("Interrupted high graphics downloads, strict audit and remount passed.");
        }

        static void Main()
        {
            CheckProtonPaths();
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var root = Path.GetFullPath("sandbox");
            Directory.CreateDirectory(root);
            // The harness owns only its temporary tree. Ignore a real game on the test machine.
            var processes = (string[])typeof(CleanProfile).GetField("GameProcessNames",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).GetValue(null);
            for (int i = 0; i < processes.Length; i++) processes[i] = "GlowLauncherTestNoGame";
            CheckUserPreferences(root);
            CheckSteamCopies(root);
            var menuList = new List<string>();
            foreach (var menu in new[] {"MainMenu","RPCharTitle","RPCharStartPicker","RPCharNamePrompt","RPCharSMChargen","RPCharChargenHint"})
                menuList.Add("Data/Interface/"+menu+".swf|"+new string('a',64)+"|64");
            foreach(var missing in new[] {true,false})
            {
                if (!missing) menuList.Add("Data/Interface/RPCharCreator.swf|"+new string('a',64)+"|0");
                try { CleanGame.RequireEntryMenus(menuList.ToArray()); throw new Exception("incomplete creator accepted"); }
                catch(InvalidDataException e) { Check(e.Message.Contains("RPCharCreator"),"wrong required menu"); }
            }
            menuList[menuList.Count-1]=@"Data\Interface\rpcharcreator.swf|"+new string('a',64)+"|100";
            CleanGame.RequireEntryMenus(menuList.ToArray());
            Console.WriteLine("Required entry menus and empty creator check passed.");
            CheckCreations(root);
            CheckDepotRecovery(root);
            CheckLanguageChange(root);
            CheckInterruptedGraphics(root);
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
    assert 'game.Audit(official, content, previous, recoverStaleFiles: true)' in install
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
