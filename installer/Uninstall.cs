using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FO4Relay
{
    sealed partial class CleanProfile
    {
        internal static IDisposable LockForRemoval()
        {
            RequireGameClosed();
            var root = ProfileRoot();
            var handle = Acquire(root);
            try
            {
                RequireGameClosed();
                var profile = new CleanProfile(root, handle);
                if (Directory.Exists(profile.journal)) profile.Restore(true);
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        internal static void RemoveLegacyEntries(bool legacy)
        {
            var app = Path.Combine(LocalTest.Folder(Environment.SpecialFolder.LocalApplicationData), "Fallout4");
            foreach (var file in new[] { "plugins.txt", "loadorder.txt" })
                Filter(Path.Combine(app, file), false);
            if (legacy) Filter(Path.Combine(GameSettings.MyGamesDir, "Fallout4Custom.ini"), true);
        }

        // Preserve the original encoding, comments, line endings and other mods' order.
        static void Filter(string path, bool ini)
        {
            if (!ProfileAttributes(path).HasValue) return;
            var bytes = File.ReadAllBytes(path);
            var enc = Encoding.GetEncoding(28591); // one-to-one, including legacy ANSI
            int skip = 0;
            foreach (var candidate in new[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode })
                if (bytes.Take(candidate.GetPreamble().Length).SequenceEqual(candidate.GetPreamble()))
                {
                    enc = candidate;
                    skip = enc.GetPreamble().Length;
                    break;
                }
            string input = enc.GetString(bytes, skip, bytes.Length - skip);
            var output = new StringBuilder();
            bool general = false;
            foreach (Match line in Regex.Matches(input, @"[^\r\n]*(?:\r\n?|\n|$)"))
            {
                string text = line.Value.Trim();
                if (text.StartsWith("[")) general = text.Equals("[General]", StringComparison.OrdinalIgnoreCase);
                if (ini ? general && Regex.IsMatch(text, @"^(sIntroSequence\s*=|bPlayMainMenuMusic\s*=\s*0)\s*$", RegexOptions.IgnoreCase)
                        : PluginNames.Contains(text.TrimStart('*').Trim(), StringComparer.OrdinalIgnoreCase)) continue;
                output.Append(line.Value);
            }
            if (input == output.ToString()) return;
            if (!enc.GetBytes(input).SequenceEqual(bytes.Skip(skip))) throw new IOException("Cannot safely edit " + path);
            string copy = path + ".before-glow-removal-" + Guid.NewGuid().ToString("N") + ".bak";
            WriteNew(copy, bytes);
            ReplaceFile(path, bytes.Take(skip).Concat(enc.GetBytes(output.ToString())).ToArray());
        }
    }

    sealed partial class CleanGame
    {
        internal sealed class Removal
        {
            public int Count;
            public bool SteamRepair;
            public string Backup;
            public readonly List<string> Errors = new List<string>();

            public void Try(Action action)
            {
                try { action(); }
                catch (IOException e) { Errors.Add(e.Message); }
                catch (UnauthorizedAccessException e) { Errors.Add(e.Message); }
                catch (InvalidDataException e) { Errors.Add(e.Message); }
            }
        }

        const string MainMovie = @"Data\Video\MainMenuLoop.bk2";
        const string Intro = @"Data\Video\GameIntro_V3_B.bk2";
        const string Menu = @"Data\Interface\MainMenu.swf";

        internal static Removal Uninstall(string selected, Action<int,string> progress)
        {
            var result = new Removal();
            using (CleanProfile.LockForRemoval())
            {
                string source = CleanSteamFiles.ResolveSource(selected);
                string root = InstallPath(source);
                if (root == null || !File.Exists(Path.Combine(source, @"Data\Fallout4.esm")))
                    throw new IOException("Select the original Steam Fallout 4 folder.");
                progress(5, "Checking legacy Glow files");
                bool legacy = RemoveLegacy(source, result);
                if (!File.Exists(Path.Combine(source, MainMovie)) || !File.Exists(Path.Combine(source, Intro)))
                    result.SteamRepair = true;
                progress(50, "Restoring the Fallout 4 profile");
                result.Try(() => CleanProfile.RemoveLegacyEntries(legacy));
                progress(65, "Removing the managed install");
                result.Try(() => RemoveManaged(source, root, result));
            }
            return result;
        }

        static string Digest(string path, HashAlgorithm algorithm)
        {
            using (algorithm)
            using (var stream = File.OpenRead(path))
                return BitConverter.ToString(algorithm.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        // Older versions embedded these calls in the main movie. Never remove a
        // different mod's menu based only on the file name or the presence of Glow.
        static bool GlowMenu(string file)
        {
            using (var stream = File.OpenRead(file))
            {
                byte[] header = new byte[8];
                if (stream.Read(header, 0, 8) != 8 || header[1] != 'W' || header[2] != 'S') return false;
                int size = BitConverter.ToInt32(header, 4);
                if (size < 8 || size > 4 * 1024 * 1024) return false;
                Stream body = stream;
                if (header[0] == 'C')
                {
                    stream.Position += 2;
                    body = new DeflateStream(stream, CompressionMode.Decompress);
                }
                else if (header[0] != 'F') return false;
                using (body)
                {
                    byte[] bytes = new byte[size - 8];
                    int read = 0, n;
                    while (read < bytes.Length && (n = body.Read(bytes, read, bytes.Length - read)) > 0) read += n;
                    string text = Encoding.ASCII.GetString(bytes, 0, read);
                    return text.Contains("RPChar.QueryStartView") || text.Contains("RPChar.PollTitleAction") ||
                           text.Contains("RPMainMenu") || text.Contains("RPChar.QueryMenuMode");
                }
            }
        }

        static readonly string[] LegacyFolders = {
            @"Data\Meshes\GlowRP", @"Data\Meshes\Actors\GlowRP", @"Data\Materials\GlowRP",
            @"Data\Textures\GlowRP", @"Data\Sound\GlowRP", @"Data\Sound\FX\GlowRP",
            @"Data\Materials\RPChar", @"Data\Textures\RPChar"
        };
        static bool Branded(string rel)
        {
            return GlowPlugins.Contains(rel) || Paths.Equals(rel, "FO4RelayLoader.exe") ||
                Regex.IsMatch(rel, @"^(?:Data\\Interface\\RPChar[\w-]+\.swf|Data\\Music\\Special\\RPMenuTheme\d*\.wav|Data\\F4SE\\Plugins\\(?:FO4(?:Relay|RPChar)\.dll|RPLoot(?:Strip)?Containers\.txt)|Data\\Textures\\Interface\\RPBuild\.rpk)\z", RegexOptions.IgnoreCase) ||
                (IsRuntimeOutput(rel) && !rel.StartsWith("ScreenShot", StringComparison.OrdinalIgnoreCase) && !rel.StartsWith(".")) ||
                BuildPicture.IsMatch(rel);
        }

        static IEnumerable<string> Walk(string root, string folder, bool nested)
        {
            CheckPath(root, folder);
            if (!Directory.Exists(folder)) yield break;
            foreach (string item in Directory.GetFileSystemEntries(folder))
            {
                var attrs = File.GetAttributes(item);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    if (nested || Branded(item.Substring(root.Length + 1)))
                        throw new IOException("Linked path left untouched: " + item);
                    continue;
                }
                if ((attrs & FileAttributes.Directory) == 0) yield return item.Substring(root.Length + 1);
                else if (nested) foreach (string child in Walk(root, item, true)) yield return child;
            }
        }

        static bool RemoveLegacy(string source, Removal result)
        {
            var known = LegacyAssets.Files.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split('|')).ToLookup(pair => RelativePath(pair[0]), pair => pair[1], Paths);
            var targets = new HashSet<string>(Paths);
            foreach (string rel in new[] { "", "Data", @"Data\Interface", @"Data\F4SE\Plugins", @"Data\Music\Special", @"Data\Textures\Interface" })
                result.Try(() => targets.UnionWith(Walk(source, Path.Combine(source, rel), false).Where(Branded)));
            foreach (string rel in LegacyFolders.Concat(new[] { "RPBoard", "RPBuild", "RPCharMap", "RPIcons", "RPMainMenu",
                "RPMap", "RPScare", "RPShop", "RPSpray", "RPTour", "RPPortraits" }.Select(n => @"Data\Textures\Interface\" + n)))
                result.Try(() => targets.UnionWith(Walk(source, Path.Combine(source, rel), true)
                    .Where(f => Regex.IsMatch(f, @"\.(?:nif|hkx|dds|bgsm|bgem|wav|xwm|rpk|lip|tri|txt|tmp)\z", RegexOptions.IgnoreCase))));

            foreach (var group in known.OrderByDescending(g => Paths.Equals(g.Key, Menu) || Paths.Equals(g.Key, MainMovie)))
            {
                string rel = group.Key;
                if (Paths.Equals(rel, Intro) || Paths.Equals(rel, @"Data\Music\Special\MUS_MainTheme.xwm")) continue;
                if (targets.Count == 0 && !Paths.Equals(rel, MainMovie) && !Paths.Equals(rel, Menu)) continue;
                result.Try(() => {
                    string file = Path.Combine(source, rel);
                    CheckPath(source, file);
                    if (!File.Exists(file)) return;
                    if (group.Contains(Digest(file, SHA256.Create())) || (Paths.Equals(rel, Menu) && GlowMenu(file)))
                        targets.Add(rel);
                });
            }
            if (targets.Count == 0) return false;
            // An old direct install could leave a root address library and app ID.
            // Shared libraries in F4SE's own folder may belong to another mod.
            foreach (var pair in new[] {
                new[] { "steam_appid.txt", "ad1cc1d6b575d43d40c8f934cd8d1cd34d2334742a9ac93b7e22a0b166911fc5" },
                new[] { "version-1-11-240-0.bin", "65985cc2259384a13cffb538d74776e422e62b0cd3766485a000620242b72b06" },
                new[] { "version-1-11-221-0.bin", "2fdcc2a0926659c37255d2eaf335775240ec7fefdf6cb3b35b063faca25a448f" }
            })
                result.Try(() => {
                    string file = Path.Combine(source, pair[0]);
                    CheckPath(source, file);
                    if (File.Exists(file) && Digest(file, SHA256.Create()) == pair[1]) targets.Add(pair[0]);
                });
            foreach (string rel in new[] { Intro, @"Data\Music\Special\MUS_MainTheme.xwm" })
                result.Try(() => {
                    string file = Path.Combine(source, rel);
                    CheckPath(source, file);
                    if (File.Exists(file) && new FileInfo(file).Length == 0) targets.Add(rel);
                });

            // Quarantine old direct installs on the same volume. Never write through
            // a hard link, and never trust the network to choose Steam removal paths.
            string backup = Path.Combine(Directory.GetParent(source).FullName, "Glow RP removed " + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(backup);
            result.Backup = backup;
            foreach (string rel in targets)
                result.Try(() => {
                    string file = Path.Combine(source, rel), dst = Path.Combine(backup, rel);
                    CheckPath(source, file);
                    CheckPath(backup, dst);
                    Directory.CreateDirectory(Path.GetDirectoryName(dst));
                    File.Move(file, dst);
                    ++result.Count;
                });
            // Steam depot 377161 original video content identifiers.
            RestoreVideo(source, MainMovie, @"Data\Video\MainMenuLoop.vanilla.bk2", "851d6acbccbbced72f9bc8ecbd39a8c742513e17", result);
            RestoreVideo(source, Intro, Intro + ".bak", "a0cfd6cc9c6370362e08e6e49769abda9cc035b6", result);
            return true;
        }

        static void RestoreVideo(string source, string rel, string original, string expected, Removal result)
        {
            result.Try(() => {
                string file = Path.Combine(source, rel);
                CheckPath(source, file);
                if (File.Exists(file)) return;
                string copy = Path.Combine(source, original);
                CheckPath(source, copy);
                if (File.Exists(copy) && Digest(copy, SHA1.Create()) == expected)
                    File.Copy(copy, file, false);
                else result.SteamRepair = true;
            });
        }

        static void RemoveManaged(string source, string root, Removal result)
        {
            CheckPath(root, root);
            if (!File.Exists(Path.Combine(root, Marker))) return;
            using (var game = Open(source, false))
            {
                GraphicsAssets.Recover(root);
                var owned = new HashSet<string>(Paths);
                var copies = CleanSteamFiles.ReadCopies(root);
                try { owned.UnionWith(game.PriorPaths()); }
                catch (InvalidDataException) { /* Incomplete install. Recover by known names and linked file identities. */ }
                foreach (string rel in owned.ToArray()) owned.Add(rel + DownloadSuffix);
                var shared = new HashSet<string>(LegacyAssets.Files.Split(new[] {'\r','\n'}, StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => RelativePath(line.Split('|')[0])), Paths);
                foreach (string rel in Walk(root, root, true))
                {
                    if (Paths.Equals(rel, LockFile) || Paths.Equals(rel, Marker)) continue;
                    if (Branded(rel) || shared.Contains(rel) || Paths.Equals(rel, "steam_appid.txt") ||
                        (IsRuntimeOutput(rel) && !rel.StartsWith("ScreenShot", StringComparison.OrdinalIgnoreCase)) ||
                        AddressLibrary.IsMatch(rel) || (rel.StartsWith(@"Data\F4SE\Plugins\", StringComparison.OrdinalIgnoreCase) && AddressLibrary.IsMatch(Path.GetFileName(rel))) ||
                        LegacyFolders.Any(f => rel.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase)) ||
                        rel.StartsWith(@"Data\Textures\Interface\RP", StringComparison.OrdinalIgnoreCase))
                    {
                        owned.Add(rel);
                        continue;
                    }
                    string from = Path.Combine(source, rel);
                    if (rel.StartsWith("ScreenShot", StringComparison.OrdinalIgnoreCase)) continue;
                    if (copies.TryGetValue(rel, out string stamp) && CleanSteamFiles.MatchesCopy(Path.Combine(root, rel), stamp))
                        owned.Add(rel);
                    else if (File.Exists(from))
                    {
                        CheckPath(source, from);
                        if (CleanSteamFiles.SameFile(from, Path.Combine(root, rel))) owned.Add(rel);
                    }
                }
                foreach (string rel in owned.Where(rel => File.Exists(Path.Combine(root, rel))))
                    result.Try(() => { string file = Path.Combine(root, rel); CheckPath(root, file); File.Delete(file); ++result.Count; });
            }
            // A new launch can reuse the marker if the player kept screenshots or other files.
            Prune(root);
            if (Directory.EnumerateFileSystemEntries(root).All(p => Paths.Equals(Path.GetFileName(p), Marker) || Paths.Equals(Path.GetFileName(p), LockFile)))
            {
                File.Delete(Path.Combine(root, LockFile));
                File.Delete(Path.Combine(root, Marker));
                Directory.Delete(root, false);
            }
        }

        static void Prune(string folder)
        {
            foreach (string child in Directory.GetDirectories(folder))
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                Prune(child);
                if (!Directory.EnumerateFileSystemEntries(child).Any()) Directory.Delete(child, false);
            }
        }
    }
}
