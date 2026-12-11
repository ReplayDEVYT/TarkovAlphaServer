using Newtonsoft.Json.Linq;
using ServerLib.Utilities;

namespace ServerLib.Controllers
{
    /// <summary>
    /// 0.5.0 (2026-12-01): the trader list is made from the trader files (Files/traders/*.json, wrapped {err, data} or
    /// bare); Files/static/traderList.json is gone. A trader is
    ///   - listed (getTradersList, restock notices) when its file says "display": true and its _id is an ObjectId
    ///     (24 hex digits; PresetTrader/SecretTrader/everythingTrader are not);
    ///   - known (gets a TraderStandings entry in every profile) when it is listed or has a "listOrder" (the old list
    ///     had the two everything traders hidden with "display": false; they keep their standings).
    /// Listed traders are sorted by the optional "listOrder" (missing = after the others, then by id). Files are read
    /// once and re-read when a file's write time or the folder's file set changes (the editor tools write them while the
    /// server runs).
    /// </summary>
    public static class TraderRegistry
    {
        const string Folder = "Files/traders";

        sealed class Entry
        {
            public string Id = "";
            public JObject Data = new();
            public DateTime Written;
        }

        static readonly object Gate = new();
        static Dictionary<string, Entry> byFile = new(StringComparer.OrdinalIgnoreCase);

        public static bool IsObjectId(string? id) =>
            id != null && id.Length == 24 && id.All(Uri.IsHexDigit);

        static bool Flag(JObject t, string key, bool fallback)
        {
            var v = t[key];
            if (v == null || v.Type == JTokenType.Null) return fallback;
            if (v.Type == JTokenType.Boolean) return v.Value<bool>();
            if (v.Type == JTokenType.Integer) return v.Value<long>() != 0;
            return string.Equals(v.ToString(), "true", StringComparison.OrdinalIgnoreCase);
        }

        static int? Order(JObject t)
        {
            var v = t["listOrder"];
            if (v == null || (v.Type != JTokenType.Integer && v.Type != JTokenType.Float)) return null;
            return (int)v.Value<double>();
        }

        /// <summary>The cached trader files (re-read when changed).</summary>
        static List<Entry> Load()
        {
            lock (Gate)
            {
                // 2026-12-06: Files/traders + mods' traders (GameFiles)
                var files = Modding.GameFiles.Files("traders");
                var next = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in files)
                {
                    DateTime written;
                    try { written = File.GetLastWriteTimeUtc(file); }
                    catch { continue; }
                    if (byFile.TryGetValue(file, out var old) && old.Written == written)
                    {
                        next[file] = old;
                        continue;
                    }
                    try
                    {
                        var root = JToken.Parse(File.ReadAllText(file));
                        var data = (root is JObject o && o["data"] is JObject d ? d : root) as JObject;
                        string? id = data?["_id"]?.ToString();
                        if (data == null || string.IsNullOrEmpty(id)) continue;
                        next[file] = new Entry { Id = id, Data = data, Written = written };
                    }
                    catch (Exception ex)
                    {
                        Debug.PrintError($"Trader file {file}: {ex.Message}", "TRADERS");
                        if (old != null) next[file] = old;
                    }
                }
                byFile = next;
                return byFile.Values.ToList();
            }
        }

        static IEnumerable<Entry> Sorted(IEnumerable<Entry> entries) =>
            entries.OrderBy(e => Order(e.Data) ?? int.MaxValue).ThenBy(e => e.Id, StringComparer.Ordinal);

        static bool Listed(Entry e) => IsObjectId(e.Id) && Flag(e.Data, "display", true);

        /// <summary>Copies of the listed traders' data, in list order (callers may change them).</summary>
        public static List<JObject> ListedTraders() =>
            Sorted(Load().Where(Listed)).Select(e => (JObject)e.Data.DeepClone()).ToList();

        /// <summary>Copies of the traders that get standings: listed, or with a listOrder (hidden but known).</summary>
        public static List<JObject> KnownTraders() =>
            Sorted(Load().Where(e => IsObjectId(e.Id) && (Listed(e) || Order(e.Data) != null))).Select(e => (JObject)e.Data.DeepClone()).ToList();

        /// <summary>Copy of one trader's data, or null.</summary>
        public static JObject? Get(string traderId)
        {
            var e = Load().FirstOrDefault(x => x.Id == traderId);
            return e == null ? null : (JObject)e.Data.DeepClone();
        }

        /// <summary>Listed (display true, ObjectId) and working.</summary>
        public static bool Visible(string traderId)
        {
            var e = Load().FirstOrDefault(x => x.Id == traderId);
            return e != null && Listed(e) && Flag(e.Data, "working", true);
        }

        /// <summary>The trader's nickname as stored in its file (locale names are the client's).</summary>
        public static string Nickname(string traderId)
        {
            var e = Load().FirstOrDefault(x => x.Id == traderId);
            return e?.Data["nickname"]?.ToString() ?? traderId;
        }
    }
}
