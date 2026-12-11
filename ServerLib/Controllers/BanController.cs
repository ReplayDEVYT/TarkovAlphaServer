using Newtonsoft.Json;
using ServerLib.Handlers;
using ServerLib.Json.Classes;
using ServerLib.Json.Enums;
using ServerLib.Utilities;

namespace ServerLib.Controllers
{
    /// <summary>
    /// 0.5.0 (2026-12-01): bans. profiles/bans.json (cached, locked):
    /// [{id, type: "aid"|"ip", value, ips[], hwids[], macs[], reason, by, created, until (unix s, 0 = permanent)}].
    /// Every account records the addresses, device ids (client device_id = MD5 of SystemInfo.deviceUniqueIdentifier) and
    /// MAC hashes it logs in with (Account.seen). An aid ban blocks the account and copies its seen values; an ip ban
    /// blocks the address and the device ids/MACs seen from it. Checked at login, registration, every session use
    /// (cheap: in-memory sets) and game-server join tickets. A login that matches a ban on any address/device/MAC is
    /// refused and its new values are added to that ban (a VPN from the same PC stays blocked).
    /// The backend's own addresses (loopback, this PC) are never recorded or matched, and Admin/Owner accounts are only
    /// blocked by a ban on their own account (so a shared address can't lock the server's staff out).
    /// </summary>
    public static class BanController
    {
        const string FilePath = "profiles/bans.json";
        const int MaxSeenPerKind = 30;

        public sealed class Ban
        {
            [JsonProperty("id")] public string Id = "";
            [JsonProperty("type")] public string Type = "aid";
            [JsonProperty("value")] public string Value = "";
            [JsonProperty("ips")] public List<string> Ips = new();
            [JsonProperty("hwids")] public List<string> Hwids = new();
            [JsonProperty("macs")] public List<string> Macs = new();
            [JsonProperty("reason")] public string Reason = "";
            [JsonProperty("by")] public string By = "";
            [JsonProperty("created")] public long Created;
            [JsonProperty("until")] public long Until;

            [JsonIgnore] public bool Active => Until == 0 || Until > DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            /// <summary>"permanently" or "until 2026-12-31 18:00 UTC".</summary>
            public string ExpiryText() => Until == 0 ? "permanently" :
                "until " + DateTimeOffset.FromUnixTimeSeconds(Until).UtcDateTime.ToString("yyyy-MM-dd HH:mm") + " UTC";
        }

        static readonly object Sync = new();
        static List<Ban>? bans;
        static Dictionary<string, Ban> byAid = new(), byIp = new(), byHwid = new(), byMac = new();
        static long indexBuiltAt;

        static List<Ban> Bans
        {
            get
            {
                if (bans != null) return bans;
                try
                {
                    bans = File.Exists(FilePath) ? JsonConvert.DeserializeObject<List<Ban>>(File.ReadAllText(FilePath)) ?? new() : new();
                }
                catch (Exception ex)
                {
                    Debug.PrintError("profiles/bans.json unreadable (bans not applied until fixed): " + ex.Message, "BANS");
                    bans = new();
                }
                Reindex();
                return bans;
            }
        }

        static void Reindex()
        {
            byAid = new(StringComparer.OrdinalIgnoreCase);
            byIp = new(StringComparer.OrdinalIgnoreCase);
            byHwid = new(StringComparer.OrdinalIgnoreCase);
            byMac = new(StringComparer.OrdinalIgnoreCase);
            foreach (var b in bans!.Where(b => b.Active))
            {
                if (b.Type == "aid") byAid[b.Value] = b;
                if (b.Type == "ip") byIp[b.Value] = b;
                foreach (var ip in b.Ips) byIp.TryAdd(ip, b);
                foreach (var h in b.Hwids) byHwid.TryAdd(h, b);
                foreach (var m in b.Macs) byMac.TryAdd(m, b);
            }
            indexBuiltAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        static void SaveLocked()
        {
            try
            {
                Directory.CreateDirectory("profiles");
                bans!.RemoveAll(b => !b.Active && b.Until > 0 && b.Until < DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeSeconds());
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(bans, Formatting.Indented));
                File.Move(tmp, FilePath, true);
            }
            catch (Exception ex)
            {
                Debug.PrintError("Could not save profiles/bans.json: " + ex.Message, "BANS");
            }
            Reindex();
        }

        /// <summary>Addresses that are never recorded or matched: the backend's own (loopback, this PC's addresses).</summary>
        static bool Usable(string? ip)
        {
            string n = NetAddress.Normalize(ip);
            return n != "" && !NetAddress.IsLoopback(n) && !NetAddress.IsThisMachine(n);
        }

        static string Clean(string? value) => (value ?? "").Trim().ToLowerInvariant();

        static bool Usable(string? id, int minLength) => !string.IsNullOrWhiteSpace(id) && id.Trim().Length >= minLength && id.Trim().Trim('0').Length > 0;

        static void AddCapped(List<string> list, string value)
        {
            if (list.Contains(value)) return;
            list.Add(value);
            if (list.Count > MaxSeenPerKind) list.RemoveAt(0);
        }

        /// <summary>Records what an account logged in with (saved by the caller with the account).</summary>
        public static bool RecordSeen(Account account, string? ip, string? hwid, IEnumerable<string>? macs)
        {
            account.Seen ??= new Account.SeenInfo();
            int before = account.Seen.Ips.Count + account.Seen.Hwids.Count + account.Seen.Macs.Count;
            if (Usable(ip)) AddCapped(account.Seen.Ips, NetAddress.Normalize(ip));
            if (Usable(hwid, 8)) AddCapped(account.Seen.Hwids, Clean(hwid));
            if (macs != null)
                foreach (var m in macs.Take(16))
                    if (Usable(m, 16)) AddCapped(account.Seen.Macs, Clean(m));
            return account.Seen.Ips.Count + account.Seen.Hwids.Count + account.Seen.Macs.Count != before;
        }

        /// <summary>
        /// The active ban that blocks this login/registration/join, or null. account may be null (registration).
        /// With <paramref name="spread"/> the values that matched nothing yet are added to the ban that matched.
        /// </summary>
        public static Ban? Check(Account? account, string? ip, string? hwid, IEnumerable<string>? macs, bool spread = true)
        {
            string n = Usable(ip) ? NetAddress.Normalize(ip) : "";
            string h = Usable(hwid, 8) ? Clean(hwid) : "";
            var m = (macs ?? Enumerable.Empty<string>()).Where(x => Usable(x, 16)).Select(Clean).Take(16).ToList();
            bool staff = account != null && account.Permission >= EPerms.Admin;
            lock (Sync)
            {
                var all = Bans;
                Ban? hit = null;
                if (account != null && byAid.TryGetValue(account.Aid, out var a) && a.Active) hit = a;
                if (hit == null && !staff)
                {
                    if (n != "" && byIp.TryGetValue(n, out var b) && b.Active) hit = b;
                    else if (h != "" && byHwid.TryGetValue(h, out var c) && c.Active) hit = c;
                    else
                        foreach (var x in m)
                            if (byMac.TryGetValue(x, out var d) && d.Active) { hit = d; break; }
                }
                if (hit == null) return null;
                if (spread)
                {
                    bool changed = false;
                    if (n != "" && hit.Value != n && !hit.Ips.Contains(n)) { hit.Ips.Add(n); changed = true; }
                    if (h != "" && !hit.Hwids.Contains(h)) { hit.Hwids.Add(h); changed = true; }
                    foreach (var x in m) if (!hit.Macs.Contains(x)) { hit.Macs.Add(x); changed = true; }
                    if (changed)
                    {
                        SaveLocked();
                        Debug.PrintWarn($"Ban {hit.Id} ({hit.Type} {hit.Value}) also covers {Describe(n, h, m)} now" +
                            (account != null ? $" (account {account.Email})" : ""), "BANS");
                    }
                }
                return hit;
            }
        }

        static string Describe(string ip, string hwid, List<string> macs) =>
            string.Join(", ", new[] { ip != "" ? "ip " + ip : "", hwid != "" ? "device " + Short(hwid) : "", macs.Count > 0 ? macs.Count + " MAC(s)" : "" }.Where(s => s != ""));

        static string Short(string s) => s.Length > 10 ? s.Substring(0, 10) + "…" : s;

        /// <summary>Cheap check for every session use: the account or the request's address is banned (or the account is
        /// Blocked by rank). Does not spread.</summary>
        public static Ban? Blocking(string aid, string? ip)
        {
            lock (Sync)
            {
                var all = Bans;
                if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - indexBuiltAt > 60) Reindex(); // expired bans drop out
                if (byAid.TryGetValue(aid, out var a) && a.Active) return a;
                string n = Usable(ip) ? NetAddress.Normalize(ip) : "";
                if (n != "" && byIp.TryGetValue(n, out var b) && b.Active)
                {
                    var account = AccountController.FindAccount(aid);
                    if (account == null || account.Permission < EPerms.Admin) return b;
                }
                return null;
            }
        }

        /// <summary>Bans an account (its seen addresses/devices/MACs included). Returns the ban.</summary>
        public static Ban BanAccount(Account account, long until, string reason, string by)
        {
            lock (Sync)
            {
                var all = Bans;
                all.RemoveAll(b => b.Type == "aid" && b.Value == account.Aid);
                var ban = new Ban
                {
                    Id = PasswordHash.RandomHex(4),
                    Type = "aid",
                    Value = account.Aid,
                    Ips = account.Seen?.Ips.Where(i => Usable(i)).ToList() ?? new(),
                    Hwids = account.Seen?.Hwids.ToList() ?? new(),
                    Macs = account.Seen?.Macs.ToList() ?? new(),
                    Reason = reason,
                    By = by,
                    Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Until = until
                };
                all.Add(ban);
                SaveLocked();
                return ban;
            }
        }

        /// <summary>Bans an address and the devices/MACs accounts used from it.</summary>
        public static Ban BanIp(string ip, long until, string reason, string by)
        {
            string n = NetAddress.Normalize(ip);
            var hwids = new HashSet<string>();
            var macs = new HashSet<string>();
            foreach (var account in AccountController.AllAccounts())
                if (account.Seen != null && account.Seen.Ips.Contains(n) && account.Permission < EPerms.Admin)
                {
                    foreach (var h in account.Seen.Hwids) hwids.Add(h);
                    foreach (var m in account.Seen.Macs) macs.Add(m);
                }
            lock (Sync)
            {
                var all = Bans;
                all.RemoveAll(b => b.Type == "ip" && b.Value == n);
                var ban = new Ban
                {
                    Id = PasswordHash.RandomHex(4),
                    Type = "ip",
                    Value = n,
                    Hwids = hwids.ToList(),
                    Macs = macs.ToList(),
                    Reason = reason,
                    By = by,
                    Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Until = until
                };
                all.Add(ban);
                SaveLocked();
                return ban;
            }
        }

        /// <summary>Removes the bans on this account id, address or ban id. Returns how many.</summary>
        public static int Unban(string value)
        {
            string n = NetAddress.Normalize(value);
            lock (Sync)
            {
                int removed = Bans.RemoveAll(b => string.Equals(b.Value, value, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(b.Value, n, StringComparison.OrdinalIgnoreCase) || string.Equals(b.Id, value, StringComparison.OrdinalIgnoreCase));
                if (removed > 0) SaveLocked();
                return removed;
            }
        }

        public static List<Ban> Active()
        {
            lock (Sync) return Bans.Where(b => b.Active).ToList();
        }

        public static bool IsIpAddress(string s) => System.Net.IPAddress.TryParse(NetAddress.Normalize(s), out _);

        /// <summary>"1d", "12h", "30m", "2w", "perm"/"permanent"/"0" -> unix "until" (0 = permanent); false when not a time.</summary>
        public static bool TryParseDuration(string? text, out long until)
        {
            until = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string t = text.Trim().ToLowerInvariant();
            if (t == "perm" || t == "permanent" || t == "forever" || t == "0") return true;
            if (t.Length < 2) return false;
            char unit = t[t.Length - 1];
            if (!double.TryParse(t.Substring(0, t.Length - 1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double n) || n <= 0)
                return false;
            double seconds = unit switch { 's' => n, 'm' => n * 60, 'h' => n * 3600, 'd' => n * 86400, 'w' => n * 604800, _ => -1 };
            if (seconds <= 0) return false;
            until = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (long)Math.Min(seconds, 3650d * 86400);
            return true;
        }

        /// <summary>The text a refused login shows (the client adds "Account is blocked until ..." from banTime).</summary>
        public static string Message(Ban ban) =>
            "You are banned from this server" + (ban.Until == 0 ? " permanently" : "") +
            (string.IsNullOrWhiteSpace(ban.Reason) ? "." : ": " + ban.Reason);
    }
}
