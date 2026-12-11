using Newtonsoft.Json;
using ServerLib.Utilities;

namespace ServerLib.Controllers
{
    /// <summary>
    /// 0.5.0 (2026-12-01): login sessions. Before 0.5.0 the session id was the account id (visible to other players in
    /// profiles and raids) and never expired. Now /client/game/login answers a random 32-byte hex token; the game sends
    /// it as X-WSSE "Username=&lt;token&gt;" (GClass183.Class133) and Utils.GetSessionId resolves it to the account id,
    /// so the routes keep working with account ids. Tokens expire after security.sessionIdleDays without use and are
    /// removed at logout, password change/reset, ban and kick. Stored in profiles/sessions.json as SHA-256 of the
    /// token (the file alone cannot be used to log in), so a backend restart keeps everyone logged in.
    /// </summary>
    public static class SessionController
    {
        const string FilePath = "profiles/sessions.json";

        sealed class Entry
        {
            [JsonProperty("aid")] public string Aid = "";
            [JsonProperty("created")] public long Created;
            [JsonProperty("lastUsed")] public long LastUsed;
            [JsonProperty("ip")] public string Ip = "";
        }

        static readonly object Sync = new();
        static Dictionary<string, Entry>? sessions;
        static bool dirty;

        static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        static long IdleSeconds => Math.Max(1, ConfigController.Configs.Server?.Security?.SessionIdleDays ?? 7) * 86400L;

        static Dictionary<string, Entry> Sessions
        {
            get
            {
                if (sessions != null) return sessions;
                var loaded = new Dictionary<string, Entry>();
                try
                {
                    if (File.Exists(FilePath))
                        loaded = JsonConvert.DeserializeObject<Dictionary<string, Entry>>(File.ReadAllText(FilePath)) ?? new();
                }
                catch (Exception ex)
                {
                    Debug.PrintWarn("profiles/sessions.json unreadable, everyone logs in again: " + ex.Message, "SESSION");
                }
                long limit = Now - IdleSeconds;
                foreach (var key in loaded.Where(p => p.Value == null || p.Value.LastUsed < limit).Select(p => p.Key).ToList())
                    loaded.Remove(key);
                sessions = loaded;
                return sessions;
            }
        }

        static string Key(string token) => PasswordHash.Sha256Hex(token);

        /// <summary>A new session for this account. Returns the token (only the client ever sees it).</summary>
        public static string Create(string aid, string? ip)
        {
            string token = PasswordHash.RandomHex(32);
            lock (Sync)
            {
                Sessions[Key(token)] = new Entry { Aid = aid, Created = Now, LastUsed = Now, Ip = NetAddress.Normalize(ip) };
                SaveLocked();
            }
            return token;
        }

        /// <summary>The account id of a live token, or null. Marks it used.</summary>
        public static string? Resolve(string? token)
        {
            if (string.IsNullOrEmpty(token) || token.Length != 64) return null;
            string key = Key(token);
            lock (Sync)
            {
                if (!Sessions.TryGetValue(key, out var entry)) return null;
                long now = Now;
                if (now - entry.LastUsed > IdleSeconds)
                {
                    Sessions.Remove(key);
                    dirty = true;
                    return null;
                }
                if (now - entry.LastUsed >= 60)
                {
                    entry.LastUsed = now;
                    dirty = true;
                }
                return entry.Aid;
            }
        }

        public static void Remove(string? token)
        {
            if (string.IsNullOrEmpty(token)) return;
            lock (Sync)
            {
                if (Sessions.Remove(Key(token))) SaveLocked();
            }
        }

        /// <summary>Ends every session of this account except the given token (null = all). Returns how many ended.</summary>
        public static int RemoveAll(string aid, string? exceptToken = null)
        {
            string? keep = exceptToken != null ? Key(exceptToken) : null;
            lock (Sync)
            {
                var keys = Sessions.Where(p => p.Value.Aid == aid && p.Key != keep).Select(p => p.Key).ToList();
                foreach (var k in keys) Sessions.Remove(k);
                if (keys.Count > 0) SaveLocked();
                return keys.Count;
            }
        }

        /// <summary>Accounts whose session was used in the last <paramref name="seconds"/> seconds.</summary>
        public static HashSet<string> ActiveAccounts(long seconds)
        {
            long limit = Now - seconds;
            lock (Sync)
                return Sessions.Values.Where(e => e.LastUsed >= limit).Select(e => e.Aid).ToHashSet();
        }

        /// <summary>Last time this account's session was used (unix s), 0 = never / none.</summary>
        public static long LastUsed(string aid)
        {
            lock (Sync)
            {
                long best = 0;
                foreach (var e in Sessions.Values)
                    if (e.Aid == aid && e.LastUsed > best) best = e.LastUsed;
                return best;
            }
        }

        /// <summary>The account has a session that was used from this address.</summary>
        public static bool HasSessionFrom(string aid, string? ip)
        {
            string n = NetAddress.Normalize(ip);
            if (n == "") return false;
            lock (Sync)
                return Sessions.Values.Any(e => e.Aid == aid && e.Ip == n);
        }

        public static int Count
        {
            get { lock (Sync) return Sessions.Count; }
        }

        /// <summary>Writes the file when only "last used" times changed (ServerMaintenance, every minute).</summary>
        public static void Flush()
        {
            lock (Sync)
            {
                if (!dirty) return;
                long limit = Now - IdleSeconds;
                foreach (var key in Sessions.Where(p => p.Value.LastUsed < limit).Select(p => p.Key).ToList())
                    Sessions.Remove(key);
                SaveLocked();
            }
        }

        static void SaveLocked()
        {
            dirty = false;
            try
            {
                Directory.CreateDirectory("profiles");
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(Sessions));
                File.Move(tmp, FilePath, true);
            }
            catch (Exception ex)
            {
                dirty = true;
                Debug.PrintWarn("Could not save profiles/sessions.json: " + ex.Message, "SESSION");
            }
        }
    }
}
