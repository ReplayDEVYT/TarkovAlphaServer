using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Controllers;
using Debug = ServerLib.Utilities.Debug;

namespace ServerLib.Modding
{
    /// <summary>
    /// Modding API v2 (2026-12-06): the game data as the server serves it = Files/ plus the enabled mods' data/ folders
    /// (Mods/&lt;guid&gt;/data/, same layout as Files/) plus what server mods register in code (Mods/_generated/&lt;guid&gt;/data/).
    /// Every reader of game data goes through here instead of File.ReadAllText("Files/...").
    ///
    /// Two kinds of files:
    ///   - merged (items, globals, locations, handbook, characteristics, locales, skill configs, loot tables, bot
    ///     loadouts): a mod's copy is a patch, deep-merged in load order. Objects merge by key; arrays of objects that
    ///     carry "_id" or "id" merge by that id; other arrays are appended (primitives: added when missing). An object
    ///     with "$replace": true replaces what it lands on; "$delete": true removes it. Files stored wrapped
    ///     ({err, errmsg, data}) may be patched wrapped or bare.
    ///   - whole files (everything else: traders/, assort/, quests/, loot/&lt;map&gt;.json, res/ images, bot/ files):
    ///     a mod adds new files or replaces one with the same path (the last mod in load order wins, logged).
    /// Results are cached per file against a stamp of every copy's size and write time, so editing any of them (or a
    /// mod being enabled) is picked up on the next read.
    /// </summary>
    public static class GameFiles
    {
        public const string BaseFolder = "Files";

        public const string GeneratedFolder = "_generated";

        static readonly string[] MergedPatterns =
        {
            "static/items.json", "static/globals.json", "static/locations.json", "static/handbook.json",
            "static/characteristics.json", "locales/languages.json", "locales/*/global.json", "locales/*/menu.json",
            "locales/*/quests.json", "locales/*/skills.json", "configs/skill_trading.json", "configs/skill_presets.json",
            "configs/skill_definitions.json",
            "loot/tables.json", "bot/loadouts.json"
        };

        static readonly object Gate = new();
        static readonly Dictionary<string, (string Stamp, string Text)> MergedCache = new(StringComparer.OrdinalIgnoreCase);
        static List<(string Guid, string Dir)>? sources;
        static DateTime sourcesAt;
        static readonly HashSet<string> Warned = new();

        /// <summary>Forget the list of mod data folders (mods enabled / installed / removed).</summary>
        public static void Refresh()
        {
            lock (Gate)
            {
                sources = null;
                MergedCache.Clear();
            }
        }

        /// <summary>The overlay folders in load order: enabled mods' data/, then Mods/_generated/&lt;guid&gt;/data/ of
        /// loaded server mods. Re-listed every 5 s at most.</summary>
        public static List<(string Guid, string Dir)> Sources()
        {
            lock (Gate)
            {
                if (sources != null && (DateTime.UtcNow - sourcesAt).TotalSeconds < 5) return sources;
                var list = new List<(string, string)>();
                try { list.AddRange(ModController.ContentDataDirs()); }
                catch (Exception ex) { WarnOnce("sources", "Mod data folders could not be listed: " + ex.Message); }
                try
                {
                    string generated = Path.Combine(ModController.Root, GeneratedFolder);
                    if (Directory.Exists(generated))
                    {
                        var enabled = new HashSet<string>(list.Select(s => s.Item1), StringComparer.OrdinalIgnoreCase);
                        foreach (string dir in Directory.GetDirectories(generated).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                        {
                            string guid = Path.GetFileName(dir);
                            string data = Path.Combine(dir, "data");
                            if (Directory.Exists(data) && ServerModLoader.IsLoaded(guid)) list.Add((guid + " (code)", data));
                        }
                    }
                }
                catch (Exception) { }
                sources = list;
                sourcesAt = DateTime.UtcNow;
                return sources;
            }
        }

        static string Normalize(string relative) => relative.Replace('\\', '/').TrimStart('/');

        static bool Safe(string relative) => !relative.Contains("..") && !Path.IsPathRooted(relative);

        public static bool IsMerged(string relative)
        {
            relative = Normalize(relative);
            foreach (string pattern in MergedPatterns)
            {
                if (pattern.Contains('*'))
                {
                    int star = pattern.IndexOf('*');
                    string head = pattern.Substring(0, star), tail = pattern.Substring(star + 1);
                    if (relative.StartsWith(head, StringComparison.OrdinalIgnoreCase) && relative.EndsWith(tail, StringComparison.OrdinalIgnoreCase)
                        && relative.Length > head.Length + tail.Length && !relative.Substring(head.Length, relative.Length - head.Length - tail.Length).Contains('/'))
                        return true;
                }
                else if (string.Equals(pattern, relative, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>Every physical copy of a file: Files/ first, then the mods' in load order.</summary>
        public static List<(string Source, string Path)> Copies(string relative)
        {
            relative = Normalize(relative);
            var result = new List<(string, string)>();
            if (!Safe(relative)) return result;
            string basePath = Path.Combine(BaseFolder, relative);
            if (File.Exists(basePath)) result.Add(("Files", basePath));
            foreach (var (guid, dir) in Sources())
            {
                string p = Path.Combine(dir, relative);
                if (File.Exists(p)) result.Add((guid, p));
            }
            return result;
        }

        /// <summary>The file a whole-file read uses: the last mod copy, else Files/. Null when there is none.</summary>
        public static string? PathOf(string relative)
        {
            var copies = Copies(relative);
            if (copies.Count == 0) return null;
            if (copies.Count > 1 && !IsMerged(relative))
                WarnOnce("replace:" + relative + copies[^1].Source, $"{Normalize(relative)}: {copies[^1].Source} replaces " + string.Join(", ", copies.Take(copies.Count - 1).Select(c => c.Source)));
            return copies[^1].Path;
        }

        public static bool Exists(string relative) => Copies(relative).Count > 0;

        /// <summary>A stamp of every copy (size and write time): changes when any of them changes.</summary>
        public static string Stamp(string relative)
        {
            var parts = new List<string>();
            foreach (var (source, path) in Copies(relative))
            {
                try
                {
                    var info = new FileInfo(path);
                    parts.Add(source + ":" + info.Length + ":" + info.LastWriteTimeUtc.Ticks);
                }
                catch (Exception) { parts.Add(source + ":?"); }
            }
            return string.Join("|", parts);
        }

        /// <summary>The file's text as served: merged for merged files, else the winning copy. Null when missing.</summary>
        public static string? Text(string relative)
        {
            relative = Normalize(relative);
            if (!IsMerged(relative))
            {
                string? path = PathOf(relative);
                return path == null ? null : File.ReadAllText(path);
            }
            var copies = Copies(relative);
            if (copies.Count == 0) return null;
            if (copies.Count == 1) return File.ReadAllText(copies[0].Path);
            string stamp = Stamp(relative);
            lock (Gate)
            {
                if (MergedCache.TryGetValue(relative, out var cached) && cached.Stamp == stamp) return cached.Text;
            }
            string text = Merge(relative, copies);
            lock (Gate) MergedCache[relative] = (stamp, text);
            return text;
        }

        /// <summary>The merged file parsed (a fresh copy each call: callers may change it).</summary>
        public static JToken? Json(string relative)
        {
            string? text = Text(relative);
            return text == null ? null : JToken.Parse(text);
        }

        /// <summary>The files of a folder (Files/ and mods), one per relative name (a mod copy replaces the base one),
        /// as physical paths, sorted by name.</summary>
        public static List<string> Files(string relativeFolder, string pattern = "*.json")
        {
            relativeFolder = Normalize(relativeFolder);
            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!Safe(relativeFolder)) return new List<string>();
            void Add(string root)
            {
                string folder = Path.Combine(root, relativeFolder);
                if (!Directory.Exists(folder)) return;
                foreach (string file in Directory.GetFiles(folder, pattern))
                    byName[Path.GetFileName(file)] = file;
            }
            Add(BaseFolder);
            foreach (var (_, dir) in Sources()) Add(dir);
            return byName.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => p.Value).ToList();
        }

        // ------------------------------------------------------------------ merging

        static string Merge(string relative, List<(string Source, string Path)> copies)
        {
            JToken? result = null;
            bool wrapped = false;
            foreach (var (source, path) in copies)
            {
                JToken token;
                try { token = JToken.Parse(File.ReadAllText(path)); }
                catch (Exception ex)
                {
                    WarnOnce("parse:" + path + ex.Message, $"{relative} from {source} is not valid JSON ({ex.Message}); left out.");
                    continue;
                }
                if (result == null)
                {
                    result = token;
                    wrapped = IsWrapped(token);
                    continue;
                }
                // a patch may come wrapped or bare, whatever the base is
                JToken patch = IsWrapped(token) ? token["data"]! : token;
                if (wrapped)
                {
                    var data = result["data"];
                    result["data"] = data == null ? patch.DeepClone() : MergeInto(data, patch, relative, source);
                }
                else
                    result = MergeInto(result, patch, relative, source);
            }
            return result == null ? "" : result.ToString(Formatting.None);
        }

        static bool IsWrapped(JToken token) => token is JObject o && o["data"] != null && o.ContainsKey("err");

        /// <summary>Deep merge of a patch into a target (returns the result; the target may be changed).</summary>
        public static JToken MergeInto(JToken target, JToken patch, string relative = "", string source = "")
        {
            if (patch is JObject po)
            {
                if (po["$replace"]?.Type == JTokenType.Boolean && (bool)po["$replace"]!)
                {
                    var copy = (JObject)po.DeepClone();
                    copy.Remove("$replace");
                    return copy;
                }
                if (target is not JObject to) return po.DeepClone();
                foreach (var prop in po.Properties())
                {
                    if (prop.Value is JObject del && del["$delete"]?.Type == JTokenType.Boolean && (bool)del["$delete"]!)
                    {
                        to.Remove(prop.Name);
                        continue;
                    }
                    var existing = to[prop.Name];
                    to[prop.Name] = existing == null ? prop.Value.DeepClone() : MergeInto(existing, prop.Value, relative, source);
                }
                return to;
            }
            if (patch is JArray pa && target is JArray ta)
            {
                foreach (var item in pa)
                {
                    string? id = Id(item);
                    if (id != null)
                    {
                        JToken? match = ta.FirstOrDefault(t => Id(t) == id);
                        if (match != null)
                        {
                            if (item is JObject io && io["$delete"]?.Type == JTokenType.Boolean && (bool)io["$delete"]!)
                                match.Remove();
                            else
                                match.Replace(MergeInto(match, item, relative, source));
                            continue;
                        }
                        ta.Add(item.DeepClone());
                    }
                    else if (item is JValue v)
                    {
                        if (!ta.Any(t => JToken.DeepEquals(t, v))) ta.Add(v.DeepClone());
                    }
                    else ta.Add(item.DeepClone());
                }
                return ta;
            }
            return patch.DeepClone();
        }

        /// <summary>The id an array element merges by: "_id", "id" or "Id" (the client's JsonUtility skill definitions).</summary>
        static string? Id(JToken token) => token is JObject o ? (o["_id"] ?? o["id"] ?? o["Id"])?.ToString() : null;

        static void WarnOnce(string key, string text)
        {
            lock (Warned)
            {
                if (!Warned.Add(key)) return;
            }
            Debug.PrintWarn(text, "MODS");
        }
    }
}
