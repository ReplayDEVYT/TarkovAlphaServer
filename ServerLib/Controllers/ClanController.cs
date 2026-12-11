using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Handlers;
using ServerLib.Json.Classes;
using ServerLib.Utilities;
using ServerLib.Utilities.Helpers;

namespace ServerLib.Controllers
{
    /// <summary>
    /// 0.5.0 (2026-12-01, user: "A new option next to mail, CLANS ... similarly to Contract Wars, where players will have
    /// special clan identifiers and can progress as a group"). Store: clans/clans.json (locked, written atomically).
    ///
    /// - A clan has a name, a tag ([TAG], 2..5 letters/digits, unique), an owner, officers and members, a level from its
    ///   XP (the members' raid experience; server.json clans.levels: member limit, stash rows, XP share).
    /// - Creating needs player level clans.createLevel and costs clans.createCost roubles (items/moving "ClanCreate", so
    ///   the money leaves the stash like a purchase). Members join by invitation (owner / officers invite; it expires).
    /// - Raid experience: every other member gets the level's share (default 10%) of what a member earned in a raid
    ///   (GameProfile.Save -> OnRaidExperience); the clan chat says who got what. The share is added on the server; the
    ///   client learns it with its next profile load, until then it is "pending" and added to the next raid result
    ///   (which carries the client's own total).
    /// - Clan chat: a managed group chat (DialogueController.ClanChat*), its members follow the clan.
    /// - Clan stash: the items live in the clan's store. A member opens it ("ClanStashOpen"): the items are put into the
    ///   member's clanStash root (one member at a time); "ClanStashClose" (or logout / idle / login after a crash) puts
    ///   what is there back into the store. Anyone may put items in; taking out needs owner / officer, or "members may
    ///   take" (clan setting). Off server-wide with clans.stash, per clan with the stash setting. Every move is logged.
    /// - Matchmaking: the group panel lists online clan members (OnlineMembers); GroupController.SendClanInvite invites
    ///   one even when not on the map screen, with a push (clan event "group_invite") whose JOIN opens that map.
    /// </summary>
    public static class ClanController
    {
        public const string Owner = "owner", Officer = "officer", Member = "member";

        // one stash root template per row count (items.json, 10 columns, node Stash like the sorting table)
        public static readonly int[] StashRows = { 8, 12, 16, 22, 30 };
        public static string StashTemplate(int rows)
        {
            int pick = StashRows[0];
            foreach (int r in StashRows) if (r <= rows) pick = r;
            return "6c1a5000000000000000a0" + pick.ToString("00");
        }

        public class ClanMember
        {
            public string aid = "";
            public string rank = Member;
            public long joined;
            /// <summary>Raid experience this member earned while in the clan (= what they added to the clan's XP).</summary>
            public long xpEarned;
            /// <summary>Experience this member received from the others' raids.</summary>
            public long xpReceived;
        }

        public class ClanInvite
        {
            public string aid = "";
            public string by = "";
            public long dt;
        }

        public class ClanLogEntry
        {
            public long dt;
            public string text = "";
        }

        public class Clan
        {
            public string _id = "";
            public string name = "";
            public string tag = "";
            public string owner = "";
            public long created;
            public long xp;
            public List<ClanMember> members = new();
            public List<ClanInvite> invites = new();
            public string chatId = "";
            /// <summary>2026-12-02: the clan's motto (owner / officers, at most 120 characters).</summary>
            public string motto = "";
            public bool stashEnabled = true;
            public bool membersMayTake;
            /// <summary>Stored stash items; roots have parentId = stashRoot.</summary>
            public List<Character.Item> stash = new();
            public string stashRoot = "";
            public List<ClanLogEntry> log = new();
            [JsonIgnore] public string? stashUser;
            [JsonIgnore] public long stashTouched;
        }

        class Store
        {
            public Dictionary<string, Clan> clans = new();
            /// <summary>Clan XP added on the server that the account's client has not loaded yet.</summary>
            public Dictionary<string, int> pendingXp = new();
        }

        static readonly object Gate = new();
        static Store store = new();
        static bool loaded;
        static readonly Dictionary<string, string> TagByAid = new();

        static ServerLib.Json.ServerConfig.Base.ClansConfig Cfg => ConfigController.Configs.Server?.Clans ?? new();
        static long Now => TimeHelper.UnixTimeNow_Int();
        static string StorePath => Path.Combine("clans", "clans.json");
        static JsonSerializerSettings FileSettings => Character.Converter.Settings;

        public static bool Enabled => Cfg.Enabled;

        // ------------------------------------------------------------------------------------------ store

        static void EnsureLoaded()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                if (File.Exists(StorePath))
                    store = JsonConvert.DeserializeObject<Store>(File.ReadAllText(StorePath), FileSettings) ?? new Store();
            }
            catch (Exception e)
            {
                Debug.PrintError("clans/clans.json unreadable (" + e.Message + "); a backup is kept as clans.json.bad", "CLANS");
                try { File.Copy(StorePath, StorePath + ".bad", true); } catch { }
                store = new Store();
            }
            RebuildTags();
        }

        static void Save()
        {
            try
            {
                Directory.CreateDirectory("clans");
                string tmp = StorePath + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(store, Formatting.Indented, FileSettings));
                File.Move(tmp, StorePath, true);
            }
            catch (Exception e) { Debug.PrintError("clans not saved: " + e.Message, "CLANS"); }
            RebuildTags();
        }

        static void RebuildTags()
        {
            lock (TagByAid)
            {
                TagByAid.Clear();
                foreach (var c in store.clans.Values)
                    foreach (var m in c.members) TagByAid[m.aid] = c.tag;
            }
        }

        /// <summary>The account's clan tag ("" = none). Never takes the store's lock: the chat calls it holding its own lock
        /// while clans call the chat holding theirs. Before the store is loaded it starts the load and answers "".</summary>
        public static string TagOf(string aid)
        {
            if (string.IsNullOrEmpty(aid)) return "";
            if (!loaded)
            {
                ThreadPool.QueueUserWorkItem(_ => { lock (Gate) EnsureLoaded(); });
                return "";
            }
            lock (TagByAid) return TagByAid.TryGetValue(aid, out var t) ? t : "";
        }

        /// <summary>Loads the store (server start).</summary>
        public static void Init()
        {
            lock (Gate) EnsureLoaded();
        }

        static Clan? ClanOf(string aid) => store.clans.Values.FirstOrDefault(c => c.members.Any(m => m.aid == aid));

        static ClanMember? MemberOf(Clan c, string aid) => c.members.FirstOrDefault(m => m.aid == aid);

        static string NameOf(string aid) => CharacterController.TryInfo(aid, out var nick, out _, out _) && !string.IsNullOrEmpty(nick) ? nick : aid;

        static int PlayerLevel(string aid) => CharacterController.TryInfo(aid, out _, out _, out var level) ? level : 0;

        static int LevelIndex(Clan c)
        {
            var levels = Cfg.Levels;
            int i = 0;
            for (int n = 0; n < levels.Count; n++) if (c.xp >= levels[n].Xp) i = n;
            return i;
        }

        static ServerLib.Json.ServerConfig.Base.ClanLevel LevelOf(Clan c)
        {
            var levels = Cfg.Levels;
            return levels.Count == 0 ? new ServerLib.Json.ServerConfig.Base.ClanLevel() : levels[LevelIndex(c)];
        }

        static bool IsOfficer(ClanMember? m) => m != null && (m.rank == Owner || m.rank == Officer);

        static bool CanTake(Clan c, string aid)
        {
            var m = MemberOf(c, aid);
            return m != null && (IsOfficer(m) || c.membersMayTake);
        }

        static void Log(Clan c, string text)
        {
            c.log.Add(new ClanLogEntry { dt = Now, text = text });
            int max = Math.Max(20, Cfg.LogSize);
            if (c.log.Count > max) c.log.RemoveRange(0, c.log.Count - max);
            Debug.PrintInfo($"[{c.tag}] {text}", "CLANS");
        }

        /// <summary>A line by SYSTEM in the clan chat.</summary>
        static void Say(Clan c, string text)
        {
            if (!string.IsNullOrEmpty(c.chatId))
            {
                try { DialogueController.PostSystem(c.chatId, text); }
                catch (Exception e) { Debug.PrintWarn("clan chat: " + e.Message, "CLANS"); }
            }
        }

        static void Push(string aid, string kind, string from, string text, string extra = "")
        {
            NotifierController.SendChat(aid, new JObject
            {
                ["type"] = "clan_event", ["dialogId"] = kind, ["msgId"] = extra, ["from"] = from, ["name"] = NameOf(from),
                ["category"] = "0", ["text"] = text
            });
        }

        static void PushClan(Clan c, string kind, string from, string text, string? except = null)
        {
            foreach (var m in c.members) if (m.aid != except) Push(m.aid, kind, from, text);
        }

        static void SyncChat(Clan c)
        {
            try { c.chatId = DialogueController.ClanChat(c.chatId, "[" + c.tag + "] " + c.name, c.owner, c.members.Select(m => m.aid).ToList()); }
            catch (Exception e) { Debug.PrintWarn("clan chat sync: " + e.Message, "CLANS"); }
        }

        static void Expire(Clan c)
        {
            long limit = Math.Max(1, Cfg.InviteHours) * 3600L;
            c.invites.RemoveAll(i => Now - i.dt > limit);
            if (c.stashUser != null && Now - c.stashTouched > Math.Max(1, Cfg.StashIdleMinutes) * 60L)
                ReleaseStash(c, c.stashUser, null, "idle");
        }

        // ------------------------------------------------------------------------------------------ DTOs

        public class MemberDto
        {
            public string aid = "";
            public string name = "";
            public string side = "";
            public int level;
            public string rank = "";
            public bool online;
            public long joined;
            public long xpEarned;
            public long xpReceived;
            // 2026-12-02 (user: "Clans should have leaderboards to compare player stats"): from the character's
            // OverallCounters (PMC raids)
            public long raids;
            public long survived;
            public long deaths;
            public long kills;
            public long pmcKills;
            public long headshots;
            public long experience;
        }

        /// <summary>One clan in the clans leaderboard.</summary>
        public class BoardDto
        {
            public int place;
            public string _id = "";
            public string tag = "";
            public string name = "";
            public int level;
            public long xp;
            public int members;
            public string leader = "";
            public bool mine;
        }

        public class ClanDto
        {
            public string _id = "";
            public string name = "";
            public string tag = "";
            public string owner = "";
            public string myRank = "";
            public int level;
            public long xp;
            public long levelXp;
            public long nextXp;
            public int maxMembers;
            public int stashRows;
            public double xpShare;
            public int nextMaxMembers;
            public int nextStashRows;
            public double nextXpShare;
            public bool maxLevel;
            public List<MemberDto> members = new();
            public bool stashServer;
            public bool stashEnabled;
            public bool membersMayTake;
            public bool canTake;
            public string stashUser = "";
            public string chatId = "";
            public List<string> invited = new();
            public string motto = "";
            /// <summary>Rank among the server's clans by XP (1 = first).</summary>
            public int place;
            public int clans;
            public int officers;
            public long created;
        }

        public class InviteDto
        {
            public string clanId = "";
            public string name = "";
            public string tag = "";
            public int level;
            public int members;
            public string by = "";
            public long dt;
        }

        public class InfoDto
        {
            public bool enabled;
            public bool inClan;
            public ClanDto? clan;
            public List<InviteDto> invites = new();
            public int createLevel;
            public int createCost;
            public int tagMin;
            public int tagMax;
            public int myLevel;
        }

        static ClanDto ToDto(Clan c, string reader)
        {
            int index = LevelIndex(c);
            var levels = Cfg.Levels;
            var lv = LevelOf(c);
            var next = index + 1 < levels.Count ? levels[index + 1] : null;
            var dto = new ClanDto
            {
                _id = c._id, name = c.name, tag = c.tag, owner = c.owner, myRank = MemberOf(c, reader)?.rank ?? "",
                level = index + 1, xp = c.xp, levelXp = lv.Xp, nextXp = next?.Xp ?? lv.Xp, maxLevel = next == null,
                maxMembers = lv.MaxMembers, stashRows = lv.StashRows, xpShare = lv.XpShare,
                nextMaxMembers = next?.MaxMembers ?? lv.MaxMembers, nextStashRows = next?.StashRows ?? lv.StashRows,
                nextXpShare = next?.XpShare ?? lv.XpShare,
                stashServer = Cfg.Stash, stashEnabled = c.stashEnabled, membersMayTake = c.membersMayTake,
                canTake = CanTake(c, reader), stashUser = c.stashUser != null ? NameOf(c.stashUser) : "", chatId = c.chatId,
                invited = c.invites.Select(i => NameOf(i.aid)).ToList(),
                motto = c.motto ?? "", place = PlaceOf(c), clans = store.clans.Count,
                officers = c.members.Count(m => m.rank == Officer), created = c.created
            };
            foreach (var m in c.members.OrderBy(m => m.rank == Owner ? 0 : m.rank == Officer ? 1 : 2).ThenBy(m => NameOf(m.aid), StringComparer.OrdinalIgnoreCase))
            {
                CharacterController.TryInfo(m.aid, out var nick, out var side, out var level);
                var member = new MemberDto
                {
                    aid = m.aid, name = string.IsNullOrEmpty(nick) ? m.aid : nick, side = side ?? "", level = level, rank = m.rank,
                    online = NotifierController.ChatOnline(m.aid), joined = m.joined, xpEarned = m.xpEarned, xpReceived = m.xpReceived
                };
                FillStats(member, ProfilesController.PublicCharacter(m.aid)); // 2026-12-03: the main character's stats
                dto.members.Add(member);
            }
            return dto;
        }

        static string Json(object o) => JsonConvert.SerializeObject(o, Formatting.None);

        /// <summary>Raid statistics from the character's OverallCounters (the game's own counters, PMC raids).</summary>
        static void FillStats(MemberDto dto, Character.Base? ch)
        {
            if (ch?.Info != null)
            {
                dto.experience = ch.Info.Experience;
                dto.level = QuestController.LevelFor(ch.Info.Experience);
            }
            var items = ch?.Stats?.OverallCounters?.Items;
            if (items == null) return;
            foreach (var item in items)
            {
                if (item?.Key == null || item.Key.Length == 0) continue;
                string k = string.Join("/", item.Key);
                if (k.StartsWith("KilledLevel")) dto.kills += item.Value;
                else if (k == "KilledBear" || k == "KilledUsec") dto.pmcKills += item.Value;
                else if (k == "Sessions/Pmc") dto.raids += item.Value;
                else if (k == "ExitStatus/Survived/Pmc") dto.survived += item.Value;
                else if (k == "ExitStatus/Killed/Pmc" || k == "ExitStatus/MissingInAction/Pmc") dto.deaths += item.Value;
                else if (k == "HeadShots") dto.headshots += item.Value;
            }
        }

        /// <summary>The clan's place among the server's clans by XP (ties: older clan first).</summary>
        static int PlaceOf(Clan c)
        {
            int place = 1;
            foreach (var other in store.clans.Values)
                if (other != c && (other.xp > c.xp || (other.xp == c.xp && other.created < c.created))) place++;
            return place;
        }

        /// <summary>/client/clan/leaderboard: every clan of the server by XP (top 100).</summary>
        public static string Board(string aid)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var mine = ClanOf(aid);
                var list = new List<BoardDto>();
                int place = 0;
                foreach (var c in store.clans.Values.OrderByDescending(c => c.xp).ThenBy(c => c.created).Take(100))
                {
                    list.Add(new BoardDto
                    {
                        place = ++place, _id = c._id, tag = c.tag, name = c.name, level = LevelIndex(c) + 1, xp = c.xp,
                        members = c.members.Count, leader = NameOf(c.owner), mine = c == mine
                    });
                }
                return Json(list);
            }
        }

        /// <summary>Owner / officers set the motto (shown under the clan's name).</summary>
        public static string? SetMotto(string aid, string? motto)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var c = ClanOf(aid);
                if (c == null) return "You are not in a clan.";
                if (!IsOfficer(MemberOf(c, aid))) return "Only the owner and officers can change the motto.";
                string text = (motto ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (text.Length > 120) text = text.Substring(0, 120);
                c.motto = text;
                Log(c, $"{NameOf(aid)} changed the motto");
                Save();
                PushClan(c, "update", aid, "", aid);
                return null;
            }
        }

        // ------------------------------------------------------------------------------------------ requests

        /// <summary>/client/clan/info: the player's clan (or the invitations and what creating needs).</summary>
        public static string Info(string aid)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var dto = new InfoDto
                {
                    enabled = Cfg.Enabled, createLevel = Cfg.CreateLevel, createCost = Cfg.CreateCost,
                    tagMin = Cfg.TagMinLength, tagMax = Cfg.TagMaxLength,
                    // the character itself (the index's level can lag behind the stored experience)
                    myLevel = QuestController.LevelFor(CharacterController.GetCharacter(aid)?.Info?.Experience ?? 0)
                };
                if (!Cfg.Enabled) return Json(dto);
                foreach (var c in store.clans.Values) Expire(c);
                var mine = ClanOf(aid);
                if (mine != null)
                {
                    dto.inClan = true;
                    dto.clan = ToDto(mine, aid);
                }
                else
                {
                    foreach (var c in store.clans.Values)
                    {
                        var inv = c.invites.FirstOrDefault(i => i.aid == aid);
                        if (inv != null)
                            dto.invites.Add(new InviteDto { clanId = c._id, name = c.name, tag = c.tag, level = LevelIndex(c) + 1, members = c.members.Count, by = NameOf(inv.by), dt = inv.dt });
                    }
                }
                return Json(dto);
            }
        }

        /// <summary>/client/clan/log: the clan's log, newest first.</summary>
        public static string LogOf(string aid, out string? error)
        {
            lock (Gate)
            {
                EnsureLoaded();
                error = null;
                var c = ClanOf(aid);
                if (c == null) { error = "You are not in a clan."; return "[]"; }
                return Json(Enumerable.Reverse(c.log).ToList());
            }
        }

        static string? CheckName(string name)
        {
            if (name.Length < 3 || name.Length > 24) return "The clan name must be 3 to 24 characters.";
            if (!name.All(ch => char.IsLetterOrDigit(ch) || ch == ' ' || ch == '-' || ch == '_' || ch == '.')) return "The clan name may only hold letters, digits, spaces, '-', '_' and '.'.";
            return null;
        }

        static string? CheckTag(string tag)
        {
            if (tag.Length < Cfg.TagMinLength || tag.Length > Cfg.TagMaxLength) return $"The tag must be {Cfg.TagMinLength} to {Cfg.TagMaxLength} letters or digits.";
            if (!tag.All(ch => (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9'))) return "The tag may only hold the letters A-Z and digits.";
            return null;
        }

        /// <summary>items/moving "ClanCreate" {name, tag}: needs the level, takes the fee from the stash.</summary>
        public static void Create(string aid, Character.Base ch, JToken a, ItemController.MoveItems result)
        {
            string name = (a["name"]?.ToString() ?? "").Trim();
            string tag = (a["tag"]?.ToString() ?? "").Trim().ToUpperInvariant();
            lock (Gate)
            {
                EnsureLoaded();
                if (!Cfg.Enabled) { ItemController.Fail(228, "Clans are off on this server."); return; }
                if (ClanOf(aid) != null) { ItemController.Fail(228, "You are already in a clan."); return; }
                int level = QuestController.LevelFor(ch.Info?.Experience ?? 0);
                if (level < Cfg.CreateLevel) { ItemController.Fail(228, $"Creating a clan needs level {Cfg.CreateLevel}."); return; }
                string? bad = CheckName(name) ?? CheckTag(tag);
                if (bad != null) { ItemController.Fail(228, bad); return; }
                if (store.clans.Values.Any(c => string.Equals(c.tag, tag, StringComparison.OrdinalIgnoreCase))) { ItemController.Fail(228, "That tag is taken."); return; }
                if (store.clans.Values.Any(c => string.Equals(c.name, name, StringComparison.OrdinalIgnoreCase))) { ItemController.Fail(228, "That name is taken."); return; }
                if (Cfg.CreateCost > 0 && !TakeRoubles(ch, Cfg.CreateCost, result))
                {
                    ItemController.Fail(228, $"Creating a clan costs {Cfg.CreateCost:N0} roubles (in your stash).");
                    return;
                }
                var clan = new Clan { _id = "c" + InventoryHelper.NewId(), name = name, tag = tag, owner = aid, created = Now, stashRoot = InventoryHelper.NewId() };
                clan.members.Add(new ClanMember { aid = aid, rank = Owner, joined = Now });
                foreach (var other in store.clans.Values) other.invites.RemoveAll(i => i.aid == aid);
                store.clans[clan._id] = clan;
                SyncChat(clan);
                Log(clan, $"{NameOf(aid)} created the clan [{tag}] {name}");
                Save();
                Say(clan, $"Clan [{tag}] {name} created by {NameOf(aid)}.");
            }
        }

        /// <summary>Takes roubles from stacks in the stash (largest first is not needed: any order). False = not enough.</summary>
        static bool TakeRoubles(Character.Base ch, int amount, ItemController.MoveItems result)
        {
            var items = ch.Inventory?.Items;
            if (items == null) return false;
            var byId = items.Where(i => i?.Id != null).GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
            string stash = ch.Inventory!.Stash ?? "";
            bool InStash(Character.Item it)
            {
                string? p = it.ParentId;
                for (int guard = 0; p != null && guard < 64; guard++)
                {
                    if (p == stash) return true;
                    p = byId.TryGetValue(p, out var up) ? up.ParentId : null;
                }
                return false;
            }
            var stacks = items.Where(i => i != null && i.Tpl == InventoryHelper.RoublesTpl && InStash(i)).ToList();
            long have = stacks.Sum(i => (long)Math.Max(1, i.Upd?.StackObjectsCount ?? 1));
            if (have < amount) return false;
            int left = amount;
            foreach (var it in stacks)
            {
                if (left <= 0) break;
                int count = Math.Max(1, it.Upd?.StackObjectsCount ?? 1);
                if (count <= left)
                {
                    left -= count;
                    items.Remove(it);
                    result.items.change.Remove(it);
                    result.items.del.Add(it);
                }
                else
                {
                    it.Upd ??= new Character.Upd();
                    it.Upd.StackObjectsCount = count - left;
                    left = 0;
                    if (!result.items.change.Contains(it)) result.items.change.Add(it);
                }
            }
            return true;
        }

        static string? FindAccount(string target)
        {
            target = (target ?? "").Trim();
            if (target.Length == 0) return null;
            if (CharacterController.IsKnown(target)) return target;
            return DialogueController.FindByName(target);
        }

        public static string? Invite(string aid, string target)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (!Cfg.Enabled) return "Clans are off on this server.";
                var c = ClanOf(aid);
                if (c == null) return "You are not in a clan.";
                if (!IsOfficer(MemberOf(c, aid))) return "Only the owner and officers can invite.";
                Expire(c);
                string? who = FindAccount(target);
                if (who == null) return "No player with that name.";
                if (who == aid) return "You are in the clan already.";
                var theirs = ClanOf(who);
                if (theirs != null) return theirs == c ? "That player is already a member." : "That player is in another clan.";
                if (c.members.Count + c.invites.Count >= LevelOf(c).MaxMembers) return $"The clan is full ({LevelOf(c).MaxMembers} members at this level, invitations included).";
                if (c.invites.Any(i => i.aid == who)) return "That player is already invited.";
                c.invites.Add(new ClanInvite { aid = who, by = aid, dt = Now });
                Log(c, $"{NameOf(aid)} invited {NameOf(who)}");
                Save();
                Push(who, "invite", aid, $"{NameOf(aid)} invites you to the clan [{c.tag}] {c.name}.", c._id);
                return null;
            }
        }

        public static string? CancelInvite(string aid, string target)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var c = ClanOf(aid);
                if (c == null) return "You are not in a clan.";
                if (!IsOfficer(MemberOf(c, aid))) return "Only the owner and officers can cancel invitations.";
                string? who = FindAccount(target);
                if (who == null || c.invites.RemoveAll(i => i.aid == who) == 0) return "No invitation for that player.";
                Log(c, $"{NameOf(aid)} withdrew the invitation of {NameOf(who)}");
                Save();
                return null;
            }
        }

        public static string? Accept(string aid, string clanId)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (!Cfg.Enabled) return "Clans are off on this server.";
                if (ClanOf(aid) != null) return "You are already in a clan.";
                if (!store.clans.TryGetValue(clanId ?? "", out var c)) return "That clan no longer exists.";
                Expire(c);
                if (!c.invites.Any(i => i.aid == aid)) return "The invitation is no longer valid.";
                c.invites.RemoveAll(i => i.aid == aid);
                if (c.members.Count >= LevelOf(c).MaxMembers) { Save(); return "The clan is full."; }
                foreach (var other in store.clans.Values) other.invites.RemoveAll(i => i.aid == aid);
                c.members.Add(new ClanMember { aid = aid, rank = Member, joined = Now });
                SyncChat(c);
                Log(c, $"{NameOf(aid)} joined");
                Save();
                Say(c, $"{NameOf(aid)} joined the clan.");
                PushClan(c, "update", aid, $"{NameOf(aid)} joined the clan.", aid);
                return null;
            }
        }

        public static string? Decline(string aid, string clanId)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (!store.clans.TryGetValue(clanId ?? "", out var c)) return null;
                if (c.invites.RemoveAll(i => i.aid == aid) > 0)
                {
                    Log(c, $"{NameOf(aid)} declined the invitation");
                    Save();
                }
                return null;
            }
        }

        /// <summary>Removes a member (leave / kick). The owner cannot leave while others are in the clan.</summary>
        static void RemoveMember(Clan c, string who)
        {
            if (c.stashUser == who)
            {
                var ch = CharacterController.GetCharacter(who);
                if (ch != null) ReleaseStash(c, who, null, "left the clan");
            }
            c.members.RemoveAll(m => m.aid == who);
            store.pendingXp.Remove(who);
            SyncChat(c);
        }

        public static string? Leave(string aid)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var c = ClanOf(aid);
                if (c == null) return "You are not in a clan.";
                if (c.owner == aid && c.members.Count > 1) return "Make another member the owner first, or disband the clan.";
                if (c.owner == aid) return DisbandLocked(c, aid);
                RemoveMember(c, aid);
                Log(c, $"{NameOf(aid)} left");
                Save();
                Say(c, $"{NameOf(aid)} left the clan.");
                PushClan(c, "update", aid, $"{NameOf(aid)} left the clan.");
                return null;
            }
        }

        public static string? Kick(string aid, string target)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var c = ClanOf(aid);
                if (c == null) return "You are not in a clan.";
                var me = MemberOf(c, aid);
                string? who = FindAccount(target);
                var them = who != null ? MemberOf(c, who) : null;
                if (them == null) return "That player is not in your clan.";
                if (who == aid) return "Use LEAVE to leave the clan.";
                bool allowed = me!.rank == Owner || (me.rank == Officer && them.rank == Member);
                if (!allowed) return "You cannot remove this member.";
                RemoveMember(c, who!);
                Log(c, $"{NameOf(aid)} removed {NameOf(who!)}");
                Save();
                Say(c, $"{NameOf(who!)} was removed from the clan by {NameOf(aid)}.");
                Push(who!, "update", aid, $"You were removed from the clan [{c.tag}] {c.name}.");
                PushClan(c, "update", aid, $"{NameOf(who!)} was removed from the clan.");
                return null;
            }
        }

        /// <summary>rank: officer / member (owner only), owner = hand the clan over (the old owner becomes an officer).</summary>
        public static string? SetRank(string aid, string target, string rank)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var c = ClanOf(aid);
                if (c == null) return "You are not in a clan.";
                if (c.owner != aid) return "Only the owner can change ranks.";
                string? who = FindAccount(target);
                var them = who != null ? MemberOf(c, who) : null;
                if (them == null) return "That player is not in your clan.";
                if (who == aid) return "You are the owner.";
                rank = (rank ?? "").ToLowerInvariant();
                if (rank == Owner)
                {
                    MemberOf(c, aid)!.rank = Officer;
                    them.rank = Owner;
                    c.owner = who!;
                    SyncChat(c);
                    Log(c, $"{NameOf(aid)} made {NameOf(who!)} the owner");
                    Say(c, $"{NameOf(who!)} is the clan's owner now.");
                }
                else if (rank == Officer || rank == Member)
                {
                    if (them.rank == rank) return null;
                    them.rank = rank;
                    Log(c, $"{NameOf(aid)} made {NameOf(who!)} {(rank == Officer ? "an officer" : "a member")}");
                    Say(c, $"{NameOf(who!)} is {(rank == Officer ? "an officer" : "a member")} now.");
                }
                else return "Unknown rank.";
                Save();
                PushClan(c, "update", aid, "", aid);
                return null;
            }
        }

        public static string? Settings(string aid, bool? stash, bool? membersMayTake)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var c = ClanOf(aid);
                if (c == null) return "You are not in a clan.";
                if (!IsOfficer(MemberOf(c, aid))) return "Only the owner and officers can change the settings.";
                if (stash.HasValue && stash.Value != c.stashEnabled)
                {
                    c.stashEnabled = stash.Value;
                    Log(c, $"{NameOf(aid)} turned the clan stash {(stash.Value ? "on" : "off")}");
                }
                if (membersMayTake.HasValue && membersMayTake.Value != c.membersMayTake)
                {
                    c.membersMayTake = membersMayTake.Value;
                    Log(c, $"{NameOf(aid)}: members {(membersMayTake.Value ? "may" : "may not")} take items from the stash");
                }
                Save();
                PushClan(c, "update", aid, "", aid);
                return null;
            }
        }

        public static string? Disband(string aid)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var c = ClanOf(aid);
                if (c == null) return "You are not in a clan.";
                if (c.owner != aid) return "Only the owner can disband the clan.";
                return DisbandLocked(c, aid);
            }
        }

        static string? DisbandLocked(Clan c, string aid)
        {
            if (c.stash.Count > 0) return "Empty the clan stash first.";
            if (c.stashUser != null) return "Someone has the clan stash open.";
            Say(c, $"The clan was disbanded by {NameOf(aid)}.");
            foreach (var m in c.members) if (m.aid != aid) Push(m.aid, "update", aid, $"The clan [{c.tag}] {c.name} was disbanded.");
            foreach (var m in c.members) store.pendingXp.Remove(m.aid);
            try { DialogueController.ClanChatRemove(c.chatId); } catch { }
            store.clans.Remove(c._id);
            Debug.PrintInfo($"[{c.tag}] disbanded by {NameOf(aid)}", "CLANS");
            Save();
            return null;
        }

        /// <summary>Online members of the player's clan except the player (the matchmaking panel's clan list).</summary>
        public static List<(string aid, string name, int level, string side)> OnlineMembers(string aid)
        {
            var list = new List<(string, string, int, string)>();
            lock (Gate)
            {
                EnsureLoaded();
                var c = ClanOf(aid);
                if (c == null) return list;
                foreach (var m in c.members)
                {
                    if (m.aid == aid || !NotifierController.ChatOnline(m.aid)) continue;
                    CharacterController.TryInfo(m.aid, out var nick, out var side, out var level);
                    list.Add((m.aid, string.IsNullOrEmpty(nick) ? m.aid : nick, level, side ?? ""));
                }
            }
            return list;
        }

        public static bool SameClan(string a, string b)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var c = ClanOf(a);
                return c != null && MemberOf(c, b) != null;
            }
        }

        /// <summary>A clan push to one account (GroupController's clan group invites).</summary>
        public static void Notify(string aid, string kind, string from, string text, string extra) => Push(aid, kind, from, text, extra);

        // ------------------------------------------------------------------------------------------ experience

        /// <summary>A member's raid result added <paramref name="gained"/> experience: the clan gets it as XP, every other
        /// member the level's share (added to their character now; "pending" until their client loads the profile).</summary>
        public static void OnRaidExperience(string aid, int gained)
        {
            if (gained <= 0) return;
            lock (Gate)
            {
                EnsureLoaded();
                if (!Cfg.Enabled) return;
                var c = ClanOf(aid);
                if (c == null) return;
                var me = MemberOf(c, aid)!;
                int before = LevelIndex(c);
                var lv = LevelOf(c);
                int share = (int)Math.Floor(gained * Math.Max(0, lv.XpShare));
                me.xpEarned += gained;
                c.xp += gained;
                var got = new List<string>();
                if (share > 0)
                {
                    foreach (var m in c.members)
                    {
                        if (m.aid == aid) continue;
                        var ch = CharacterController.GetCharacter(m.aid);
                        if (ch?.Info == null) continue;
                        ch.Info.Experience += share;
                        ch.Info.Level = QuestController.LevelFor(ch.Info.Experience);
                        SaveHandler.SaveCharacter(m.aid, ch);
                        m.xpReceived += share;
                        store.pendingXp[m.aid] = store.pendingXp.GetValueOrDefault(m.aid) + share;
                        got.Add(m.aid);
                    }
                }
                Log(c, $"{NameOf(aid)} earned {gained} XP in a raid" + (got.Count > 0 ? $"; {got.Count} member(s) got {share} XP each" : ""));
                int after = LevelIndex(c);
                Save();
                if (got.Count > 0)
                {
                    Say(c, $"{NameOf(aid)} earned {gained:N0} XP in a raid: every member got {share:N0} XP ({Math.Round(lv.XpShare * 100)}%). It shows in your level after the next profile load (menu or raid).");
                    foreach (var m in got) Push(m, "xp", aid, $"+{share:N0} XP from {NameOf(aid)}'s raid (clan share).");
                }
                if (after > before)
                {
                    var nl = LevelOf(c);
                    Say(c, $"The clan reached level {after + 1}: up to {nl.MaxMembers} members, a {nl.StashRows}-row stash (after the next login), {Math.Round(nl.XpShare * 100)}% XP share.");
                    PushClan(c, "update", aid, $"[{c.tag}] reached clan level {after + 1}!");
                }
            }
        }

        /// <summary>Clan XP not yet seen by this account's client (added to its next raid result).</summary>
        public static int PendingXp(string aid)
        {
            lock (Gate)
            {
                EnsureLoaded();
                return store.pendingXp.GetValueOrDefault(aid);
            }
        }

        /// <summary>The client loaded the profile (it knows the stored experience now).</summary>
        public static void ClearPending(string aid)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (store.pendingXp.Remove(aid)) Save();
            }
        }

        // ------------------------------------------------------------------------------------------ stash

        /// <summary>Login: members get a clanStash root sized for their clan's level (empty); others lose theirs when it is
        /// empty. Items left in it (game closed with the stash open) go back to the clan. True when something changed.</summary>
        public static bool EnsureStash(string aid, Character.Base ch)
        {
            var inv = ch?.Inventory;
            if (inv?.Items == null) return false;
            lock (Gate)
            {
                EnsureLoaded();
                bool changed = false;
                var c = ClanOf(aid);
                string? rootId = inv.ClanStash;
                var root = rootId != null ? inv.Items.FirstOrDefault(i => i != null && i.Id == rootId) : null;
                if (root != null && inv.Items.Any(i => i != null && i.ParentId == rootId))
                {
                    // left open: back to the clan it was taken from (the player's clan; a former member's leftovers too)
                    var owner = (c != null && c.stashUser == aid) ? c : store.clans.Values.FirstOrDefault(x => x.stashUser == aid);
                    if (owner != null) { ReleaseStash(owner, aid, null, "login"); changed = true; }
                    else if (c != null)
                    {
                        // the lock expired meanwhile: what is there is the member's latest state of the clan items
                        MergeBack(c, aid, ch, null);
                        changed = true;
                    }
                }
                if (c == null)
                {
                    if (root != null && !inv.Items.Any(i => i != null && i.ParentId == rootId))
                    {
                        inv.Items.Remove(root);
                        inv.ClanStash = null;
                        changed = true;
                    }
                    if (changed) Save();
                    return changed;
                }
                string tpl = StashTemplate(LevelOf(c).StashRows);
                if (InventoryHelper.GetTemplate(tpl) == null)
                {
                    Debug.PrintWarn($"clan stash template {tpl} missing in items.json; no clan stash", "CLANS");
                    return changed;
                }
                if (root == null)
                {
                    root = new Character.Item { Id = string.IsNullOrEmpty(rootId) ? InventoryHelper.NewId() : rootId!, Tpl = tpl };
                    inv.Items.Add(root);
                    inv.ClanStash = root.Id;
                    changed = true;
                }
                else if (root.Tpl != tpl && !inv.Items.Any(i => i != null && i.ParentId == root.Id))
                {
                    root.Tpl = tpl; // the clan levelled up
                    changed = true;
                }
                if (changed) Save();
                return changed;
            }
        }

        /// <summary>Raid result: the stored clan stash root (empty while not open) is kept.</summary>
        public static void KeepStash(Character.Base current, Character.Base incoming)
        {
            string? cs = current?.Inventory?.ClanStash;
            if (string.IsNullOrEmpty(cs) || current!.Inventory.Items == null || incoming?.Inventory?.Items == null) return;
            var keep = InventoryHelper.GetTree(current, cs!);
            if (keep.Count == 0) return;
            var drop = new HashSet<string>(keep.Where(i => i.Id != null).Select(i => i.Id));
            string? theirs = incoming.Inventory.ClanStash;
            if (!string.IsNullOrEmpty(theirs))
                foreach (var it in InventoryHelper.GetTree(incoming, theirs!))
                    if (it.Id != null) drop.Add(it.Id);
            incoming.Inventory.Items.RemoveAll(i => i != null && i.Id != null && drop.Contains(i.Id));
            incoming.Inventory.Items.AddRange(keep);
            incoming.Inventory.ClanStash = cs;
        }

        /// <summary>items/moving "ClanStashOpen": the clan's items go into the member's clanStash root.</summary>
        public static void StashOpen(string aid, Character.Base ch, ItemController.MoveItems result)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (!Cfg.Enabled) { ItemController.Fail(228, "Clans are off on this server."); return; }
                var c = ClanOf(aid);
                if (c == null) { ItemController.Fail(228, "You are not in a clan."); return; }
                if (!Cfg.Stash) { ItemController.Fail(228, "Clan stashes are off on this server."); return; }
                if (!c.stashEnabled) { ItemController.Fail(228, "The clan stash is turned off (clan settings)."); return; }
                Expire(c);
                if (c.stashUser != null && c.stashUser != aid) { ItemController.Fail(228, $"{NameOf(c.stashUser)} has the clan stash open. Try again in a moment."); return; }
                string? rootId = ch.Inventory?.ClanStash;
                if (string.IsNullOrEmpty(rootId) || !ch.Inventory!.Items.Any(i => i != null && i.Id == rootId))
                {
                    ItemController.Fail(228, "Your clan stash is not ready yet: log in again.");
                    return;
                }
                // stale copies (should be none) are dropped; the store is the truth
                foreach (var stale in ch.Inventory.Items.Where(i => i != null && i.ParentId == rootId).ToList())
                    foreach (var part in InventoryHelper.GetTree(ch, stale.Id))
                    {
                        ch.Inventory.Items.Remove(part);
                        if (part == stale) result.items.del.Add(part);
                    }
                var ids = new HashSet<string>(ch.Inventory.Items.Where(i => i?.Id != null).Select(i => i.Id));
                foreach (var it in c.stash)
                {
                    if (it.Id != null && ids.Contains(it.Id))
                    {
                        Debug.PrintWarn($"[{c.tag}] stash item {it.Id} is also in {NameOf(aid)}'s inventory; not opened", "CLANS");
                        ItemController.Fail(228, "The clan stash has an item you hold as well; ask an admin.");
                        return;
                    }
                }
                var copy = JsonConvert.DeserializeObject<List<Character.Item>>(JsonConvert.SerializeObject(c.stash, FileSettings), FileSettings) ?? new List<Character.Item>();
                foreach (var it in copy)
                    if (it.ParentId == c.stashRoot) { it.ParentId = rootId; it.SlotId = "hideout"; }
                ch.Inventory.Items.AddRange(copy);
                result.items.@new.AddRange(copy);
                c.stashUser = aid;
                c.stashTouched = Now;
                Debug.PrintInfo($"[{c.tag}] {NameOf(aid)} opened the clan stash ({copy.Count(i => i.ParentId == rootId)} items)", "CLANS");
            }
        }

        /// <summary>Logout: a clan stash the member still has open goes back to the clan.</summary>
        public static void OnLogout(string aid)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var c = store.clans.Values.FirstOrDefault(x => x.stashUser == aid);
                if (c != null) ReleaseStash(c, aid, null, "logout");
            }
        }

        /// <summary>items/moving "ClanStashClose": what is in the member's clanStash root goes back into the store.</summary>
        public static void StashClose(string aid, Character.Base ch, ItemController.MoveItems result)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var c = store.clans.Values.FirstOrDefault(x => x.stashUser == aid) ?? ClanOf(aid);
                if (c == null) return;
                if (c.stashUser == aid) ReleaseStash(c, aid, result, "closed");
                else if (!string.IsNullOrEmpty(ch.Inventory?.ClanStash) && ch.Inventory!.Items.Any(i => i != null && i.ParentId == ch.Inventory.ClanStash))
                {
                    MergeBack(c, aid, ch, result);
                    Save();
                }
            }
        }

        /// <summary>The member's clanStash contents replace the store; the lock ends. Lock held.</summary>
        static void ReleaseStash(Clan c, string aid, ItemController.MoveItems? result, string why)
        {
            var ch = CharacterController.GetCharacter(aid);
            if (ch != null) MergeBack(c, aid, ch, result, replace: true);
            c.stashUser = null;
            Debug.PrintInfo($"[{c.tag}] clan stash closed for {NameOf(aid)} ({why})", "CLANS");
            if (result == null && ch != null) SaveHandler.SaveCharacter(aid, ch);
            Save();
        }

        /// <summary>Moves the tree under the member's clanStash root into the store (replace: the store becomes exactly
        /// that; else added to it). Removes it from the inventory (items.del for the client).</summary>
        static void MergeBack(Clan c, string aid, Character.Base ch, ItemController.MoveItems? result, bool replace = false)
        {
            string? rootId = ch.Inventory?.ClanStash;
            if (string.IsNullOrEmpty(rootId) || ch.Inventory!.Items == null) return;
            var back = new List<Character.Item>();
            foreach (var top in ch.Inventory.Items.Where(i => i != null && i.ParentId == rootId).ToList())
            {
                var tree = InventoryHelper.GetTree(ch, top.Id);
                foreach (var part in tree) ch.Inventory.Items.Remove(part);
                result?.items.del.Add(top);
                if (result != null) foreach (var part in tree) result.items.change.Remove(part);
                tree[0].ParentId = c.stashRoot;
                back.AddRange(tree);
            }
            if (replace) c.stash = back;
            else
            {
                var have = new HashSet<string>(c.stash.Where(i => i.Id != null).Select(i => i.Id));
                c.stash.AddRange(back.Where(i => i.Id == null || !have.Contains(i.Id)));
            }
        }

        /// <summary>
        /// Called before every items/moving action. Taking items out of the clan stash (moving / splitting / merging /
        /// transferring them somewhere outside it, using, eating or removing them) needs the right; putting in is free.
        /// Both are logged. Returns the refusal or null.
        /// </summary>
        public static string? CheckMove(string aid, Character.Base ch, string action, JToken a)
        {
            string? rootId = ch.Inventory?.ClanStash;
            if (string.IsNullOrEmpty(rootId) || ch.Inventory!.Items == null) return null;
            var byId = new Dictionary<string, Character.Item>();
            foreach (var i in ch.Inventory.Items) if (i?.Id != null) byId[i.Id] = i;
            bool Under(string? id)
            {
                for (int guard = 0; id != null && guard < 64; guard++)
                {
                    if (id == rootId) return true;
                    id = byId.TryGetValue(id, out var up) ? up.ParentId : null;
                }
                return false;
            }
            string? itemId = a["item"]?.ToString();
            if (string.IsNullOrEmpty(itemId) || !byId.TryGetValue(itemId!, out var item)) return null;
            string? toId = action switch
            {
                "Move" => a["to"]?["id"]?.ToString(),
                "Split" => a["container"]?["id"]?.ToString(),
                "Merge" or "Transfer" => a["with"]?.ToString(),
                _ => null
            };
            bool fromClan = Under(item.Id);
            bool destroys = action is "Remove" or "Eat" or "Apply";
            bool toClan = toId != null && (toId == rootId || Under(toId));
            bool moves = action is "Move" or "Split" or "Merge" or "Transfer" or "Swap";
            if (!fromClan && !toClan) return null;
            lock (Gate)
            {
                EnsureLoaded();
                var c = ClanOf(aid);
                if (c == null || c.stashUser != aid) return "The clan stash is closed; open it again.";
                c.stashTouched = Now;
                string what = $"{Math.Max(1, item.Upd?.StackObjectsCount ?? 1)} x {InventoryHelper.GetTemplate(item.Tpl)?.Name ?? item.Tpl}";
                if (fromClan && (destroys || (moves && !toClan) || action == "Swap"))
                {
                    if (!CanTake(c, aid)) return "Your rank may not take items out of the clan stash.";
                    Log(c, $"{NameOf(aid)} took {what}");
                    Save();
                    return null;
                }
                if (!fromClan && toClan)
                {
                    Log(c, $"{NameOf(aid)} put in {what}");
                    Save();
                }
                return null;
            }
        }
    }
}
