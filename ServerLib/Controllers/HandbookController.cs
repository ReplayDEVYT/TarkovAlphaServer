using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Utilities;

namespace ServerLib.Controllers
{
    /// <summary>
    /// 0.5.0 (2026-12-01): the handbook's data (POST /client/handbook, Web/ClientHandbook.cs).
    /// Files/static/handbook.json (edited with the Unity editor's Reconstruction > Handbook Editor):
    ///   items.auto     true: the items players can obtain are collected from the server's data (below);
    ///   items.include  item or category template ids always shown;
    ///   items.exclude  item or category template ids never shown;
    ///   categories     "Places" / "Companies" / "Individuals" / "Events" / "Character" / "Diaries" -> entries
    ///                  {id, group, title, subtitle, text, item, ru: {title, subtitle, text}}.
    /// Obtainable items: what the listed traders sell (assort _tpl, weapon parts included), the loot tables (ids may be
    /// categories: the client expands them over the item tree), the maps' fixed loot (template), bot loadouts (tpl,
    /// magazine), quest rewards (_tpl) and the starting kits (characters/*.json _tpl). The client keeps an item when its
    /// template or one of its parent categories is listed and none is excluded.
    /// The answer is built at most once a minute (data edits show up without a restart).
    /// </summary>
    public static class HandbookController
    {
        static readonly object Gate = new();
        static string? cached;
        static DateTime cachedAt;

        public static string DataPath => Path.Combine("Files", "static", "handbook.json");

        public static string Get()
        {
            lock (Gate)
            {
                if (cached != null && (DateTime.UtcNow - cachedAt).TotalSeconds < 60) return cached;
                try
                {
                    cached = Build();
                }
                catch (Exception ex)
                {
                    Debug.PrintError("Handbook data: " + ex.Message, "HANDBOOK");
                    cached ??= "{\"items\":[],\"exclude\":[],\"categories\":{}}";
                }
                cachedAt = DateTime.UtcNow;
                return cached;
            }
        }

        static string Build()
        {
            JObject data = new();
            string? text = Modding.GameFiles.Text("static/handbook.json"); // 2026-12-06: + mods' entries
            if (text != null)
            {
                var root = JToken.Parse(text);
                // the old stub was {err, errmsg, data: {...}}
                data = (root is JObject o && o["data"] is JObject d ? d : root) as JObject ?? new JObject();
            }
            var items = data["items"] as JObject ?? new JObject();
            bool auto = items["auto"]?.Type == JTokenType.Boolean ? items["auto"]!.Value<bool>() : true;
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (auto) CollectObtainable(set);
            foreach (var t in items["include"] as JArray ?? new JArray()) set.Add(t.ToString());
            var exclude = new HashSet<string>((items["exclude"] as JArray ?? new JArray()).Select(t => t.ToString()), StringComparer.Ordinal);
            var answer = new JObject
            {
                ["items"] = new JArray(set.Where(id => id.Length > 0 && !exclude.Contains(id)).OrderBy(x => x, StringComparer.Ordinal)),
                ["exclude"] = new JArray(exclude.OrderBy(x => x, StringComparer.Ordinal)),
                ["categories"] = data["categories"] as JObject ?? new JObject()
            };
            return answer.ToString(Formatting.None);
        }

        static void CollectObtainable(HashSet<string> set)
        {
            foreach (var trader in TraderRegistry.ListedTraders())
            {
                string id = trader["_id"]?.ToString() ?? "";
                string? assort = id.Length > 0 ? Modding.GameFiles.PathOf("assort/" + id + ".json") : null;
                if (assort != null) Walk(assort, set, "_tpl");
            }
            // 2026-12-06: Files/ + mods (GameFiles)
            foreach (var file in Modding.GameFiles.Files("loot"))
            {
                if (Path.GetFileName(file).Equals("tables.json", StringComparison.OrdinalIgnoreCase)) continue;
                Walk(file, set, "template", "_tpl");
            }
            WalkText(Modding.GameFiles.Text("loot/tables.json"), "loot/tables.json", set, "id");
            WalkText(Modding.GameFiles.Text("bot/loadouts.json"), "bot/loadouts.json", set, "tpl", "magazine", "magazineId");
            foreach (var folder in new[] { "quests", "characters" })
                foreach (var file in Modding.GameFiles.Files(folder)) Walk(file, set, "_tpl");
        }

        static void WalkText(string? text, string name, HashSet<string> set, params string[] keys)
        {
            if (text == null) return;
            try
            {
                if (JToken.Parse(text) is not JContainer token) return;
                foreach (var property in token.Descendants().OfType<JProperty>())
                    if (property.Value.Type == JTokenType.String && Array.IndexOf(keys, property.Name) >= 0)
                        set.Add((string)property.Value!);
            }
            catch (Exception ex)
            {
                Debug.PrintWarn($"Handbook: {name} unreadable: {ex.Message}", "HANDBOOK");
            }
        }

        /// <summary>Adds the string values of the named properties anywhere in the file.</summary>
        static void Walk(string path, HashSet<string> set, params string[] keys)
        {
            if (!File.Exists(path)) return;
            try
            {
                if (JToken.Parse(File.ReadAllText(path)) is not JContainer token) return;
                foreach (var property in token.Descendants().OfType<JProperty>())
                    if (property.Value.Type == JTokenType.String && Array.IndexOf(keys, property.Name) >= 0)
                        set.Add((string)property.Value!);
            }
            catch (Exception ex)
            {
                Debug.PrintWarn($"Handbook: {path} unreadable: {ex.Message}", "HANDBOOK");
            }
        }
    }
}
