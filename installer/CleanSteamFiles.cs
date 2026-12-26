using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FO4Relay
{
    static class CleanSteamFiles
    {
        const uint DepotPayload = 0x71f617d0, DepotMetadata = 0x1f4812be, DepotEnd = 0x32c415ab;
        const ulong DirectoryFlag = 64, InstallScriptFlag = 256, SymlinkFlag = 512;
        static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        // Check the runtime itself. Environment variables alone aren't proof.
        internal static readonly bool IsWine = GetProcAddress(GetModuleHandle("ntdll.dll"), "wine_get_version") != IntPtr.Zero;
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        static readonly Regex VdfTokens = new Regex(@"\s*(?://[^\r\n]*|""((?:[^""\\]|\\.)*)""|([{}]))",
            RegexOptions.CultureInvariant);
        static readonly Regex DeviceName = new Regex(@"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static HashSet<string> Prepare(string sourceGamePath, string managedGamePath, Action<string> progress,
            ISet<string> glowOverrides = null, Func<int, long, int, bool> confirmCopies = null)
        {
            string source = ResolveSource(sourceGamePath);
            string managed = CanonicalRoot(managedGamePath);
            if (Names.Equals(source, managed) || IsInside(source, managed) || IsInside(managed, source))
                throw new IOException("Choose a separate folder for the managed Glow install.");
            string boundary = SteamBoundary(source, IsWine);
            var catalog = InstalledFiles(source);
            CheckDirectory(managed, true, boundary);
            // An interrupted link operation may leave a temporary name. Keep it outside
            // Fallout's directory so it can never affect the managed allowlist.
            string stage = managed + ".glow-steam-stage-" + Guid.NewGuid().ToString("N");
            CheckDirectory(stage, true, boundary);
            try { return PrepareFiles(source, managed, stage, progress, glowOverrides, catalog, boundary,
                IsWine ? confirmCopies : null, TryLink); }
            finally
            {
                try { Directory.Delete(stage); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal static string ResolveSource(string selected)
        {
            if (string.IsNullOrWhiteSpace(selected))
                throw new IOException("Select Fallout 4's original Steam installation.");
            string requested = CanonicalRoot(selected);
            const uint backupSemantics = 0x02000000;
            using (var directory = CreateFile(requested, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
                FileMode.Open, backupSemantics, IntPtr.Zero))
            {
                if (directory.IsInvalid)
                    throw new IOException("Could not open the selected Fallout 4 folder: " + requested);
                // Resolve Steam library junctions before picking the managed install's volume.
                var target = new StringBuilder(512);
                uint length = GetFinalPathNameByHandle(directory, target, (uint)target.Capacity, 0);
                if (length >= target.Capacity && length < 32768)
                {
                    target.EnsureCapacity((int)length);
                    length = GetFinalPathNameByHandle(directory, target, (uint)target.Capacity, 0);
                }
                if (length == 0 || length >= target.Capacity)
                    throw new IOException("Could not resolve the selected Steam folder: " + requested);
                string resolved = target.ToString();
                if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                    resolved = @"\\" + resolved.Substring(8);
                else if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal))
                    resolved = resolved.Substring(4);
                string source = CanonicalRoot(resolved);
                CheckDirectory(source, false, SteamBoundary(source, IsWine));
                if (!CheckFile(Path.Combine(source, "Fallout4.exe")))
                    throw new IOException("Fallout4.exe is missing from the selected Steam folder: " + source);
                return source;
            }
        }

        internal static HashSet<string> PrepareFiles(string source, string managed, string stage, Action<string> progress,
            ISet<string> glowOverrides, HashSet<string> catalog, string boundary,
            Func<int, long, int, bool> confirmCopies, Func<string, string, int> link)
        {
            var paths = new HashSet<string>(Names);
            var copies = new List<string>();
            var receipts = ReadCopies(managed);
            int firstError = 0;
            long bytes = 0;
            foreach (string rel in catalog)
            {
                // Approved Glow data replacements come from Glow's update manifest.
                // The game executable and root libraries always come from Steam.
                if (glowOverrides != null && glowOverrides.Contains(rel))
                {
                    if (!rel.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Glow's update manifest overlaps a protected Steam file: " + rel);
                    continue;
                }
                paths.Add(rel);
                progress?.Invoke("Linking Steam file: " + rel);
                try
                {
                    string from = Path.Combine(source, rel), to = Path.Combine(managed, rel);
                    CheckDirectory(Path.GetDirectoryName(from), false, boundary);
                    CheckDirectory(Path.GetDirectoryName(to), true, boundary);
                    if (!CheckFile(from))
                        throw new FileNotFoundException("Steam file is missing: " + from);
                    var sourceId = Identity(from);
                    if (CheckFile(to))
                    {
                        var destination = Identity(to);
                        if (sourceId.Matches(destination)) continue;
                        if (confirmCopies != null && receipts.TryGetValue(rel, out string stamp)
                            && stamp == sourceId.Stamp + ":" + destination.Stamp) continue;
                    }
                    string temp = Path.Combine(stage, Guid.NewGuid().ToString("N"));
                    int error = link(temp, from);
                    if (error == 0) CommitFile(temp, to);
                    else
                    {
                        if (confirmCopies == null || error == 112 || error == 39)
                            throw new IOException("Hard link failed (error " + error + "). " +
                                (error == 112 || error == 39 ? "Free disk space and retry." : "Check the Steam drive and write permissions."));
                        if (firstError == 0) firstError = error;
                        bytes = checked(bytes + new FileInfo(from).Length);
                        copies.Add(rel);
                    }
                }
                catch (IOException ex)
                {
                    throw new IOException(rel + " — " + ex.Message, ex);
                }
            }
            if (copies.Count == 0) return paths;
            if (GetDiskFreeSpaceEx(managed, out ulong available, out _, out _) && (ulong)bytes > available)
                throw new IOException("Steam copies need " + SizeGiB(bytes) + " free. Free disk space and retry.");
            if (!confirmCopies(copies.Count, bytes, firstError))
                throw new IOException("Local copy cancelled. Retry to finish setup.");
            var buffer = new byte[1024 * 1024];
            long copied = 0;
            int previousPercent = -1;
            foreach (string rel in copies)
            {
                string from = Path.Combine(source, rel), to = Path.Combine(managed, rel);
                CheckDirectory(Path.GetDirectoryName(from), false, boundary);
                CheckDirectory(Path.GetDirectoryName(to), false, boundary);
                CheckFile(to);
                var before = Identity(from);
                string temp = Path.Combine(stage, Guid.NewGuid().ToString("N"));
                try
                {
                    using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        int n;
                        while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            output.Write(buffer, 0, n);
                            copied += n;
                            int percent = (int)(100.0 * copied / Math.Max(1, bytes));
                            if (percent != previousPercent)
                            {
                                progress?.Invoke("Local copy " + percent + "%: " + rel);
                                previousPercent = percent;
                            }
                        }
                        output.Flush(true);
                        if (output.Length != input.Length || Identity(from).Stamp != before.Stamp)
                            throw new IOException("Steam file changed during setup. Retry after Steam finishes updating.");
                    }
                    CommitFile(temp, to);
                    receipts[rel] = before.Stamp + ":" + Identity(to).Stamp;
                    // Keep completed files reusable after a cancelled or interrupted setup.
                    CleanGame.Write(managed, CopyFileList, string.Join("\n", receipts.Select(x => x.Key + "|" + x.Value)));
                }
                catch (IOException ex) { throw new IOException("Copy failed for " + rel + ": " + ex.Message, ex); }
                finally { DeleteTemp(temp); }
            }
            return paths;
        }

        internal const string CopyFileList = ".glow-steam-copies";

        // Receipts are only compared against paths independently obtained from Steam or a directory walk.
        internal static Dictionary<string, string> ReadCopies(string managed)
        {
            var result = new Dictionary<string, string>(Names);
            string file = Path.Combine(managed, CopyFileList);
            if (CheckFile(file))
                foreach (string row in ReadSmallText(file).Split('\n'))
                {
                    var fields = row.Split('|');
                    if (fields.Length == 2) result[fields[0]] = fields[1];
                }
            return result;
        }

        internal static bool MatchesCopy(string path, string receipt)
        {
            return receipt.EndsWith(":" + Identity(path).Stamp, StringComparison.Ordinal);
        }

        internal static string SizeGiB(long bytes)
        {
            return (Math.Ceiling(bytes / 1073741824.0 * 10) / 10).ToString("0.0", CultureInfo.InvariantCulture) + " GiB";
        }

        static HashSet<string> InstalledFiles(string source)
        {
            var common = Directory.GetParent(source);
            var steamApps = common?.Parent;
            if (steamApps == null || !Names.Equals(common.Name, "common") || !Names.Equals(steamApps.Name, "steamapps"))
                throw new IOException("Select Fallout 4's original Steam installation.");
            string appManifest = Path.Combine(steamApps.FullName, "appmanifest_377160.acf");
            if (!CheckFile(appManifest))
                throw new IOException("Steam has no Fallout 4 installation record for this folder.");
            var state = ParseAppState(ReadSmallText(appManifest));
            if (Scalar(state, "appid") != "377160" || !Names.Equals(Scalar(state, "installdir"), Path.GetFileName(source)))
                throw new InvalidDataException("The selected folder does not match Steam's Fallout 4 installation record.");

            var cacheDirs = new List<string>();
            // A second library may have a stale manifest while the Steam client
            // has the current one. Check both layouts, retaining the first error.
            Action<string> addRoot = raw =>
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                if (IsWine && raw[0] == '/') raw = @"Z:" + raw.Replace('/', '\\');
                if (!Path.IsPathRooted(raw)) return;
                string path = CanonicalRoot(raw);
                cacheDirs.Add(Path.Combine(path, "depotcache"));
                cacheDirs.Add(Path.Combine(path, "steamapps", "depotcache"));
            };
            cacheDirs.Add(Path.Combine(steamApps.FullName, "depotcache"));
            addRoot(steamApps.Parent.FullName);
            if (IsWine) addRoot(Environment.GetEnvironmentVariable("STEAM_COMPAT_CLIENT_INSTALL_PATH"));
            string launcherPath = Scalar(state, "LauncherPath");
            if (!string.IsNullOrEmpty(launcherPath) && Path.IsPathRooted(launcherPath))
                addRoot(Path.GetDirectoryName(launcherPath));
            using (var steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                addRoot(steam?.GetValue("SteamPath") as string);
            using (var steam = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam"))
                addRoot(steam?.GetValue("InstallPath") as string);
            using (var steam = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam"))
                addRoot(steam?.GetValue("InstallPath") as string);
            var result = new HashSet<string>(Names);
            foreach (var pair in Object(state, "InstalledDepots"))
            {
                var info = pair.Value as Dictionary<string, object>;
                uint depot;
                ulong manifest;
                if (info == null || !uint.TryParse(pair.Key, NumberStyles.None, CultureInfo.InvariantCulture, out depot) ||
                    !ulong.TryParse(Scalar(info, "manifest"), NumberStyles.None, CultureInfo.InvariantCulture, out manifest))
                    throw new InvalidDataException("Steam's installed Fallout 4 depot list is invalid.");
                result.UnionWith(ResolveDepot(cacheDirs, depot, manifest));
            }
            if (!result.Contains("Fallout4.exe") || !result.Contains(@"Data\Fallout4.esm"))
                throw new InvalidDataException("Steam's Fallout 4 file list is incomplete.");
            return result;
        }

        internal static string[] ResolveDepot(IEnumerable<string> caches, uint depot, ulong manifest)
        {
            string fileName = string.Format(CultureInfo.InvariantCulture, "{0}_{1}.manifest", depot, manifest);
            Exception first = null;
            foreach (string dir in caches.Distinct(Names))
            {
                string location = Path.Combine(dir, fileName);
                if (!File.Exists(location)) continue;
                try
                {
                    CheckDirectory(dir, false, IsWine && dir.StartsWith(@"Z:\", StringComparison.OrdinalIgnoreCase)
                        && Names.Equals(Path.GetFileName(dir), "depotcache") ? dir : null);
                    if (!CheckFile(location)) continue;
                    // Read the entire manifest before publishing any of its names.
                    // No partial list survives a parse error or bleeds into a retry.
                    string[] files = ReadDepot(location, depot, manifest).ToArray();
                    if (files.Length == 0 && SteamFileLists.TryGet(fileName, out _)) throw BadDepot(fileName);
                    return files;
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException ||
                    ex is UnauthorizedAccessException || ex is DecoderFallbackException)
                {
                    if (first == null) first = ex;
                }
            }
            // Only the exact installed version qualifies. PrepareFiles still
            // checks each path and its file identity against the Steam source.
            if (SteamFileLists.TryGet(fileName, out string[] known))
                return known.Select(NormalizePath).ToArray();
            string reason = first == null ? "missing" : "unreadable (" + first.Message + ")";
            throw new IOException("Steam " + fileName + " is " + reason +
                ". Finish Steam downloads, restart Steam and retry. If it persists, send this file name to support.", first);
        }

        static string Scalar(Dictionary<string, object> tree, string key)
        {
            object node;
            return tree.TryGetValue(key, out node) ? node as string : null;
        }

        static Dictionary<string, object> Object(Dictionary<string, object> tree, string key)
        {
            object node;
            if (tree.TryGetValue(key, out node) && node is Dictionary<string, object> group) return group;
            throw new InvalidDataException("Steam's Fallout 4 installation record is missing " + key + ".");
        }

        static string ReadSmallText(string path)
        {
            if (new FileInfo(path).Length > 2 * 1024 * 1024)
                throw new InvalidDataException("Unexpected metadata size: " + Path.GetFileName(path));
            return File.ReadAllText(path, Utf8);
        }

        static Dictionary<string, object> ParseAppState(string text)
        {
            var tokens = new List<string>();
            int at = 0;
            while (at < text.Length)
            {
                var token = VdfTokens.Match(text, at);
                if (!token.Success || token.Index != at)
                {
                    if (!string.IsNullOrWhiteSpace(text.Substring(at)))
                        throw new InvalidDataException("Steam's Fallout 4 installation record contains an invalid token.");
                    break;
                }
                at += token.Length;
                if (token.Groups[1].Success)
                    tokens.Add(token.Groups[1].Value.Replace(@"\\", @"\").Replace("\\\"", "\""));
                else if (token.Groups[2].Success) tokens.Add(token.Groups[2].Value);
            }
            if (tokens.Count < 3 || !Names.Equals(tokens[0], "AppState") || tokens[1] != "{")
                throw new InvalidDataException("Steam's Fallout 4 installation record is invalid.");
            int next = 2;
            var state = ReadGroup(tokens, ref next, 0);
            if (next != tokens.Count) throw new InvalidDataException("Unexpected data after Steam's Fallout 4 installation record.");
            return state;
        }

        static Dictionary<string, object> ReadGroup(IList<string> tokens, ref int at, int depth)
        {
            var result = new Dictionary<string, object>(Names);
            if (depth < 32)
            {
                while (at < tokens.Count)
                {
                    string key = tokens[at++];
                    if (key == "}") return result;
                    if (key == "{" || at >= tokens.Count) break;
                    string value = tokens[at++];
                    if (value == "}") break;
                    result[key] = value == "{" ? (object)ReadGroup(tokens, ref at, depth + 1) : value;
                }
            }
            throw new InvalidDataException("Steam's Fallout 4 installation record is truncated.");
        }

        // SteamKit's protobuf depot format. Only metadata and file mappings are needed.
        static IEnumerable<string> ReadDepot(string file, uint depot, ulong manifest)
        {
            if (new FileInfo(file).Length > 32 * 1024 * 1024)
                throw new InvalidDataException("Unexpected Steam depot manifest size: " + Path.GetFileName(file));
            byte[] bytes = File.ReadAllBytes(file);
            int payload = -1, payloadEnd = 0, meta = -1, metaEnd = 0, at = 0;
            while (at + 4 <= bytes.Length)
            {
                uint magic = BitConverter.ToUInt32(bytes, at);
                at += 4;
                if (magic == DepotEnd) break;
                if (at + 4 > bytes.Length) throw BadDepot(file);
                int length = BitConverter.ToInt32(bytes, at);
                at += 4;
                if (length < 0 || length > bytes.Length - at) throw BadDepot(file);
                if (magic == DepotPayload && payload < 0) { payload = at; payloadEnd = at + length; }
                if (magic == DepotMetadata && meta < 0) { meta = at; metaEnd = at + length; }
                at += length;
            }
            if (payload < 0 || meta < 0 || at != bytes.Length ||
                BitConverter.ToUInt32(bytes, bytes.Length - 4) != DepotEnd) throw BadDepot(file);
            var metadata = Fields(bytes, meta, metaEnd).ToList();
            if (metadata.FirstOrDefault(f => f.Number == 1).Value != depot ||
                metadata.FirstOrDefault(f => f.Number == 2).Value != manifest ||
                metadata.FirstOrDefault(f => f.Number == 4).Value != 0) throw BadDepot(file);
            foreach (var mapping in Fields(bytes, payload, payloadEnd))
            {
                if (mapping.Number != 1 || mapping.Wire != 2) continue;
                var items = Fields(bytes, mapping.Start, mapping.End).ToList();
                ulong flags = items.FirstOrDefault(f => f.Number == 3).Value;
                if ((flags & (DirectoryFlag | InstallScriptFlag)) != 0) continue;
                var name = items.FirstOrDefault(f => f.Number == 1 && f.Wire == 2);
                string rel = NormalizePath(Utf8.GetString(bytes, name.Start, name.End - name.Start));
                // Some serializers explicitly emit the empty proto string.
                // A nonempty target or a symlink flag is still forbidden.
                if ((flags & SymlinkFlag) != 0 || items.Any(f => f.Number == 7 && (f.Wire != 2 || f.Start != f.End)))
                    throw new InvalidDataException("Unexpected Steam depot file metadata: " + rel);
                yield return rel;
            }
        }

        static InvalidDataException BadDepot(string file)
        {
            return new InvalidDataException("Unsupported or damaged Steam depot metadata: " + Path.GetFileName(file));
        }

        struct ProtoField
        {
            public int Number, Wire, Start, End;
            public ulong Value;
        }

        static IEnumerable<ProtoField> Fields(byte[] data, int at, int end)
        {
            while (at < end)
            {
                ulong tag = Varint(data, ref at, end);
                var field = new ProtoField { Number = (int)(tag >> 3), Wire = (int)(tag & 7) };
                if (field.Number <= 0) throw new InvalidDataException("Invalid Steam depot field.");
                if (field.Wire == 0)
                {
                    field.Value = Varint(data, ref at, end);
                }
                else
                {
                    ulong length;
                    switch (field.Wire)
                    {
                        case 1: length = 8; break;
                        case 2: length = Varint(data, ref at, end); break;
                        case 5: length = 4; break;
                        default: throw new InvalidDataException("Invalid Steam depot field type.");
                    }
                    if (length > (ulong)(end - at)) throw new InvalidDataException("Truncated Steam depot field.");
                    field.Start = at;
                    at += (int)length;
                    field.End = at;
                }
                yield return field;
            }
        }

        static ulong Varint(byte[] data, ref int at, int end)
        {
            ulong result = 0;
            for (int shift = 0; at < end && shift < 64; shift += 7)
            {
                byte next = data[at++];
                if (shift == 63 && next > 1) break;
                result |= (ulong)(next & 127) << shift;
                if ((next & 128) == 0) return result;
            }
            throw new InvalidDataException("Truncated Steam depot value.");
        }

        static string NormalizePath(string path)
        {
            string rel = path.Replace('/', '\\');
            foreach (string part in rel.Split('\\'))
                if (part.Length == 0 || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal) ||
                    DeviceName.IsMatch(part))
                    throw new InvalidDataException("Unsafe path in Steam depot metadata: " + path);
            return rel;
        }

        static string CanonicalRoot(string path)
        {
            string full = Path.GetFullPath(path);
            return full.Length == Path.GetPathRoot(full).Length ? full : full.TrimEnd('\\', '/');
        }

        static bool IsInside(string path, string root)
        {
            return path.StartsWith(root.TrimEnd('\\', '/') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        // Proton exposes Linux mounts (including /home and secondary disks) as
        // reparse points. Start validation at the resolved Steam library's
        // steamapps directory. Still inspect that directory and every child.
        internal static string SteamBoundary(string source, bool wine)
        {
            if (!wine || !source.StartsWith(@"Z:\", StringComparison.OrdinalIgnoreCase)) return null;
            string common = Path.GetDirectoryName(source);
            if (!Names.Equals(Path.GetFileName(common), "common")) return null;
            string apps = Path.GetDirectoryName(common);
            return Names.Equals(Path.GetFileName(apps), "steamapps") ? apps : null;
        }

        internal static void CheckDirectory(string path, bool create, string boundary,
            Func<string, FileAttributes> attributesOf = null)
        {
            if (!Names.Equals(path, boundary))
            {
                string parent = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(parent)) CheckDirectory(parent, create, boundary, attributesOf);
                else if (boundary != null) throw new IOException("Path outside the Steam library: " + path);
            }
            else create = false;
            try
            {
                FileAttributes attributes = attributesOf == null ? File.GetAttributes(path) : attributesOf(path);
                if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Expected an ordinary directory: " + path);
            }
            catch (FileNotFoundException) when (create) { Directory.CreateDirectory(path); }
            catch (DirectoryNotFoundException) when (create) { Directory.CreateDirectory(path); }
        }

        static bool CheckFile(string path)
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("Expected an ordinary file: " + path);
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        internal static int TryLink(string temp, string from)
        {
            if (CreateHardLink(temp, from, IntPtr.Zero)) return 0;
            int error = Marshal.GetLastWin32Error();
            return error == 0 ? -1 : error;
        }

        static void DeleteTemp(string temp)
        {
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static void CommitFile(string temp, string to)
        {
            try
            {
                // Swap the game entry without writing into its existing link.
                const uint replaceAndWriteThrough = 1 | 8;
                if (!MoveFileEx(temp, to, replaceAndWriteThrough))
                    throw new IOException("Could not replace " + to + " (Windows error " +
                        Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ").");
            }
            finally { DeleteTemp(temp); }
        }

        internal static bool SameFile(string a, string b)
        {
            return Identity(a).Matches(Identity(b));
        }

        static FileIdentity Identity(string path)
        {
            const uint openReparsePoint = 0x00200000;
            using (var file = CreateFile(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
                FileMode.Open, openReparsePoint, IntPtr.Zero))
            {
                FileIdentity identity;
                if (file.IsInvalid || !GetFileInformationByHandle(file, out identity))
                    throw new IOException("Could not check the Windows file ID for " + path + ".");
                if ((identity.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    throw new IOException("Expected an ordinary file: " + path);
                return identity;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct FileIdentity
        {
            public FileAttributes Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;

            public string Stamp => string.Format(CultureInfo.InvariantCulture, "{0:X8}{1:X8}{2:X8}{3:X8}{4:X8}{5:X8}{6:X8}",
                Volume, IndexHigh, IndexLow, SizeHigh, SizeLow, Written.dwHighDateTime, Written.dwLowDateTime);

            public bool Matches(FileIdentity other)
            {
                return Volume == other.Volume && IndexHigh == other.IndexHigh && IndexLow == other.IndexLow;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr GetModuleHandle(string module);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, IntPtr security,
            FileMode mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool CreateHardLink(string link, string existing, IntPtr security);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool MoveFileEx(string existing, string replacement, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileIdentity identity);
    }
}
