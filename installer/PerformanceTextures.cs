using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace FO4Relay
{
    // Read pre-compressed lower mip levels from the player's own Steam archives.
    // Unsupported builds can still use the performance INI settings.
    static class PerformanceTextures
    {
        static readonly Regex Scenery = new Regex(
            @"^textures/(landscape|architecture|interiors|vehicles|setdressing)/[a-z0-9_ /-]+\.dds\z");
        static readonly Regex Digest = new Regex(@"^[0-9a-f]{64}\z");

        internal static IEnumerable<KeyValuePair<string,string>> Entries(string game, bool build)
        {
            string data = Path.Combine(game, "Data"), folder = Path.Combine(data, "GlowGraphics");
            string index = Path.Combine(folder, "Performance.idx"), cache = Path.Combine(folder, "Cache");
            CleanGame.CheckPath(game, index);
            if (!File.Exists(index)) yield break;
            CleanGame.CheckPath(game, cache);
            if (!build && !Directory.Exists(cache)) yield break;
            if (new FileInfo(index).Length > 1024 * 1024) throw new InvalidDataException("Invalid texture index");
            var archives = new Dictionary<int, FileStream>();
            try
            {
                foreach (string row in File.ReadLines(index))
                {
                    string[] f = row.Split('|');
                    if (f.Length < 9 || f.Length > 24 || !Scenery.IsMatch(f[0]) || !Digest.IsMatch(f[7]))
                        throw new InvalidDataException("Invalid scenery entry");
                    string target = Path.Combine(data, f[0].Replace('/', '\\'));
                    string source = Path.Combine(cache, f[7] + ".dds");
                    if (!build && !File.Exists(target)) continue;
                    CleanGame.CheckPath(game, source);
                    if (build)
                    {
                        int n = int.Parse(f[1]);
                        if (n < 1 || n > 9) throw new InvalidDataException("Invalid texture archive");
                        FileStream stream;
                        if (!archives.TryGetValue(n, out stream))
                        {
                            string path = Path.Combine(data, "Fallout4 - Textures" + n + ".ba2");
                            CleanGame.CheckPath(game, path);
                            if (!File.Exists(path)) continue;
                            archives[n] = stream = File.OpenRead(path);
                        }
                        if (stream.Length != long.Parse(f[2])) continue;
                        if (!File.Exists(source))
                        {
                            try
                            {
                                if (!Extract(stream, f, source)) continue;
                            }
                            catch (InvalidDataException) { continue; }
                            catch (IOException ex) when ((ex.HResult & 0xffff) == 112) { yield break; }
                        }
                    }
                    if (File.Exists(source)) yield return new KeyValuePair<string,string>(source, target);
                }
            }
            finally { foreach (var f in archives.Values) f.Dispose(); }
        }

        static bool Extract(FileStream archive, string[] f, string target)
        {
            int w = int.Parse(f[3]), h = int.Parse(f[4]), levels = int.Parse(f[5]), format = int.Parse(f[6]);
            if (w < 1 || w > 1024 || h < 1 || h > 1024 || levels < 1 || levels > 11 ||
                (format != 71 && format != 77 && format != 83)) return false;
            int block = format == 71 ? 8 : 16, size = 0;
            for (int i = 0; i < levels; ++i)
                size += Math.Max(1, ((w >> i) + 3) / 4) * Math.Max(1, ((h >> i) + 3) / 4) * block;
            byte[] pixels = new byte[size];
            int pos = 0;
            for (int i = 8; i < f.Length; ++i)
            {
                string[] entry = f[i].Split(',');
                if (entry.Length != 4) return false;
                long off = long.Parse(entry[0]);
                int packed = int.Parse(entry[1]), raw = int.Parse(entry[2]), skip = int.Parse(entry[3]);
                if (off < 24 || packed < 0 || packed > 32 << 20 || raw <= 0 || raw > 32 << 20 ||
                    skip < 0 || skip >= raw || raw - skip > size - pos) return false;
                archive.Position = off;
                if (packed == 0)
                {
                    archive.Position += skip;
                    if (!Read(archive, pixels, pos, raw - skip)) return false;
                }
                else
                {
                    byte[] data = new byte[packed];
                    if (packed < 6 || !Read(archive, data, 0, packed) || data[0] != 0x78) return false;
                    using (var part = new MemoryStream(data, 2, packed - 6))
                    using (var decoded = new DeflateStream(part, CompressionMode.Decompress))
                    {
                        if (skip != 0 && !Read(decoded, new byte[skip], 0, skip)) return false;
                        if (!Read(decoded, pixels, pos, raw - skip)) return false;
                    }
                }
                pos += raw - skip;
            }
            if (pos != size) return false;
            using (var hash = SHA256.Create())
                if (BitConverter.ToString(hash.ComputeHash(pixels)).Replace("-", "").ToLowerInvariant() != f[7]) return false;

            Directory.CreateDirectory(Path.GetDirectoryName(target));
            string tmp = target + ".tmp";
            if (File.Exists(tmp)) return false;
            using (var output = new BinaryWriter(new FileStream(tmp, FileMode.CreateNew, FileAccess.Write)))
            {
                output.Write(0x20534444); output.Write(124); output.Write(0xA1007);
                output.Write(h); output.Write(w); output.Write(((w+3)/4)*((h+3)/4)*block);
                output.Write(0); output.Write(levels); output.Write(new byte[44]);
                output.Write(32); output.Write(4);
                output.Write(format == 71 ? 0x31545844 : format == 77 ? 0x35545844 : 0x32495441);
                output.Write(new byte[20]); output.Write(levels > 1 ? 0x401008 : 0x1000);
                output.Write(new byte[16]); output.Write(pixels);
            }
            File.Move(tmp, target);
            return true;
        }

        static bool Read(Stream stream, byte[] data, int pos, int count)
        {
            while (count > 0)
            {
                int n = stream.Read(data, pos, count);
                if (n <= 0) return false;
                pos += n;
                count -= n;
            }
            return true;
        }
    }
}
