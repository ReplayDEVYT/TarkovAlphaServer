using Newtonsoft.Json.Linq;
using ServerLib.Handlers;
using ServerLib.Json.Classes;
using ServerLib.Json.Enums;
using ServerLib.Utilities;

namespace ServerLib.Controllers
{
    /// <summary>
    /// 0.5.0 (2026-12-03, user: "admin panel having a character editor"; scope: level/XP/money, skills and trader
    /// standing, health and needs, inventory and identity; any player): the admin panel's PLAYERS section. Admins (rank
    /// Admin+) search accounts, open any of an account's characters (the active one or a stored one) and change it.
    /// Accounts ranked above the caller are read-only. The active character of an account in a raid (or its queue) is
    /// not changed (the raid's end would write over it). A player who is online sees the change after the next profile
    /// load (relog or character switch); the panel says so.
    /// Routes: /client/admin/players, /client/admin/character, /client/admin/character/edit (Web/ClientAdmin).
    /// </summary>
    public static class AdminCharacterController
    {
        public const string Dollars = "5696686a4bdc2da3298b456a";
        public const string Euros = "569668774bdc2da2298b4568";

        static readonly string[] BodyParts = { "Head", "Chest", "Stomach", "LeftArm", "RightArm", "LeftLeg", "RightLeg" };

        /// <summary>Accounts whose username, account id or any character's nickname contains the text (empty: the most
        /// recently active accounts first), with their characters.</summary>
        public static JArray Search(string callerAid, string query, int max = 40)
        {
            query = (query ?? "").Trim();
            var result = new JArray();
            var online = new HashSet<string>();
            lock (AccountController.ActiveAccountIds) foreach (var a in AccountController.ActiveAccountIds) online.Add(a);
            var accounts = AccountController.AllAccounts().Where(a => !string.IsNullOrEmpty(a.Aid))
                .OrderByDescending(a => online.Contains(a.Aid)).ThenBy(a => a.Email, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var account in accounts)
            {
                if (result.Count >= max) break;
                List<(Character.Base c, bool active, string file)> chars;
                try { chars = ProfilesController.AllOf(account.Aid); }
                catch (Exception e) { Debug.PrintWarn($"{account.Aid}: {e.Message}", "ADMIN"); continue; }
                bool match = query.Length == 0 ||
                    (account.Email ?? "").Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    account.Aid.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                    chars.Any(x => (x.c.Info?.Nickname ?? "").Contains(query, StringComparison.OrdinalIgnoreCase));
                if (!match) continue;
                var list = new JArray();
                foreach (var (c, active, _) in chars)
                    list.Add(new JObject
                    {
                        ["id"] = c.Id ?? "",
                        ["nickname"] = c.Info?.Nickname ?? "",
                        ["side"] = c.Info?.Side ?? "",
                        ["level"] = c.Info?.Level ?? 0,
                        ["active"] = active,
                        ["tier"] = ProfilesController.TierOf(c)
                    });
                var rank = AdminController.RankOf(account.Aid);
                result.Add(new JObject
                {
                    ["aid"] = account.Aid,
                    ["username"] = account.Email ?? "",
                    ["rank"] = AdminController.RankName(rank),
                    ["online"] = online.Contains(account.Aid),
                    ["editable"] = CanEdit(callerAid, account.Aid),
                    ["characters"] = list
                });
            }
            return result;
        }

        static bool CanEdit(string callerAid, string targetAid) =>
            AdminController.IsAdminSession(callerAid) && AdminController.RankOf(targetAid) <= AdminController.RankOf(callerAid);

        static (Character.Base? c, bool active) Find(string aid, string id)
        {
            foreach (var (c, active, _) in ProfilesController.AllOf(aid))
                if (string.Equals(c.Id, id, StringComparison.Ordinal) || (string.IsNullOrEmpty(id) && active))
                    return (c, active);
            return (null, false);
        }

        static bool InRaid(string aid)
        {
            var (_, notInMatch) = MatchController.GetMatch(aid);
            return !notInMatch;
        }

        static bool Online(string aid)
        {
            lock (AccountController.ActiveAccountIds) return AccountController.ActiveAccountIds.Contains(aid);
        }

        /// <summary>Stash and equipment items (not the root containers), each with its depth in the tree.</summary>
        static IEnumerable<(Character.Item item, int depth, string root)> Items(Character.Base c)
        {
            var items = c.Inventory?.Items;
            if (items == null) yield break;
            var children = items.Where(i => i.ParentId != null).GroupBy(i => i.ParentId!).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var (rootId, rootName) in new[] { (c.Inventory!.Equipment, "equipment"), (c.Inventory.Stash, "stash") })
            {
                if (string.IsNullOrEmpty(rootId)) continue;
                var stack = new Stack<(Character.Item, int)>();
                if (children.TryGetValue(rootId, out var top))
                    foreach (var i in top.AsEnumerable().Reverse()) stack.Push((i, 0));
                int guard = 0;
                while (stack.Count > 0 && guard++ < 20000)
                {
                    var (item, depth) = stack.Pop();
                    yield return (item, depth, rootName);
                    if (item.Id != null && children.TryGetValue(item.Id, out var kids))
                        foreach (var k in kids.AsEnumerable().Reverse()) stack.Push((k, depth + 1));
                }
            }
        }

        static long MoneyOf(Character.Base c, string tpl) =>
            Items(c).Where(x => x.root == "stash" && x.item.Tpl == tpl).Sum(x => (long)(x.item.Upd?.StackObjectsCount ?? 1));

        static JObject Value(Character.EnergyLimitedValue? v) => new JObject
        {
            ["current"] = Math.Round(v?.CurrAndMaxValue?.CurrentValue ?? 0, 1),
            ["maximum"] = v?.CurrAndMaxValue?.MaxValue ?? 0
        };

        static Character.EnergyLimitedValue? Part(Character.Base c, string name)
        {
            var p = c.Health?.BodyPartsHealth;
            if (p == null) return null;
            return name switch
            {
                "Head" => p.Head, "Chest" => p.Chest, "Stomach" => p.Stomach, "LeftArm" => p.LeftArm,
                "RightArm" => p.RightArm, "LeftLeg" => p.LeftLeg, "RightLeg" => p.RightLeg, _ => null
            };
        }

        /// <summary>The editor's view of one character; null with error when it is not found.</summary>
        public static JObject? Get(string callerAid, string aid, string id, out string? error)
        {
            error = null;
            var (c, active) = Find(aid, id);
            if (c == null) { error = "Character not found."; return null; }
            int tier = ProfilesController.TierOf(c);
            var tiers = new JArray { new JObject { ["tier"] = 0, ["golden"] = false } };
            for (int t = 1; t <= ProfilesController.TierCount; t++) tiers.Add(new JObject { ["tier"] = t, ["golden"] = ProfilesController.TierGolden(t) });
            var skills = new JArray();
            foreach (var s in c.Skills?.Common ?? Array.Empty<Character.Common>())
                if (s != null && !string.IsNullOrEmpty(s.Id)) skills.Add(new JObject { ["id"] = s.Id, ["progress"] = s.Progress });
            QuestController.EnsureTraderStandings(c);
            var traders = new JArray();
            foreach (var pair in c.TraderStandings ?? new Dictionary<string, Character.TraderStanding>())
            {
                var data = TraderRegistry.Get(pair.Key);
                traders.Add(new JObject
                {
                    ["id"] = pair.Key,
                    ["name"] = data?["nickname"]?.ToString() ?? pair.Key,
                    ["standing"] = Math.Round(pair.Value.standing, 3),
                    ["salesSum"] = pair.Value.sales_sum,
                    ["level"] = pair.Value.level
                });
            }
            var parts = new JArray();
            foreach (var name in BodyParts)
            {
                var v = Value(Part(c, name));
                v["name"] = name;
                parts.Add(v);
            }
            var items = new JArray();
            foreach (var (item, depth, root) in Items(c))
                items.Add(new JObject
                {
                    ["id"] = item.Id, ["tpl"] = item.Tpl, ["slot"] = item.SlotId ?? "", ["root"] = root, ["depth"] = depth,
                    ["count"] = item.Upd?.StackObjectsCount ?? 1
                });
            return new JObject
            {
                ["aid"] = aid,
                ["id"] = c.Id,
                ["active"] = active,
                ["online"] = Online(aid),
                ["inRaid"] = active && InRaid(aid),
                ["editable"] = CanEdit(callerAid, aid),
                ["tier"] = tier,
                ["tiers"] = tiers,
                ["nickname"] = c.Info?.Nickname ?? "",
                ["side"] = c.Info?.Side ?? "",
                ["voice"] = c.Info?.Voice ?? "",
                ["level"] = c.Info?.Level ?? 0,
                ["experience"] = c.Info?.Experience ?? 0,
                ["money"] = new JObject { ["rub"] = MoneyOf(c, InventoryHelper.RoublesTpl), ["usd"] = MoneyOf(c, Dollars), ["eur"] = MoneyOf(c, Euros) },
                ["skills"] = skills,
                ["traders"] = traders,
                ["health"] = new JObject
                {
                    ["parts"] = parts,
                    ["energy"] = Value(c.Health?.EnergyLimitedValue),
                    ["hydration"] = Value(c.Health?.HydrationLimitedValue),
                    ["effects"] = c.Health?.EffectInfoList?.Length ?? 0
                },
                ["items"] = items
            };
        }

        /// <summary>Experience at which a level starts (globals exp_table, as QuestController.LevelFor counts it).</summary>
        static int ExperienceFor(int level)
        {
            if (level <= 1) return 0;
            int low = 0, high = 100_000_000;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                if (QuestController.LevelFor(mid) >= level) high = mid;
                else low = mid + 1;
            }
            return low;
        }

        /// <summary>Applies the editor's changes (each part optional) and saves; returns null or a message. The lines
        /// say what was done (the panel shows them).</summary>
        public static string? Edit(string callerAid, string aid, string id, JObject changes, List<string> done)
        {
            if (!CanEdit(callerAid, aid)) return "You may not change this account (its rank is above yours).";
            var (c, active) = Find(aid, id);
            if (c == null) return "Character not found.";
            if (active && InRaid(aid)) return "The player is in a raid (or its queue): change this character after the raid.";
            string who = c.Info?.Nickname ?? c.Id ?? "?";

            // identity
            string? nickname = changes["nickname"]?.ToString()?.Trim();
            if (!string.IsNullOrEmpty(nickname) && nickname != c.Info?.Nickname)
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(nickname, "^[a-zA-Z0-9_-]{3,15}$")) return "Nickname: 3-15 letters, digits, _ or -.";
                string check = AccountController.ValidateNickname(new Requests.Nickname { nickname = nickname }, aid);
                string? holder = ProfilesController.StoredNicknameHolder(nickname);
                if (check != "OK" || (holder != null && holder != aid)) return $"The nickname {nickname} is taken.";
                c.Info!.Nickname = nickname;
                done.Add($"nickname -> {nickname}");
            }
            string? side = changes["side"]?.ToString();
            if (!string.IsNullOrEmpty(side) && side != c.Info?.Side)
            {
                if (side != "Bear" && side != "Usec") return "Side: Bear or Usec.";
                c.Info!.Side = side;
                done.Add($"side -> {side}");
            }
            if (changes["tier"] != null)
            {
                int tier = Math.Clamp(changes["tier"]!.Value<int>(), 0, ProfilesController.TierCount);
                if (tier != ProfilesController.TierOf(c))
                {
                    ProfilesController.SetTier(aid, c, tier);
                    done.Add($"slot tier -> {tier}");
                }
            }

            // progression
            if (changes["experience"] != null)
            {
                int xp = Math.Max(0, changes["experience"]!.Value<int>());
                c.Info!.Experience = xp;
                c.Info.Level = Math.Max(1, QuestController.LevelFor(xp));
                done.Add($"experience -> {xp} (level {c.Info.Level})");
            }
            else if (changes["level"] != null)
            {
                int level = Math.Clamp(changes["level"]!.Value<int>(), 1, 100);
                c.Info!.Experience = ExperienceFor(level);
                c.Info.Level = Math.Max(1, QuestController.LevelFor(c.Info.Experience));
                done.Add($"level -> {c.Info.Level} ({c.Info.Experience} xp)");
            }
            if (changes["money"] is JObject money)
            {
                foreach (var (key, tpl) in new[] { ("rub", InventoryHelper.RoublesTpl), ("usd", Dollars), ("eur", Euros) })
                {
                    if (money[key] == null) continue;
                    long want = Math.Clamp(money[key]!.Value<long>(), 0, 2_000_000_000);
                    string? problem = SetMoney(c, tpl, want);
                    if (problem != null) return problem;
                    done.Add($"{key} -> {want}");
                }
            }
            if (changes["skills"] is JObject skills)
            {
                var list = (c.Skills?.Common ?? Array.Empty<Character.Common>()).Where(s => s != null).ToList();
                foreach (var pair in skills)
                {
                    long progress = Math.Clamp(pair.Value?.Value<long>() ?? 0, 0, 5100);
                    var s = list.FirstOrDefault(x => x.Id == pair.Key);
                    if (s == null) { s = new Character.Common { Id = pair.Key }; list.Add(s); }
                    s.Progress = progress;
                    s.MaxAchieved = Math.Max(s.MaxAchieved, progress);
                }
                c.Skills ??= new Character.Skills { Mastering = Array.Empty<object>() };
                c.Skills.Common = list.ToArray();
                done.Add($"{skills.Count} skill(s)");
            }
            if (changes["traders"] is JObject traders)
            {
                QuestController.EnsureTraderStandings(c);
                foreach (var pair in traders)
                {
                    if (c.TraderStandings == null || !c.TraderStandings.TryGetValue(pair.Key, out var s)) continue;
                    if (pair.Value?["standing"] != null) s.standing = (float)Math.Clamp(pair.Value["standing"]!.Value<double>(), -10, 10);
                    if (pair.Value?["salesSum"] != null) s.sales_sum = Math.Max(0, pair.Value["salesSum"]!.Value<int>());
                    TraderProgress.Update(c, pair.Key);
                }
                done.Add($"{traders.Count} trader(s)");
            }

            // health
            if (changes["health"] is JObject health && c.Health != null)
            {
                if (health["fullHeal"]?.Value<bool>() == true)
                {
                    foreach (var name in BodyParts)
                    {
                        var v = Part(c, name)?.CurrAndMaxValue;
                        if (v != null) v.CurrentValue = v.MaxValue;
                    }
                    c.Health.DestroyedParts = Array.Empty<object>();
                    c.Health.IsAlive = true;
                    done.Add("full heal");
                }
                if (health["clearEffects"]?.Value<bool>() == true)
                {
                    c.Health.EffectInfoList = Array.Empty<object>();
                    c.Health.StimulatorInfoList = Array.Empty<object>();
                    done.Add("effects cleared");
                }
                if (health["parts"] is JObject parts)
                    foreach (var pair in parts)
                    {
                        var v = Part(c, pair.Key)?.CurrAndMaxValue;
                        if (v != null && pair.Value != null) v.CurrentValue = Math.Clamp(pair.Value.Value<double>(), 1, v.MaxValue);
                    }
                if (health["energy"] != null && c.Health.EnergyLimitedValue?.CurrAndMaxValue is { } e)
                    e.CurrentValue = Math.Clamp(health["energy"]!.Value<double>(), 0, e.MaxValue);
                if (health["hydration"] != null && c.Health.HydrationLimitedValue?.CurrAndMaxValue is { } h)
                    h.CurrentValue = Math.Clamp(health["hydration"]!.Value<double>(), 0, h.MaxValue);
                if (health["parts"] != null || health["energy"] != null || health["hydration"] != null) done.Add("health values");
            }

            // inventory
            if (changes["removeItems"] is JArray remove && c.Inventory?.Items != null)
            {
                var roots = new HashSet<string?> { c.Inventory.Equipment, c.Inventory.Stash, c.Inventory.SortingTable, c.Inventory.MailTransfer, c.Inventory.ClanStash };
                int removed = 0;
                foreach (var token in remove)
                {
                    string rid = token.ToString();
                    if (roots.Contains(rid)) continue;
                    var tree = InventoryHelper.GetTree(c, rid);
                    if (tree.Count == 0) continue;
                    var ids = new HashSet<string?>(tree.Select(i => i.Id));
                    removed += c.Inventory.Items.RemoveAll(i => ids.Contains(i.Id));
                }
                done.Add($"{removed} item(s) removed");
            }
            if (changes["giveItems"] is JArray give)
            {
                foreach (var token in give)
                {
                    string tpl = token["tpl"]?.ToString() ?? "";
                    int count = Math.Clamp(token["count"]?.Value<int>() ?? 1, 1, AdminController.MaxCount);
                    var template = InventoryHelper.GetTemplate(tpl);
                    if (template == null || template.Type == Item.TypeEnum.Node) return $"No item template {tpl}.";
                    var added = new List<Character.Item>();
                    var changed = new List<Character.Item>();
                    int left = 0;
                    if (InventoryHelper.StackMax(tpl) > 1) left = InventoryHelper.AddStackable(c, tpl, count, changed, added);
                    else
                        for (int i = 0; i < count; i++)
                        {
                            var item = new Character.Item { Id = InventoryHelper.NewId(), Tpl = tpl };
                            if (!InventoryHelper.PlaceInStash(c, new List<Character.Item> { item }, added)) { left = count - i; break; }
                        }
                    done.Add($"gave {count - left} x {tpl}" + (left > 0 ? $" ({left} did not fit)" : ""));
                }
            }

            if (done.Count == 0) return null;
            if (active)
            {
                SaveHandler.SaveCharacter(aid, c);
                CharacterController.Reindex(aid);
            }
            else ProfilesController.SaveStored(aid, c);
            Debug.PrintInfo($"{AccountController.FindAccount(callerAid)?.Email ?? callerAid} edited {who} ({aid}/{c.Id}): {string.Join(", ", done)}", "ADMIN");
            return null;
        }

        /// <summary>Sets the stash's total of a currency: tops up (new stacks where needed) or takes from the stacks.</summary>
        static string? SetMoney(Character.Base c, string tpl, long want)
        {
            long have = MoneyOf(c, tpl);
            if (want == have) return null;
            if (want > have)
            {
                long add = want - have;
                while (add > 0)
                {
                    int chunk = (int)Math.Min(add, 500_000_000);
                    int left = InventoryHelper.AddStackable(c, tpl, chunk, new List<Character.Item>(), new List<Character.Item>());
                    if (left > 0) return $"No room in the stash for {left} more ({tpl}).";
                    add -= chunk;
                }
                return null;
            }
            long take = have - want;
            var stacks = Items(c).Where(x => x.root == "stash" && x.item.Tpl == tpl).Select(x => x.item)
                .OrderBy(i => i.Upd?.StackObjectsCount ?? 1).ToList();
            foreach (var stack in stacks)
            {
                if (take <= 0) break;
                long n = stack.Upd?.StackObjectsCount ?? 1;
                if (n <= take)
                {
                    c.Inventory!.Items.Remove(stack);
                    take -= n;
                }
                else
                {
                    stack.Upd ??= new Character.Upd();
                    stack.Upd.StackObjectsCount = (int)(n - take);
                    take = 0;
                }
            }
            return null;
        }
    }
}
