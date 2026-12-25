using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace FO4Relay
{
    // The Steam game is the source of stock files. Only the launcher-owned sibling is writable here.
    sealed partial class CleanGame : IDisposable
    {
        const string Marker = ".glow-managed";
        const string LockFile = ".glow-install.lock";
        const string ManifestFile = ".glow-content-manifest";
        const string PendingFile = ".glow-content-pending";
        const string MarkerText = "Glow RP managed game v1";
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
        static readonly Regex MipCache = new Regex(@"^Data\\GlowGraphics\\Cache\\[0-9a-f]{64}\.dds(?:\.tmp)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex AddressLibrary = new Regex(@"^version-\d+-\d+-\d+-\d+\.bin$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // LogInit falls back to a per-process log when the normal loader log is busy.
        static readonly Regex GameOutput = new Regex(@"^(ScreenShot\d+\.png|FO4RelayLoader(?:-pid[0-9]{1,10})?\.log|Fallout4\.exeDataF4SEPluginsFO4RPChar-gunparts\.ini)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex PluginOutput = new Regex(@"^(FO4(Relay|RPChar)(-[a-z0-9_-]+|_[a-z0-9_-]+)?\.(ini|txt|log|json|dmp)|FO4(Relay|RPChar)\.dll\.in-use-[a-z0-9-]+\.old)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex GameCapture = new Regex(@"^FO4Relay-(gaitcycles\.bin(\.tmp\d+)?|bonecap-pid\d+\.bin)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex BuildPicture = new Regex(@"^Data\\Textures\\Interface\\RPBuild\\(_pack\.txt|[0-9a-f]{8}_d\.dds(\.\d+\.tmp)?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // TitleOverlay::FaceMount writes <portrait key>_d.DDS.tmp before renaming it.
        static readonly Regex PortraitCache = new Regex(@"^Data\\Textures\\Interface\\RPPortraits\\[0-9a-f]{16}_d\.dds(?:\.tmp)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly HashSet<string> GlowPlugins = new HashSet<string>(Paths) {
            @"Data\FO4RPChar.esp", @"Data\FO4Relay.esp", @"Data\MasterRPmap.esp",
            @"Data\MasterRPLoot.esp", @"Data\MasterRPSpawns.esp"
        };
        static readonly HashSet<string> VanillaVideoOverrides = new HashSet<string>(Paths) {
            @"Data\Video\GameIntro_V3_B.bk2", @"Data\Video\MainMenuLoop.bk2"
        };
        readonly FileStream lease;
        public readonly string Root;

        CleanGame(string root, FileStream lease)
        {
            Root = root;
            this.lease = lease;
        }

        public static string InstallPath(string source)
        {
            if (string.IsNullOrWhiteSpace(source)) return null;
            var directory = new DirectoryInfo(Path.GetFullPath(source));
            if (directory.Parent == null || Paths.Equals(directory.Name, "Glow RP Managed")) return null;
            return Path.Combine(directory.Parent.FullName, "Glow RP Managed");
        }

        public static bool IsInstalled(string root)
        {
            if (root == null || !File.Exists(Path.Combine(root, Marker))) return false;
            try
            {
                string[] rows = ParseManifest(File.ReadAllText(Path.Combine(root, ManifestFile)));
                return rows.All(row => File.Exists(Path.Combine(root, RowPath(row))));
            }
            catch (InvalidDataException) { return false; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        public static CleanGame Open(string source, bool create = true)
        {
            if (CleanProfile.GameRunning()) throw new IOException("Close Fallout 4 and its loader before changing the Glow install.");
            var root = InstallPath(source);
            if (root == null) throw new IOException("Select your original Steam Fallout 4 folder.");
            CheckPath(root, root);
            string marker = Path.Combine(root, Marker);
            if (!File.Exists(marker))
            {
                if (!create) throw new IOException("There is no managed Glow install at " + root);
                Directory.CreateDirectory(root);
                if (Directory.EnumerateFileSystemEntries(root).Any())
                    throw new IOException("Folder already exists and is not managed by Glow: " + root);
                using (var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, Utf8)) writer.Write(MarkerText);
            }
            CheckPath(root, marker);
            if (File.ReadAllText(marker) != MarkerText) throw new IOException("Invalid Glow install marker: " + marker);
            string lockPath = Path.Combine(root, LockFile);
            CheckPath(root, lockPath);
            return new CleanGame(root, new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }

        public static string RelativePath(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("Empty file path in the Glow manifest.");
            string path = value.Replace('/', '\\');
            var invalid = Path.GetInvalidFileNameChars();
            foreach (var part in path.Split('\\'))
            {
                if (part.Length == 0 || part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal) ||
                    part.IndexOfAny(invalid) >= 0 || Regex.IsMatch(part.Split('.')[0], @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    throw new InvalidDataException("Invalid file path in the Glow manifest: " + value);
            }
            return path;
        }

        public static string[] ParseManifest(string content)
        {
            var rows = new List<string>();
            var unique = new HashSet<string>(Paths);
            foreach (var row in content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = row.Split('|');
                long size;
                if (parts.Length != 3 || !Regex.IsMatch(parts[1], "^[0-9a-fA-F]{64}$") ||
                    !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out size) || size < 0)
                    throw new InvalidDataException("Invalid Glow update manifest entry.");
                string path = RelativePath(parts[0]);
                if (!IsGlowPath(path) || !unique.Add(path)) throw new InvalidDataException("Unexpected Glow update entry: " + path);
                // Keep the server's original path spelling for the download URL.
                rows.Add(parts[0] + "|" + parts[1].ToLowerInvariant() + "|" + size.ToString(CultureInfo.InvariantCulture));
            }
            if (!unique.Contains("FO4RelayLoader.exe") || !unique.Contains(@"Data\F4SE\Plugins\FO4RPChar.dll") ||
                !unique.Contains(@"Data\F4SE\Plugins\FO4Relay.dll") || !GlowPlugins.IsSubsetOf(unique))
                throw new InvalidDataException("The update list is missing required Glow files.");
            return rows.ToArray();
        }

        static bool IsGlowPath(string path)
        {
            if (Paths.Equals(path, "FO4RelayLoader.exe") || Paths.Equals(path, "steam_appid.txt") || GlowPlugins.Contains(path)) return true;
            if (!path.Contains("\\")) return AddressLibrary.IsMatch(path);
            if (!path.StartsWith(@"Data\", StringComparison.OrdinalIgnoreCase)) return false;
            if (path.StartsWith(@"Data\F4SE\Plugins\", StringComparison.OrdinalIgnoreCase))
            {
                string name = path.Substring(@"Data\F4SE\Plugins\".Length);
                return Paths.Equals(name, "FO4Relay.dll") || Paths.Equals(name, "FO4RPChar.dll") ||
                    Paths.Equals(name, "RPLootContainers.txt") || Paths.Equals(name, "RPLootStripContainers.txt") || AddressLibrary.IsMatch(name);
            }
            // Glow's packed/loose game assets. Executable root files and plugins are allowed by name above.
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return ext != ".dll" && ext != ".exe" && ext != ".asi" && ext != ".esp" && ext != ".esl" && ext != ".esm" &&
                ext != ".sys" && ext != ".com" && ext != ".bat" && ext != ".cmd" && ext != ".ps1" && ext != ".ini";
        }

        public static string RowPath(string row) { return RelativePath(row.Split('|')[0]); }

        public HashSet<string> PriorPaths()
        {
            var paths = new HashSet<string>(Paths);
            foreach (string file in new[] { ManifestFile, PendingFile })
            {
                string full = Path.Combine(Root, file);
                CheckPath(Root, full);
                if (File.Exists(full)) paths.UnionWith(ParseManifest(File.ReadAllText(full)).Select(RowPath));
            }
            return paths;
        }

        public string LastManifest()
        {
            string file = Path.Combine(Root, ManifestFile);
            CheckPath(Root, file);
            return File.Exists(file) ? File.ReadAllText(file) : null;
        }

        public void StartUpdate(string[] rows)
        {
            string pending = Path.Combine(Root, PendingFile);
            var entries = rows.ToDictionary(RowPath, Paths);
            if (File.Exists(pending))
                foreach (string row in ParseManifest(File.ReadAllText(pending)))
                {
                    string path = RowPath(row);
                    if (!entries.ContainsKey(path)) entries.Add(path, row);
                }
            Write(Root, PendingFile, string.Join("\n", entries.Values));
        }

        public void FinishUpdate(string[] rows)
        {
            Write(Root, ManifestFile, string.Join("\n", rows));
            File.Delete(Path.Combine(Root, PendingFile));
        }

        public void RemoveObsolete(HashSet<string> previous, HashSet<string> active, HashSet<string> official)
        {
            foreach (string path in previous)
            {
                if (active.Contains(path)) continue;
                string old = Path.Combine(Root, path);
                if (!official.Contains(path) && File.Exists(old)) File.Delete(old);
                if (File.Exists(old + ".fo4dl")) File.Delete(old + ".fo4dl");
            }
        }

        public void Audit(HashSet<string> official, HashSet<string> content, HashSet<string> previous)
        {
            var todo = new Stack<string>();
            todo.Push(Root);
            bool buildPictureCache = content.Contains(@"Data\Textures\Interface\RPBuild.rpk");
            while (todo.Count != 0)
            {
                foreach (string file in Directory.EnumerateFileSystemEntries(todo.Pop()))
                {
                    string rel = file.Substring(Root.Length + 1);
                    var attr = File.GetAttributes(file);
                    if ((attr & FileAttributes.ReparsePoint) != 0) throw new IOException("Remove the linked item from the Glow folder: " + rel);
                    if ((attr & FileAttributes.Directory) != 0) { todo.Push(file); continue; }
                    if (official.Contains(rel) || content.Contains(rel) || previous.Contains(rel) || IsRuntimeOutput(rel) ||
                        (buildPictureCache && BuildPicture.IsMatch(rel))) continue;
                    if (rel.EndsWith(".fo4dl", StringComparison.OrdinalIgnoreCase))
                    {
                        string target = rel.Substring(0, rel.Length - 6);
                        if (content.Contains(target) || previous.Contains(target)) continue;
                    }
                    throw new IOException("Unexpected file in the Glow folder. Move it out to continue: " + rel);
                }
            }
        }

        public static HashSet<string> OfficialOverrides(HashSet<string> content)
        {
            var allowed = new HashSet<string>(VanillaVideoOverrides, Paths);
            allowed.IntersectWith(content);
            return allowed;
        }

        static bool IsRuntimeOutput(string rel)
        {
            if (!rel.Contains("\\"))
                return Paths.Equals(rel, Marker) || Paths.Equals(rel, LockFile) ||
                    Paths.Equals(rel, CleanSteamFiles.CopyFileList) || Paths.Equals(rel, CleanSteamFiles.CopyFileList + ".tmp") ||
                    Paths.Equals(rel, ManifestFile) || Paths.Equals(rel, PendingFile) || Paths.Equals(rel, ManifestFile + ".tmp") ||
                    Paths.Equals(rel, PendingFile + ".tmp") || GameOutput.IsMatch(rel);
            if (PortraitCache.IsMatch(rel) || MipCache.IsMatch(rel)) return true;
            const string plugins = @"Data\F4SE\Plugins\";
            if (!rel.StartsWith(plugins, StringComparison.OrdinalIgnoreCase)) return false;
            string name = rel.Substring(plugins.Length);
            return PluginOutput.IsMatch(name) || GameCapture.IsMatch(name) || Paths.Equals(name, "FO4RPChar.ini.tmp") || Paths.Equals(name, "FO4Relay.ini.tmp");
        }

        public void InitializeIni(string host, int updatePort)
        {
            string plugins = Path.Combine(Root, @"Data\F4SE\Plugins");
            Directory.CreateDirectory(plugins);
            string relay = Path.Combine(plugins, "FO4Relay.ini");
            string character = Path.Combine(plugins, "FO4RPChar.ini");
            if (!File.Exists(relay)) Write(plugins, "FO4Relay.ini", "[Relay]\r\nServerHost=" + host + "\r\nAutoOpenDiamondCity=true\r\n");
            if (!File.Exists(character)) Write(plugins, "FO4RPChar.ini", "[Server]\r\nServerHost=" + host + "\r\nServerPort=" + updatePort + "\r\n\r\n[Auth]\r\nDevMode=true\r\n\r\n[RPChar]\r\nCleanOldSaves=0\r\n");
            // The in-game save cleaner otherwise reads Bethesda's default save directory.
            var ini = GameSettings.Ini.Load(character);
            ini.Set("RPChar", "CleanOldSaves", "0");
            File.Delete(character + ".tmp");
            ini.Save(character);
        }

        public static void CheckPath(string root, string path)
        {
            for (string item = path; item != null; item = Path.GetDirectoryName(item))
            {
                try
                {
                    if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Linked paths are not supported in the Glow install: " + item);
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                if (Paths.Equals(item, root)) return;
            }
            throw new IOException("File path lies outside the Glow install: " + path);
        }

        internal static void Write(string directory, string name, string text)
        {
            string file = Path.Combine(directory, name);
            string temp = file + ".tmp";
            CheckPath(directory, file);
            CheckPath(directory, temp);
            File.Delete(temp);
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, Utf8))
                {
                    writer.Write(text);
                    writer.Flush();
                    stream.Flush(true);
                }
                if (File.Exists(file)) File.Replace(temp, file, null);
                else File.Move(temp, file);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        public void Dispose() { lease.Dispose(); }
    }
}
