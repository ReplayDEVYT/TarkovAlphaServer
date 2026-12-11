using System.Collections.Concurrent;
using Newtonsoft.Json;
using ServerLib.Handlers;
using ServerLib.Json.Classes;
using ServerLib.Utilities;

namespace ServerLib.Controllers
{
    /// <summary>
    /// 0.5.0 (2026-12-02): several characters per account, one active at a time (client: the main menu's CHARACTERS
    /// window, EFT/Reconstruction/ProfileSelectorScreen).
    ///
    /// The active character stays profiles/&lt;aid&gt;/character.json, so everything keyed by the account id (raids, mail,
    /// friends, clans, trading, sessions) works on it unchanged; the others wait in profiles/&lt;aid&gt;/characters/&lt;id&gt;.json.
    /// Switching swaps them: the active one is tidied first (open clan stash items back to the clan, mail transfer items
    /// back to their messages) and stored, the chosen one becomes character.json. "New character" stores the active one
    /// and leaves the account without one, so the client runs its character creation. Stored characters keep their
    /// nicknames reserved. Clans, friends and mail belong to the account: they follow whichever character is active.
    /// Not while the account is queued for or in an online raid.
    ///
    /// 2026-12-03 (user): every account has baseSlots slots (2: the first character plus one); more slots unlock when any
    /// of the account's characters reaches the levels in profiles.unlocks (15, 30). A character made in an unlocked slot
    /// is a special character with that slot's perks: a taller stash (stash template with more rows), more maximum
    /// energy and hydration (written into its health), more stamina (the client applies it, /client/profiles/perks).
    /// One character can be the account's main: other players see its name, level and stats (chat, friends, clans,
    /// Discord leaderboard; CharacterController.TryInfo / PublicCharacter); raids show the character being played.
    /// Per account: profiles/&lt;aid&gt;/slots.json {main, tiers: {characterId: tier}, pendingTier}.
    /// </summary>
    public static class ProfilesController
    {
        static readonly object Gate = new();

        /// <summary>Nicknames of stored (inactive) characters: lower-case nickname -> account id.</summary>
        static readonly ConcurrentDictionary<string, string> StoredNames = new();

        static bool loaded;

        public class Entry
        {
            public string id = "";

            public string nickname = "";

            public string side = "";

            public int level;

            public int experience;

            public bool active;

            public bool tutorialPending;

            /// <summary>Unix seconds of the character's last save (file time).</summary>
            public long lastPlayed;

            /// <summary>(2026-12-03) the character as a profile JSON text with only what it wears (equipment and its
            /// contents; the stash is left out): the CHARACTERS screen renders each character's model from it.</summary>
            public string? look;

            /// <summary>(2026-12-03) 0 = a normal slot, 1.. = the unlocked slot it was made in (special character).</summary>
            public int tier;

            /// <summary>The account's main character (its name and stats are what other players see).</summary>
            public bool main;

            public PerksDto? perks;

            public StatsDto stats = new();
        }

        public class PerksDto
        {
            public int tier;

            public int stashRows;

            public int energy;

            public int hydration;

            public int stamina;

            public int quest;

            public int experience;

            public bool golden;
        }

        public class StatsDto
        {
            public long raids;

            public long kills;

            public long pmcKills;

            public long survived;

            public long deaths;
        }

        /// <summary>An unlockable slot as the CHARACTERS screen shows it.</summary>
        public class SlotDto
        {
            public int tier;

            public int level;

            public bool unlocked;

            /// <summary>Id of the character made in it, or null when free.</summary>
            public string? usedBy;

            public PerksDto perks = new();
        }

        class SlotsFile
        {
            public string? main;

            public Dictionary<string, int> tiers = new();

            /// <summary>The tier the next created character gets (set by New, taken by the next unknown active one).</summary>
            public int pendingTier;
        }

        static readonly ConcurrentDictionary<string, SlotsFile> SlotsCache = new();

        static readonly ConcurrentDictionary<string, (string id, DateTime time, Character.Base c)> MainCache = new();

        static string SlotsPath(string aid) => Path.Combine("profiles", aid, "slots.json");

        static SlotsFile Slots(string aid)
        {
            return SlotsCache.GetOrAdd(aid, a =>
            {
                try
                {
                    string path = SlotsPath(a);
                    if (File.Exists(path)) return JsonConvert.DeserializeObject<SlotsFile>(File.ReadAllText(path)) ?? new SlotsFile();
                }
                catch (Exception e) { Debug.PrintWarn($"{a} slots.json unreadable: {e.Message}", "PROFILES"); }
                return new SlotsFile();
            });
        }

        static void SaveSlots(string aid, SlotsFile slots)
        {
            SlotsCache[aid] = slots;
            Directory.CreateDirectory(Path.Combine("profiles", aid));
            File.WriteAllText(SlotsPath(aid), JsonConvert.SerializeObject(slots, Formatting.Indented));
        }

        static ServerLib.Json.ServerConfig.Base.ProfilesConfig? Config => ConfigController.Configs.Server?.Profiles;

        static int BaseSlots => Math.Max(1, Config?.BaseSlots ?? 2);

        static List<ServerLib.Json.ServerConfig.Base.SlotUnlock> Unlocks =>
            Config?.Unlocks ?? ServerLib.Json.ServerConfig.Base.ProfilesConfig.DefaultUnlocks();

        static PerksDto PerksOf(int tier)
        {
            var list = Unlocks;
            if (tier < 1 || tier > list.Count) return new PerksDto();
            var u = list[tier - 1];
            return new PerksDto
            {
                tier = tier, stashRows = u.StashRows, energy = u.EnergyPercent, hydration = u.HydrationPercent, stamina = u.StaminaPercent,
                quest = u.QuestRewardPercent, experience = u.ExperiencePercent, golden = u.Golden
            };
        }

        static ServerLib.Json.ServerConfig.Base.SlotUnlock? UnlockOf(int tier) => tier >= 1 && tier <= Unlocks.Count ? Unlocks[tier - 1] : null;

        /// <summary>The slot tier of a character (0 for normal ones).</summary>
        public static int TierOf(Character.Base? c)
        {
            if (c?.Aid == null || c.Id == null) return 0;
            return Slots(c.Aid).tiers.TryGetValue(c.Id, out var t) ? t : 0;
        }

        /// <summary>(2026-12-03) The character was made in the golden slot (its exclusive heads, clothes and voices).</summary>
        public static bool IsGolden(Character.Base? c) => UnlockOf(TierOf(c))?.Golden == true;

        /// <summary>Quest reward factor of the character (1 = no perk).</summary>
        public static double QuestRewardFactor(Character.Base? c) => 1 + (UnlockOf(TierOf(c))?.QuestRewardPercent ?? 0) / 100.0;

        /// <summary>Raid experience factor of the character (1 = no perk).</summary>
        public static double ExperienceFactor(Character.Base? c) => 1 + (UnlockOf(TierOf(c))?.ExperiencePercent ?? 0) / 100.0;

        /// <summary>The name icon the account's public character gives (0 = none).</summary>
        public static int MemberCategoryOf(string aid)
        {
            var c = PublicCharacter(aid);
            return UnlockOf(TierOf(c))?.MemberCategory ?? 0;
        }

        static List<List<Character.Item>>? assortLists;

        /// <summary>(2026-12-03 fix) A complete weapon build for the kit, from any trader assort (Files/assort/*.json): the
        /// first tree whose every part exists in items.json and whose required slots are all filled. The preset trader's
        /// builds use parts this server does not have (user: "non-fully assembled guns, can't equip the MP5"). Stack
        /// counts (the assorts' stock) are cleared; cartridges keep theirs.</summary>
        static List<Character.Item>? WeaponBuild(string tpl)
        {
            try
            {
                if (assortLists == null)
                {
                    var lists = new List<List<Character.Item>>();
                    var settings = JsonSerializer.Create(Character.Converter.Settings);
                    foreach (var file in Modding.GameFiles.Files("assort"))
                    {
                        try
                        {
                            var doc = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(file));
                            var data = doc["data"] as Newtonsoft.Json.Linq.JObject ?? doc;
                            var list = data["items"]?.ToObject<List<Character.Item>>(settings);
                            if (list != null) lists.Add(list);
                        }
                        catch (Exception) { }
                    }
                    assortLists = lists;
                }
                foreach (var list in assortLists)
                {
                    foreach (var root in list.Where(i => i.Tpl == tpl))
                    {
                        var tree = InventoryHelper.CloneTree(list, root.Id);
                        if (!CompleteBuild(tree)) continue;
                        foreach (var it in tree)
                            if (it.SlotId != "cartridges") it.Upd = null;
                        tree[0].ParentId = null!;
                        return tree;
                    }
                }
                Debug.PrintWarn($"no complete build of {tpl} in the assorts", "PROFILES");
                return null;
            }
            catch (Exception e)
            {
                Debug.PrintWarn("kit weapon builds: " + e.Message, "PROFILES");
                return null;
            }
        }

        /// <summary>Every part is a known template and every required slot of every part is filled.</summary>
        static bool CompleteBuild(List<Character.Item> tree)
        {
            foreach (var it in tree)
            {
                var template = InventoryHelper.GetTemplate(it.Tpl);
                if (template == null) return false;
                var slots = template.Props?.Slots;
                if (slots == null) continue;
                foreach (var slot in slots)
                    if (slot.SlotRequired && !tree.Any(c => c.ParentId == it.Id && c.SlotId == slot.Name)) return false;
            }
            return true;
        }

        /// <summary>The slot's starting kit into the character's stash (once, when the character is made in the slot).</summary>
        static void GiveKit(Character.Base c, ServerLib.Json.ServerConfig.Base.SlotUnlock u)
        {
            if (u.Kit == null || u.Kit.Count == 0 || c.Inventory?.Items == null) return;
            var added = new List<Character.Item>();
            var changed = new List<Character.Item>();
            int missing = 0;
            foreach (var k in u.Kit)
            {
                if (InventoryHelper.GetTemplate(k.Tpl) == null) { missing++; continue; }
                if (InventoryHelper.StackMax(k.Tpl) > 1)
                {
                    missing += InventoryHelper.AddStackable(c, k.Tpl, Math.Max(1, k.Count), changed, added) > 0 ? 1 : 0;
                    continue;
                }
                for (int n = 0; n < Math.Max(1, k.Count); n++)
                {
                    bool weapon = InventoryHelper.GetTemplate(k.Tpl)?.Props?.Slots?.Any(x => x.SlotRequired) == true;
                    var tree = WeaponBuild(k.Tpl);
                    if (tree == null && weapon) { missing++; continue; }
                    tree ??= new List<Character.Item> { new Character.Item { Id = InventoryHelper.NewId(), Tpl = k.Tpl } };
                    if (!InventoryHelper.PlaceInStash(c, tree, added)) missing++;
                }
            }
            Debug.PrintInfo($"{c.Info?.Nickname}: starting kit of slot level {u.Level}, {added.Count} items" + (missing > 0 ? $", {missing} not placed" : ""), "PROFILES");
        }

        public const string DefaultStash = "566abbc34bdc2d92178b4576";

        static StatsDto StatsOf(Character.Base c)
        {
            var dto = new StatsDto();
            var items = c.Stats?.OverallCounters?.Items;
            if (items == null) return dto;
            foreach (var item in items)
            {
                if (item?.Key == null || item.Key.Length == 0) continue;
                string k = string.Join("/", item.Key);
                if (k.StartsWith("KilledLevel")) dto.kills += item.Value;
                else if (k == "KilledBear" || k == "KilledUsec") dto.pmcKills += item.Value;
                else if (k == "Sessions/Pmc") dto.raids += item.Value;
                else if (k == "ExitStatus/Survived/Pmc") dto.survived += item.Value;
                else if (k == "ExitStatus/Killed/Pmc" || k == "ExitStatus/MissingInAction/Pmc") dto.deaths += item.Value;
            }
            return dto;
        }

        /// <summary>The character's profile JSON with the inventory cut down to the equipment tree and the empty root
        /// containers (the client's inventory wants them); null when it cannot be read.</summary>
        static string? LookOf(Character.Base c)
        {
            try
            {
                var root = Newtonsoft.Json.Linq.JObject.Parse(c.ToJson());
                var inv = root["Inventory"] as Newtonsoft.Json.Linq.JObject;
                var items = inv?["items"] as Newtonsoft.Json.Linq.JArray;
                string? equipment = inv?["equipment"]?.ToString();
                if (inv == null || items == null || string.IsNullOrEmpty(equipment)) return null;
                var parentOf = new Dictionary<string, string?>();
                foreach (var item in items)
                {
                    string? id = item["_id"]?.ToString();
                    if (id != null) parentOf[id] = item["parentId"]?.ToString();
                }
                var roots = new HashSet<string> { equipment };
                foreach (string key in new[] { "stash", "sortingTable", "mailTransfer" })
                {
                    string? id = inv[key]?.ToString();
                    if (!string.IsNullOrEmpty(id)) roots.Add(id);
                }
                bool Worn(string id)
                {
                    for (int depth = 0; depth < 64 && id != null; depth++)
                    {
                        if (id == equipment) return true;
                        if (!parentOf.TryGetValue(id, out var parent) || parent == null) return false;
                        id = parent;
                    }
                    return false;
                }
                var kept = new Newtonsoft.Json.Linq.JArray();
                foreach (var item in items)
                {
                    string? id = item["_id"]?.ToString();
                    if (id != null && (roots.Contains(id) || Worn(id))) kept.Add(item);
                }
                inv["items"] = kept;
                return root.ToString(Formatting.None);
            }
            catch (Exception e)
            {
                Debug.PrintWarn($"look of {c.Id}: {e.Message}", "PROFILES");
                return null;
            }
        }

        public class ListDto
        {
            public List<Entry> characters = new();

            public int max;

            public bool canCreate;

            /// <summary>(2026-12-03) Slots every account has.</summary>
            public int baseSlots;

            /// <summary>Highest level of the account's characters (what unlocks slots).</summary>
            public int bestLevel;

            /// <summary>The unlockable slots, locked or not.</summary>
            public List<SlotDto> slots = new();

            /// <summary>The tier a new character would get now: 0 = normal slot, 1.. = special, -1 = no free slot.</summary>
            public int nextTier = -1;
        }

        static int HardCap => Math.Max(1, Config?.MaxCharacters ?? 4);

        /// <summary>Characters this account may have now: the base slots plus the unlocked ones (at most the hard cap).</summary>
        static int MaxFor(int bestLevel) => Math.Min(HardCap, BaseSlots + Unlocks.Count(u => bestLevel >= u.Level));

        static string Dir(string aid) => Path.Combine("profiles", aid, "characters");

        static string StoredPath(string aid, string id) => Path.Combine(Dir(aid), id + ".json");

        static bool SafeId(string? id) => !string.IsNullOrEmpty(id) && id.IndexOfAny(new[] { '/', '\\', '.', ':' }) < 0;

        static void EnsureLoaded()
        {
            if (loaded) return;
            lock (Gate)
            {
                if (loaded) return;
                if (Directory.Exists("profiles"))
                {
                    foreach (var dir in Directory.GetDirectories("profiles"))
                    {
                        string aid = Path.GetFileName(dir);
                        string chars = Path.Combine(dir, "characters");
                        if (!Directory.Exists(chars)) continue;
                        foreach (var file in Directory.GetFiles(chars, "*.json"))
                        {
                            try
                            {
                                var c = Character.Base.FromJson(File.ReadAllText(file));
                                string? nick = c?.Info?.Nickname;
                                if (!string.IsNullOrEmpty(nick)) StoredNames[nick.Trim().ToLowerInvariant()] = aid;
                            }
                            catch (Exception e) { Debug.PrintWarn($"{file} unreadable: {e.Message}", "PROFILES"); }
                        }
                    }
                }
                loaded = true;
            }
        }

        /// <summary>The account holding a stored character with this nickname (no case), or null.</summary>
        public static string? StoredNicknameHolder(string? nickname)
        {
            if (string.IsNullOrWhiteSpace(nickname)) return null;
            EnsureLoaded();
            return StoredNames.TryGetValue(nickname.Trim().ToLowerInvariant(), out var aid) ? aid : null;
        }

        static IEnumerable<string> StoredFiles(string aid) => Directory.Exists(Dir(aid)) ? Directory.GetFiles(Dir(aid), "*.json") : Array.Empty<string>();

        static Entry EntryOf(Character.Base c, bool active, string file, SlotsFile slots)
        {
            int tier = (c.Id != null && slots.tiers.TryGetValue(c.Id, out var t)) ? t : 0;
            return new Entry
            {
                tier = tier,
                main = c.Id != null && c.Id == slots.main,
                perks = tier > 0 ? PerksOf(tier) : null,
                stats = StatsOf(c),
                id = c.Id ?? "",
                nickname = c.Info?.Nickname ?? "",
                side = c.Info?.Side ?? "",
                level = c.Info?.Level ?? 0,
                experience = c.Info?.Experience ?? 0,
                active = active,
                tutorialPending = TutorialController.IsPending(c.Aid ?? "", c.Id),
                lastPlayed = File.Exists(file) ? new DateTimeOffset(File.GetLastWriteTimeUtc(file)).ToUnixTimeSeconds() : 0,
                look = LookOf(c)
            };
        }

        /// <summary>The account's characters: (character, active, its file).</summary>
        static List<(Character.Base c, bool active, string file)> All(string aid)
        {
            var list = new List<(Character.Base, bool, string)>();
            var active = CharacterController.GetCharacter(aid);
            if (active != null) list.Add((active, true, SaveHandler.GetCharacterPath(aid)));
            foreach (var file in StoredFiles(aid))
            {
                try
                {
                    var c = Character.Base.FromJson(File.ReadAllText(file));
                    if (c != null)
                    {
                        if (string.IsNullOrEmpty(c.Aid)) c.Aid = aid;
                        list.Add((c, false, file));
                    }
                }
                catch (Exception e) { Debug.PrintWarn($"{file} unreadable: {e.Message}", "PROFILES"); }
            }
            return list;
        }

        /// <summary>The tier the next new character would get: 0 while base slots are free, else the lowest unlocked
        /// unused tier; -1 when none (or the hard cap is reached).</summary>
        static int NextTier(int count, int bestLevel, SlotsFile slots)
        {
            if (count >= MaxFor(bestLevel)) return -1;
            int normal = slots.tiers.Values.Count(t => t == 0);
            int untracked = Math.Max(0, count - slots.tiers.Count);
            if (normal + untracked < BaseSlots) return 0;
            var used = new HashSet<int>(slots.tiers.Values);
            var list = Unlocks;
            for (int i = 0; i < list.Count; i++)
                if (bestLevel >= list[i].Level && !used.Contains(i + 1)) return i + 1;
            return -1;
        }

        public static ListDto List(string aid)
        {
            lock (Gate)
            {
                var all = All(aid);
                var slots = Track(aid, all);
                int best = all.Count == 0 ? 0 : all.Max(x => x.c.Info?.Level ?? 0);
                var dto = new ListDto { max = MaxFor(best), baseSlots = BaseSlots, bestLevel = best };
                foreach (var (c, active, file) in all) dto.characters.Add(EntryOf(c, active, file, slots));
                var list = Unlocks;
                for (int i = 0; i < list.Count; i++)
                {
                    string? usedBy = slots.tiers.Where(p => p.Value == i + 1).Select(p => p.Key).FirstOrDefault();
                    dto.slots.Add(new SlotDto { tier = i + 1, level = list[i].Level, unlocked = best >= list[i].Level, usedBy = usedBy, perks = PerksOf(i + 1) });
                }
                dto.nextTier = NextTier(all.Count, best, slots);
                dto.canCreate = dto.nextTier >= 0;
                return dto;
            }
        }

        /// <summary>Keeps slots.json in step with the characters: unknown ones get a tier (the active one the pending
        /// tier, if New set one; others 0), gone ones are dropped, a gone main is cleared.</summary>
        static SlotsFile Track(string aid, List<(Character.Base c, bool active, string file)> all)
        {
            var slots = Slots(aid);
            bool changed = false;
            var ids = new HashSet<string>(all.Where(x => x.c.Id != null).Select(x => x.c.Id));
            foreach (var (c, active, _) in all)
            {
                if (c.Id == null || slots.tiers.ContainsKey(c.Id)) continue;
                int tier = active && slots.pendingTier > 0 ? slots.pendingTier : 0;
                if (active && slots.pendingTier > 0) slots.pendingTier = 0;
                slots.tiers[c.Id] = tier;
                changed = true;
                if (tier > 0)
                {
                    Debug.PrintInfo($"{aid}: {c.Info?.Nickname} ({c.Id}) is a special character (slot {tier})", "PROFILES");
                    var unlock = UnlockOf(tier);
                    if (active && unlock != null)
                    {
                        ApplyPerks(c, tier);
                        GiveKit(c, unlock);
                        SaveHandler.SaveCharacter(aid, c);
                    }
                }
            }
            foreach (var gone in slots.tiers.Keys.Where(k => !ids.Contains(k)).ToList())
            {
                slots.tiers.Remove(gone);
                changed = true;
            }
            if (slots.main != null && !ids.Contains(slots.main))
            {
                slots.main = null;
                changed = true;
            }
            if (changed) SaveSlots(aid, slots);
            return slots;
        }

        /// <summary>Called when the game loads the active character (/client/game/profile/list): tracks it and applies its
        /// slot's perks (stash template, energy / hydration maximum). True when the character changed (the caller saves).</summary>
        public static bool Sync(string aid, Character.Base active)
        {
            lock (Gate)
            {
                var slots = Track(aid, All(aid));
                int tier = (active.Id != null && slots.tiers.TryGetValue(active.Id, out var t)) ? t : 0;
                return ApplyPerks(active, tier);
            }
        }

        /// <summary>Perks of the active character for the client (stamina is applied in the game).</summary>
        public static PerksDto ActivePerks(string aid)
        {
            var active = CharacterController.GetCharacter(aid);
            if (active?.Id == null) return new PerksDto();
            var slots = Slots(aid);
            return slots.tiers.TryGetValue(active.Id, out var tier) ? PerksOf(tier) : new PerksDto();
        }

        public class CreationDto
        {
            public int tier;
            public bool golden;
            public bool canSkip;
        }

        /// <summary>(2026-12-03) For the character creation screen: the slot the next character takes (New's pending tier)
        /// and whether the account may skip the tutorial.</summary>
        public static CreationDto Creation(string aid)
        {
            int tier;
            lock (Gate) tier = Slots(aid).pendingTier;
            return new CreationDto { tier = tier, golden = UnlockOf(tier)?.Golden == true, canSkip = TutorialController.CanSkipNew(aid) };
        }

        /// <summary>(2026-12-03) The character being created takes the golden slot (its look may use golden parts).</summary>
        public static bool PendingGolden(string aid)
        {
            int tier;
            lock (Gate) tier = Slots(aid).pendingTier;
            return UnlockOf(tier)?.Golden == true;
        }

        static string StashTemplateFor(int extraRows) => extraRows <= 0 ? DefaultStash : "6c1a5100000000000000b" + (100 + extraRows).ToString("000");

        static bool ApplyPerks(Character.Base c, int tier)
        {
            bool changed = false;
            var perks = PerksOf(tier);
            // stash: the template with the slot's extra rows; a normal character keeps (or gets back) the default one
            var stash = c.Inventory?.Items?.FirstOrDefault(i => i.Id == c.Inventory.Stash);
            if (stash != null)
            {
                bool perkStash = stash.Tpl != null && stash.Tpl.StartsWith("6c1a5100000000000000b");
                string want = StashTemplateFor(perks.stashRows);
                if (tier == 0 && !perkStash) want = stash.Tpl ?? DefaultStash;
                if (stash.Tpl != want)
                {
                    if (InventoryHelper.GetTemplate(want) == null)
                        Debug.PrintWarn($"stash template {want} missing in items.json; {c.Info?.Nickname} keeps its stash", "PROFILES");
                    else
                    {
                        stash.Tpl = want;
                        changed = true;
                    }
                }
            }
            if (tier > 0 && c.Health != null)
            {
                changed |= RaiseMax(c.Health.EnergyLimitedValue, perks.energy);
                changed |= RaiseMax(c.Health.HydrationLimitedValue, perks.hydration);
            }
            return changed;
        }

        // ---- 0.5.0 (2026-12-03) admin character editor (AdminCharacterController) ----

        /// <summary>The account's characters (active one first): (character, active, its file).</summary>
        public static List<(Character.Base c, bool active, string file)> AllOf(string aid) => All(aid);

        /// <summary>Number of unlockable slot tiers (1..n).</summary>
        public static int TierCount => Unlocks.Count;

        /// <summary>The tier is the golden slot.</summary>
        public static bool TierGolden(int tier) => UnlockOf(tier)?.Golden == true;

        /// <summary>Moves a character to another slot tier (0 = normal) and applies the tier's perks to it; the caller
        /// saves the character.</summary>
        public static void SetTier(string aid, Character.Base c, int tier)
        {
            if (c.Id == null) return;
            var slots = Slots(aid);
            if (tier <= 0) slots.tiers.Remove(c.Id);
            else slots.tiers[c.Id] = tier;
            SaveSlots(aid, slots);
            MainCache.TryRemove(aid, out _);
            ApplyPerks(c, Math.Max(0, tier));
        }

        /// <summary>(2026-12-03, group screen line-up) the look of the character with this profile id (the CHARACTERS
        /// screen's profile JSON: what it wears, no stash), or null.</summary>
        public static string? LookOfProfile(string? profileId)
        {
            var c = CharacterController.FindByProfileId(profileId);
            return c == null ? null : LookOf(c);
        }

        /// <summary>Writes a stored (inactive) character back to its file.</summary>
        public static void SaveStored(string aid, Character.Base c)
        {
            if (c.Id == null) return;
            Directory.CreateDirectory(Dir(aid));
            File.WriteAllText(StoredPath(aid, c.Id), c.ToJson());
            MainCache.TryRemove(aid, out _);
        }

        /// <summary>Maximum = 100 + percent (the game clamps the maximum to MaxTopThreshold, which is raised with it).</summary>
        static bool RaiseMax(Character.EnergyLimitedValue? value, int percent)
        {
            if (value?.CurrAndMaxValue == null || percent <= 0) return false;
            int want = (int)Math.Round(100 * (1 + percent / 100.0));
            bool changed = false;
            if (value.CurrAndMaxValue.MaxValue < want) { value.CurrAndMaxValue.MaxValue = want; changed = true; }
            if (value.MaxTopThreshold < want) { value.MaxTopThreshold = want; changed = true; }
            return changed;
        }

        /// <summary>Sets the account's main character (its name and stats are what other players see).</summary>
        public static string? SetMain(string aid, string? id)
        {
            if (!SafeId(id)) return "Unknown character.";
            lock (Gate)
            {
                var all = All(aid);
                if (!all.Any(x => x.c.Id == id)) return "Unknown character.";
                var slots = Track(aid, all);
                slots.main = id;
                SaveSlots(aid, slots);
                MainCache.TryRemove(aid, out _);
            }
            CharacterController.Reindex(aid);
            Debug.PrintInfo($"{aid}: main character is now {id}", "PROFILES");
            return null;
        }

        /// <summary>The stored character set as main, or null when the main is the active one (or none is set).</summary>
        static Character.Base? StoredMain(string aid)
        {
            if (string.IsNullOrEmpty(aid)) return null;
            string? main = Slots(aid).main;
            if (main == null) return null;
            string file = StoredPath(aid, main);
            if (!File.Exists(file)) return null;
            DateTime time = File.GetLastWriteTimeUtc(file);
            if (MainCache.TryGetValue(aid, out var cached) && cached.id == main && cached.time == time) return cached.c;
            try
            {
                var c = Character.Base.FromJson(File.ReadAllText(file));
                if (c == null) return null;
                if (string.IsNullOrEmpty(c.Aid)) c.Aid = aid;
                MainCache[aid] = (main, time, c);
                return c;
            }
            catch (Exception e)
            {
                Debug.PrintWarn($"main of {aid} unreadable: {e.Message}", "PROFILES");
                return null;
            }
        }

        /// <summary>What other players see of the account when its main character is not the one being played.</summary>
        public static bool TryPublic(string aid, out string nickname, out string side, out int level)
        {
            nickname = ""; side = ""; level = 0;
            var c = StoredMain(aid);
            if (c?.Info == null) return false;
            nickname = c.Info.Nickname ?? ""; side = c.Info.Side ?? ""; level = c.Info.Level;
            return true;
        }

        /// <summary>The character other players see (stats in clans, leaderboards): the main one, else the active one.</summary>
        public static Character.Base? PublicCharacter(string aid) => StoredMain(aid) ?? CharacterController.GetCharacter(aid);

        static string? Busy(string aid)
        {
            var (_, notInMatch) = MatchController.GetMatch(aid);
            return notInMatch ? null : "Leave the raid or the raid queue first.";
        }

        /// <summary>The active character tidied and moved to the stored characters; the account has none after this.</summary>
        static void StoreActive(string aid)
        {
            var current = CharacterController.GetCharacter(aid);
            if (current == null) return;
            TutorialController.MigrateLegacy(aid);
            try { ClanController.EnsureStash(aid, current); } catch (Exception e) { Debug.PrintError("clan stash: " + e.Message, "PROFILES"); }
            try { DialogueController.ReturnTransfer(aid, current, null); } catch (Exception e) { Debug.PrintError("mail transfer: " + e.Message, "PROFILES"); }
            Directory.CreateDirectory(Dir(aid));
            File.WriteAllText(StoredPath(aid, current.Id), current.ToJson());
            string path = SaveHandler.GetCharacterPath(aid);
            if (File.Exists(path)) File.Delete(path);
            CharacterController.Forget(aid);
            string? nick = current.Info?.Nickname;
            if (!string.IsNullOrEmpty(nick))
            {
                EnsureLoaded();
                StoredNames[nick.Trim().ToLowerInvariant()] = aid;
            }
            Debug.PrintInfo($"{aid}: character {nick} ({current.Id}) stored", "PROFILES");
        }

        public static string? Switch(string aid, string? id)
        {
            if (!SafeId(id)) return "Unknown character.";
            lock (Gate)
            {
                string? busy = Busy(aid);
                if (busy != null) return busy;
                var active = CharacterController.GetCharacter(aid);
                if (active != null && active.Id == id) return null;
                string stored = StoredPath(aid, id!);
                if (!File.Exists(stored)) return "Unknown character.";
                Character.Base? chosen;
                try { chosen = Character.Base.FromJson(File.ReadAllText(stored)); }
                catch (Exception e) { return "The character could not be read: " + e.Message; }
                if (chosen == null) return "The character could not be read.";
                StoreActive(aid);
                chosen.Aid = aid;
                SaveHandler.SaveCharacter(aid, chosen);
                File.Delete(stored);
                string? nick = chosen.Info?.Nickname;
                if (!string.IsNullOrEmpty(nick)) StoredNames.TryRemove(nick.Trim().ToLowerInvariant(), out _);
                CharacterController.Reload(aid);
                MainCache.TryRemove(aid, out _);
                CharacterController.Reindex(aid);
                Debug.PrintInfo($"{aid}: switched to {nick} ({chosen.Id})", "PROFILES");
                return null;
            }
        }

        /// <summary>Stores the active character so the client creates a new one (its character creation runs when the
        /// account has none).</summary>
        public static string? New(string aid)
        {
            lock (Gate)
            {
                string? busy = Busy(aid);
                if (busy != null) return busy;
                var all = All(aid);
                var slots = Track(aid, all);
                int best = all.Count == 0 ? 0 : all.Max(x => x.c.Info?.Level ?? 0);
                int tier = NextTier(all.Count, best, slots);
                if (tier < 0)
                {
                    var next = Unlocks.Where(u => best < u.Level).OrderBy(u => u.Level).FirstOrDefault();
                    return next != null && all.Count < HardCap
                        ? $"Reach level {next.Level} with any character to unlock another slot."
                        : $"At most {MaxFor(best)} characters per account on this server.";
                }
                slots.pendingTier = tier;
                SaveSlots(aid, slots);
                StoreActive(aid);
                return null;
            }
        }

        /// <summary>A stored character deleted (kept in characters/deleted for the server owner). The active one cannot be.</summary>
        public static string? Delete(string aid, string? id)
        {
            if (!SafeId(id)) return "Unknown character.";
            lock (Gate)
            {
                var active = CharacterController.GetCharacter(aid);
                if (active != null && active.Id == id) return "Switch to another character before deleting this one.";
                string stored = StoredPath(aid, id!);
                if (!File.Exists(stored)) return "Unknown character.";
                string? nick = null;
                try { nick = Character.Base.FromJson(File.ReadAllText(stored))?.Info?.Nickname; } catch (Exception) { }
                string bin = Path.Combine(Dir(aid), "deleted");
                Directory.CreateDirectory(bin);
                File.Move(stored, Path.Combine(bin, id + "_" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + ".json"));
                if (!string.IsNullOrEmpty(nick)) StoredNames.TryRemove(nick.Trim().ToLowerInvariant(), out _);
                Track(aid, All(aid));
                MainCache.TryRemove(aid, out _);
                Debug.PrintInfo($"{aid}: character {nick} ({id}) deleted", "PROFILES");
                return null;
            }
        }
    }
}
