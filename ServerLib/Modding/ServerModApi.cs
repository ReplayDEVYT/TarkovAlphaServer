using NetCoreServer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Controllers;
using ServerLib.Json.Enums;
using ServerLib.Utilities;
using ServerLib.Utilities.Helpers;
using ServerLib.Web;
using static ServerLib.Web.HTTPServer;
using Debug = ServerLib.Utilities.Debug;

namespace ServerLib.Modding
{
    /// <summary>
    /// Modding API v2 (2026-12-06): a server mod. Put a public class implementing this (or deriving from ServerMod) in a
    /// DLL in Mods/&lt;guid&gt;/server/. The server makes one instance per class and calls, in the mods' load order
    /// (mod.json "dependencies", then "loadOrder", then guid):
    ///   OnContent - before the game data is loaded and before the server takes requests: add or patch game data
    ///               (items, locales, traders, quests, locations...) through the context;
    ///   OnStart   - when the server is up: routes, response filters, events, commands;
    ///   OnStop    - when the server stops or reloads (!reload).
    /// The older IPlugin (HttpRequest only) still loads; a class implementing both is treated as an IServerMod.
    /// </summary>
    public interface IServerMod
    {
        void OnContent(ContentContext content);

        void OnStart(ServerApi api);

        void OnStop();
    }

    /// <summary>IServerMod with empty defaults: override what you need.</summary>
    public abstract class ServerMod : IServerMod
    {
        public virtual void OnContent(ContentContext content) { }

        public virtual void OnStart(ServerApi api) { }

        public virtual void OnStop() { }
    }

    /// <summary>
    /// What a server mod adds to the game data in OnContent. Everything lands in Mods/_generated/&lt;guid&gt;/data/
    /// (rewritten at every server start), which GameFiles overlays like the mod's own data/ folder - so the same merge
    /// rules apply (see GameFiles): Patch deep-merges into merged files, AddFile adds or replaces whole files.
    /// </summary>
    public sealed class ContentContext
    {
        public string Guid { get; }

        /// <summary>The mod's folder (Mods/&lt;guid&gt;/).</summary>
        public string ModFolder { get; }

        /// <summary>Where this context writes (Mods/_generated/&lt;guid&gt;/data/).</summary>
        public string GeneratedData { get; }

        internal ContentContext(string guid, string modFolder, string generatedData)
        {
            Guid = guid;
            ModFolder = modFolder;
            GeneratedData = generatedData;
        }

        /// <summary>The game data as it is now (Files/ + mods loaded before this one), parsed: a fresh copy.</summary>
        public JToken? Read(string relative) => GameFiles.Json(relative);

        /// <summary>Deep-merges a patch into a merged file (static/items.json, locales/en/global.json, ...): the
        /// patches of this mod accumulate. For whole files use AddFile.</summary>
        public void Patch(string relative, JToken patch)
        {
            if (!GameFiles.IsMerged(relative))
                throw new ArgumentException(relative + " is not a merged file; use AddFile");
            string path = PathFor(relative);
            JToken current = File.Exists(path) ? JToken.Parse(File.ReadAllText(path)) : new JObject();
            current = GameFiles.MergeInto(current, patch, relative, Guid);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, current.ToString(Formatting.Indented));
        }

        /// <summary>Adds (or replaces) a whole file: a trader, an assort, a quest, a map's loot, an image...</summary>
        public void AddFile(string relative, string text)
        {
            string path = PathFor(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        public void AddFile(string relative, byte[] bytes)
        {
            string path = PathFor(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }

        public void AddFile(string relative, JToken json) => AddFile(relative, json.ToString(Formatting.Indented));

        // ---- shortcuts

        /// <summary>An item template (with its "_id") into static/items.json.</summary>
        public void AddItem(JObject template)
        {
            string id = template["_id"]?.ToString() ?? throw new ArgumentException("the template has no _id");
            Patch("static/items.json", new JObject { [id] = template });
        }

        /// <summary>A locale entry: section "templates" with key "node_&lt;id&gt;" and {Name, ShortName, Description},
        /// "trading" (traders), "locations", or any other section of global.json.</summary>
        public void SetLocale(string language, string section, string key, JToken value) =>
            Patch($"locales/{language}/global.json", new JObject { [section] = new JObject { [key] = value } });

        /// <summary>Item names in one language (locale "templates" node_&lt;id&gt;).</summary>
        public void SetItemNames(string language, string itemId, string name, string shortName, string description) =>
            SetLocale(language, "templates", "node_" + itemId, new JObject { ["Name"] = name, ["ShortName"] = shortName, ["Description"] = description });

        /// <summary>A trader (its file data with "_id") and its assort.</summary>
        public void AddTrader(JObject trader, JObject assort)
        {
            string id = trader["_id"]?.ToString() ?? throw new ArgumentException("the trader has no _id");
            AddFile($"traders/{id}.json", trader);
            AddFile($"assort/{id}.json", assort);
        }

        /// <summary>A quest template (with "_id").</summary>
        public void AddQuest(JObject quest)
        {
            string id = quest["_id"]?.ToString() ?? throw new ArgumentException("the quest has no _id");
            AddFile($"quests/{id}.json", quest);
        }

        /// <summary>A location entry of static/locations.json (data.locations[key]).</summary>
        public void AddLocation(string key, JObject location) =>
            Patch("static/locations.json", new JObject { ["locations"] = new JObject { [key] = location } });

        string PathFor(string relative)
        {
            relative = relative.Replace('\\', '/').TrimStart('/');
            if (relative.Contains("..") || Path.IsPathRooted(relative))
                throw new ArgumentException("bad path " + relative);
            return Path.Combine(GeneratedData, relative);
        }
    }

    /// <summary>Routes and response filters of server mods (checked before the server's own routes).</summary>
    public static class ServerRoutes
    {
        /// <summary>A route handler: answer with ServerApi.Respond (or session.SendResponse) and return true; return
        /// false to let the next handler / the server's own route answer. param = the {name} parts of the pattern.</summary>
        public delegate bool Handler(HttpRequest request, HttpsBackendSession session, Dictionary<string, string> param);

        /// <summary>A response filter: gets the JSON the server is about to send for a matching URL and returns the JSON
        /// to send instead (or null to leave it).</summary>
        public delegate string? Filter(string url, string sessionId, string json);

        sealed class Route
        {
            public string Owner = "";
            public string Method = "*";
            public string Pattern = "";
            public Handler Handle = (r, s, p) => false;
        }

        sealed class FilterEntry
        {
            public string Owner = "";
            public string Pattern = "";
            public Filter Apply = (u, s, j) => null;
        }

        static readonly List<Route> Routes = new();
        static readonly List<FilterEntry> Filters = new();

        public static void Add(string owner, string method, string pattern, Handler handler)
        {
            lock (Routes) Routes.Add(new Route { Owner = owner, Method = string.IsNullOrEmpty(method) ? "*" : method.ToUpperInvariant(), Pattern = pattern, Handle = handler });
        }

        public static void AddFilter(string owner, string pattern, Filter filter)
        {
            lock (Filters) Filters.Add(new FilterEntry { Owner = owner, Pattern = pattern, Apply = filter });
        }

        public static void RemoveOwner(string owner)
        {
            lock (Routes) Routes.RemoveAll(r => r.Owner == owner);
            lock (Filters) Filters.RemoveAll(f => f.Owner == owner);
        }

        static bool Matches(string url, string pattern, out Dictionary<string, string> param)
        {
            param = new Dictionary<string, string>();
            if (url == pattern) return true;
            return pattern.Contains('{') && UrlHelper.Match(url, pattern, out param);
        }

        /// <summary>The mods' routes for this request; true when one answered.</summary>
        internal static bool TryHandle(string url, HttpRequest request, HttpsBackendSession session)
        {
            List<Route> snapshot;
            lock (Routes)
            {
                if (Routes.Count == 0) return false;
                snapshot = Routes.ToList();
            }
            string method = (request.Method ?? "").ToUpperInvariant();
            foreach (var route in snapshot)
            {
                if (route.Method != "*" && route.Method != method) continue;
                if (!Matches(url, route.Pattern, out var param)) continue;
                session.HttpParam = param;
                try
                {
                    if (route.Handle(request, session, param)) return true;
                }
                catch (Exception ex)
                {
                    Debug.PrintError($"Mod {route.Owner}: route {route.Pattern} failed: {ex.Message}", "MODS");
                    Debug.logger.Log("ERROR", route.Owner + " " + url + "\n" + ex);
                    if (!session.ResponseSent)
                    {
                        try { Utils.SendUnityResponse(session, ResponseControl.GetBody("null", 500, "Server error in mod " + route.Owner)); }
                        catch (Exception) { }
                    }
                    return true;
                }
            }
            return false;
        }

        internal static bool HasFilters(string url)
        {
            lock (Filters)
            {
                if (Filters.Count == 0) return false;
                foreach (var f in Filters)
                    if (Matches(url, f.Pattern, out _)) return true;
            }
            return false;
        }

        /// <summary>The response JSON after the mods' filters for this URL.</summary>
        internal static string ApplyFilters(string url, string sessionId, string json)
        {
            List<FilterEntry> snapshot;
            lock (Filters) snapshot = Filters.ToList();
            foreach (var f in snapshot)
            {
                if (!Matches(url, f.Pattern, out _)) continue;
                try
                {
                    string? changed = f.Apply(url, sessionId, json);
                    if (changed != null) json = changed;
                }
                catch (Exception ex)
                {
                    Debug.PrintError($"Mod {f.Owner}: response filter {f.Pattern} failed: {ex.Message}", "MODS");
                }
            }
            return json;
        }
    }

    /// <summary>What a server mod can use once the server runs (OnStart). One per mod (Guid = the mod's).</summary>
    public sealed class ServerApi
    {
        public string Guid { get; }

        public string ModFolder { get; }

        internal ServerApi(string guid, string modFolder)
        {
            Guid = guid;
            ModFolder = modFolder;
        }

        // ---- routes

        /// <summary>Adds a route ("GET" / "POST" / "*"; pattern like "/mymod/info/{id}"). Mod routes are checked before
        /// the server's own, so the same URL overrides a built-in route (return false to fall through to it).</summary>
        public void AddRoute(string method, string pattern, ServerRoutes.Handler handler) => ServerRoutes.Add(Guid, method, pattern, handler);

        /// <summary>Changes the JSON the server sends for matching URLs (after the route made it).</summary>
        public void AddResponseFilter(string pattern, ServerRoutes.Filter filter) => ServerRoutes.AddFilter(Guid, pattern, filter);

        /// <summary>Answers a request the way the game expects: {err: 0, errmsg: null, data} compressed.</summary>
        public void Respond(HttpsBackendSession session, object? data)
        {
            string json = data is string s ? s : JsonConvert.SerializeObject(data);
            Utils.SendUnityResponse(session, ResponseControl.GetBody(json));
        }

        /// <summary>Answers with an error code and message (the game shows the message for most requests).</summary>
        public void RespondError(HttpsBackendSession session, int code, string message) =>
            Utils.SendUnityResponse(session, ResponseControl.GetBody("null", code, JsonConvert.SerializeObject(message)));

        /// <summary>The request body as text (the game compresses bodies).</summary>
        public string Body(HttpRequest request) => ResponseControl.DeCompressReq(request.BodyBytes);

        /// <summary>The caller's session id (account id), "" when there is none.</summary>
        public string SessionId(HttpsBackendSession session) => Utils.GetSessionId(session.Headers);

        // ---- data, profiles, chat

        /// <summary>Game data as served (Files/ + mods), parsed: a fresh copy each call.</summary>
        public JToken? Data(string relative) => GameFiles.Json(relative);

        /// <summary>A player's character (null when unknown). Changes are kept in memory; call SaveProfile.</summary>
        public Json.Classes.Character.Base? Profile(string sessionId) => CharacterController.GetCharacter(sessionId);

        public void SaveProfile(string sessionId)
        {
            var ch = CharacterController.GetCharacter(sessionId);
            if (ch != null) Handlers.SaveHandler.SaveCharacter(sessionId, ch);
        }

        /// <summary>A chat message from the SYSTEM bot in a dialogue (dialogue id; onlyFor = one account sees it).</summary>
        public void SystemMessage(string dialogId, string text, string? onlyFor = null) => DialogueController.PostSystem(dialogId, text, onlyFor);

        /// <summary>A trader's mail to a player (items attached; type = the game's message type).</summary>
        public void TraderMail(string sessionId, string traderId, string text, List<Json.Classes.Character.Item> items) =>
            DialogueController.SendTraderMail(sessionId, traderId, text, items);

        // ---- commands, config, log

        /// <summary>A console / admin command ("!name args" in the console, /client/admin/command from the game).</summary>
        public void AddCommand(string name, EPerms minRank, string usage, CommandsController.CommandHandler handler, string description = "") =>
            CommandsController.Register(name, minRank, usage, handler, description);

        /// <summary>A settings file of the mod (Mods/&lt;guid&gt;/server/&lt;file&gt;), made from defaults when missing.</summary>
        public T Config<T>(string file, T defaults)
        {
            string path = Path.Combine(ModFolder, "server", file);
            try
            {
                if (File.Exists(path))
                    return JsonConvert.DeserializeObject<T>(File.ReadAllText(path)) ?? defaults;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonConvert.SerializeObject(defaults, Formatting.Indented));
            }
            catch (Exception ex)
            {
                Warn($"settings {file}: {ex.Message} (defaults used)");
            }
            return defaults;
        }

        public void Info(string text) => Debug.PrintInfo(text, Guid);

        public void Warn(string text) => Debug.PrintWarn(text, Guid);

        public void Error(string text) => Debug.PrintError(text, Guid);
    }
}
