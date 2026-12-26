using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace FO4Relay
{
    // Only the isolated game receives these links. Releasing the profile or
    // starting after a crash removes a link only if both Windows file IDs match.
    sealed class GraphicsAssets : IDisposable
    {
        internal sealed class LinkFailure : IOException
        {
            internal LinkFailure(string path, int error)
                : base("Could not load graphics asset " + path + " (error " + error + "). Choose Vanilla in Files > Graphics.") {}
        }

        readonly List<KeyValuePair<string, string>> linked = new List<KeyValuePair<string, string>>();
        readonly string game;

        GraphicsAssets(string gamePath) { game = gamePath; }

        static IEnumerable<KeyValuePair<string, string>> Entries(string game, GraphicsMode mode, bool build)
        {
            if (mode == GraphicsMode.Performance)
            {
                foreach (var entry in PerformanceTextures.Entries(game, build)) yield return entry;
                yield break;
            }
            string data = Path.Combine(game, "Data");
            string folder = Path.Combine(data, "GlowGraphics", mode.ToString());
            CleanGame.CheckPath(game, folder);
            if (!Directory.Exists(folder)) yield break;
            var todo = new Stack<string>();
            todo.Push(folder);
            while (todo.Count != 0)
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(todo.Pop()))
                {
                    var attr = File.GetAttributes(path);
                    if ((attr & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Unexpected link in graphics pack " + path);
                    if ((attr & FileAttributes.Directory) != 0) { todo.Push(path); continue; }
                    var relative = path.Substring(folder.Length + 1);
                    // Recovery runs before the update manifest is loaded. Let the managed
                    // audit validate interrupted downloads. Never mount a partial file.
                    if (!build && relative.EndsWith(CleanGame.DownloadSuffix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    bool texture = relative.StartsWith(@"Textures\", StringComparison.OrdinalIgnoreCase)
                        && relative.EndsWith(".dds", StringComparison.OrdinalIgnoreCase);
                    if (!texture && !relative.Equals(@"Meshes\Sky\Stars.nif", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Unsupported graphics asset " + relative);
                    yield return new KeyValuePair<string, string>(path, Path.Combine(data, relative));
                }
            }
        }

        static void Remove(string root, KeyValuePair<string, string> pair)
        {
            CleanGame.CheckPath(root, pair.Key);
            CleanGame.CheckPath(root, pair.Value);
            if (File.Exists(pair.Key) && File.Exists(pair.Value) && CleanSteamFiles.SameFile(pair.Key, pair.Value))
                File.Delete(pair.Value);
        }

        public static void Recover(string game)
        {
            foreach (var mode in new[] {GraphicsMode.High, GraphicsMode.Performance})
                foreach (var pair in Entries(game, mode, false)) Remove(game, pair);
        }

        public static GraphicsAssets Mount(string game, GraphicsMode mode)
        {
            var assets = new GraphicsAssets(game);
            if (mode != GraphicsMode.High && mode != GraphicsMode.Performance) return assets;
            try
            {
                foreach (var pair in Entries(game, mode, true))
                {
                    CleanGame.CheckPath(game, pair.Value);
                    Directory.CreateDirectory(Path.GetDirectoryName(pair.Value));
                    // CREATE_NEW semantics. Never replace an existing game asset.
                    if (!CleanSteamFiles.CreateHardLink(pair.Value, pair.Key, IntPtr.Zero))
                        throw new LinkFailure(pair.Value, Marshal.GetLastWin32Error());
                    assets.linked.Add(pair);
                }
                return assets;
            }
            catch { assets.Dispose(); throw; }
        }

        public void Dispose()
        {
            foreach (var pair in linked) Remove(game, pair);
            linked.Clear();
        }
    }
}
