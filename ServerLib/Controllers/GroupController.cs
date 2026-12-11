using Newtonsoft.Json;
using ServerLib.Utilities;
using ServerLib.Utilities.Helpers;

namespace ServerLib.Controllers
{
    /// <summary>
    /// Groups (parties), ported from client 0.1.0.1191 (its backend is in no server we have, so the rules are written
    /// from the client: PlayersRaidReadyPanel, GClass834, GClass202 in Repaired1191). Web side: Web/ClientGroup.cs.
    ///
    /// - Players on a location's accept screen poll /client/match/group/status every 3 s; that marks them "ready" for
    ///   that location (forgotten after ReadySeconds without a poll, or on exit_from_menu).
    /// - A party has an owner (leader), up to MaxMembers members, a location and a status ("wait" or "matching").
    ///   Invites go to ready players on the same location; accepting one joins the inviting party.
    /// - The leader starts the raid with the game's normal /client/match/join (this client keeps 1001's matching
    ///   path and the matching options); BeforeJoin then checks that every member is on the screen, sets the party to
    ///   "matching", and the members' clients, seeing that in their next status poll, queue themselves. All of them
    ///   carry the party id into MatchController (same match, spawn next to each other; the match waits for them).
    /// - As in 1191 the party dissolves once the raid starts: when every member has joined the match, or
    ///   MatchingSeconds after the start.
    /// Ids in the protocol are profile ids (character _id); requests come with session ids, mapped here.
    /// </summary>
    public static class GroupController
    {
        public const int MaxMembers = 5;
        const long ReadySeconds = 12;
        const long MatchingSeconds = 90;
        const long InviteSeconds = 120;

        static readonly object Lock = new();

        class Ready
        {
            public string SessionId = "";
            public string ProfileId = "";
            public string Location = "";
            public long LastSeen;
        }

        class Party
        {
            public string Id = "";
            public string Owner = "";            // profile id
            public List<string> Members = new(); // profile ids, owner first
            public string Location = "";
            public string Status = "wait";
            public long MatchingSince;
            public HashSet<string> Joined = new(); // profile ids that queued after the start
        }

        class Invite
        {
            public string Id = "";
            public string GroupId = "";
            public string From = ""; // profile id
            public string To = "";   // profile id
            public long Dt;
        }

        static readonly Dictionary<string, Ready> ReadyByProfile = new();
        static readonly Dictionary<string, Party> Parties = new();
        static readonly List<Invite> Invites = new();
        static readonly HashSet<string> Looking = new();              // profile ids looking for a group
        static readonly Dictionary<string, string> SessionOfProfile = new();

        // ---- protocol types (client GClass179 and its nested classes) ----

        public class PlayerInfo
        {
            public string Nickname = "";
            public string Side = "";
            public int Level;
            /// <summary>0.5.0 (2026-12-01): 0.8 EMemberCategory flags for the name icon (AdminController.MemberCategoryOf).</summary>
            public int MemberCategory;
        }

        public class Player
        {
            public string _id = "";
            public PlayerInfo Info = new();
            public bool lookingGroup;
        }

        public class InviteJson
        {
            public string _id = "";
            public string groupId = "";
            public long dt;
            public string from = "";
            public string to = "";
            public Player profile = new();
        }

        public class GroupJson
        {
            public string _id = "";
            public string owner = "";
            public string status = "";
            public Player[] players = Array.Empty<Player>();
        }

        public class Status
        {
            public Player[] players = Array.Empty<Player>();
            public InviteJson[] invite = Array.Empty<InviteJson>();
            public GroupJson[] group = Array.Empty<GroupJson>();
        }

        // ---- helpers (call with Lock held) ----

        static long Now => TimeHelper.UnixTimeNow_Int();

        static string? ProfileOf(string sessionId)
        {
            var ch = CharacterController.GetCharacter(sessionId);
            if (ch?.Id == null) return null;
            SessionOfProfile[ch.Id] = sessionId;
            return ch.Id;
        }

        static Player PlayerOf(string profileId)
        {
            var p = new Player { _id = profileId, lookingGroup = Looking.Contains(profileId) };
            if (SessionOfProfile.TryGetValue(profileId, out var sid))
            {
                var ch = CharacterController.GetCharacter(sid);
                if (ch?.Info != null)
                {
                    p.Info.Nickname = ch.Info.Nickname ?? "";
                    // 0.5.0 (2026-12-01): the clan tag shows in the group panel (display only; requests use _id)
                    string tag = ClanController.TagOf(sid);
                    if (tag.Length > 0) p.Info.Nickname = "[" + tag + "] " + p.Info.Nickname;
                    p.Info.Side = ch.Info.Side ?? "";
                    p.Info.Level = ch.Info.Level;
                    p.Info.MemberCategory = AdminController.MemberCategoryOf(sid);
                }
            }
            return p;
        }

        static string NameOf(string profileId)
        {
            var n = PlayerOf(profileId).Info.Nickname;
            return string.IsNullOrEmpty(n) ? profileId : n;
        }

        static Party? PartyOf(string profileId) => Parties.Values.FirstOrDefault(p => p.Members.Contains(profileId));

        static bool IsReady(string profileId, string location) =>
            ReadyByProfile.TryGetValue(profileId, out var r) && r.Location == location && Now - r.LastSeen <= ReadySeconds;

        static void Tick()
        {
            long now = Now;
            foreach (var k in ReadyByProfile.Where(kv => now - kv.Value.LastSeen > ReadySeconds).Select(kv => kv.Key).ToList())
                ReadyByProfile.Remove(k);
            Invites.RemoveAll(i => now - i.Dt > InviteSeconds || !Parties.ContainsKey(i.GroupId));
            foreach (var p in Parties.Values.ToList())
                if (p.Status == "matching" && now - p.MatchingSince > MatchingSeconds)
                    Dissolve(p, "raid started (not every member queued)");
        }

        static void Dissolve(Party p, string why)
        {
            Parties.Remove(p.Id);
            Invites.RemoveAll(i => i.GroupId == p.Id);
            Debug.PrintInfo($"Group {p.Id} dissolved: {why}", "Groups");
        }

        static void RemoveMember(Party p, string profileId)
        {
            p.Members.Remove(profileId);
            if (p.Members.Count == 0)
            {
                Dissolve(p, "empty");
                return;
            }
            if (p.Owner == profileId)
            {
                p.Owner = p.Members[0];
                Debug.PrintInfo($"Group {p.Id}: {NameOf(p.Owner)} is the leader now", "Groups");
            }
        }

        static GroupJson ToJson(Party p) => new()
        {
            _id = p.Id,
            owner = p.Owner,
            status = p.Status,
            players = p.Members.Select(PlayerOf).ToArray()
        };

        // ---- requests; each returns null on success or the error text ----

        /// <summary>status {location}: marks the player ready there and answers what their panel shows.</summary>
        public static Status? GetStatus(string sessionId, string location, out string? error)
        {
            lock (Lock)
            {
                error = null;
                var me = ProfileOf(sessionId);
                if (me == null) { error = "Character not found"; return null; }
                Tick();
                location ??= "";
                ReadyByProfile[me] = new Ready { SessionId = sessionId, ProfileId = me, Location = location, LastSeen = Now };
                var mine = PartyOf(me);
                // A group belongs to one map (user, 2026-11-19): the leader opening another map's screen disbands it,
                // a member doing so leaves it. ("matching" = the raid is being joined; left alone.)
                if (mine != null && mine.Location != location && mine.Status == "wait")
                {
                    if (mine.Owner == me) Dissolve(mine, $"the leader {NameOf(me)} went to another map ({location})");
                    else
                    {
                        Debug.PrintInfo($"Group {mine.Id}: {NameOf(me)} went to another map and left", "Groups");
                        RemoveMember(mine, me);
                    }
                    mine = null;
                }
                var players = ReadyByProfile.Values
                    .Where(r => r.Location == location && (mine == null || !mine.Members.Contains(r.ProfileId)))
                    .Select(r => PlayerOf(r.ProfileId)).ToArray();
                var invites = Invites.Where(i => (i.To == me && Parties.TryGetValue(i.GroupId, out var ip) && ip.Location == location)
                        || (mine != null && i.GroupId == mine.Id))
                    .Select(i => new InviteJson { _id = i.Id, groupId = i.GroupId, dt = i.Dt, from = i.From, to = i.To, profile = PlayerOf(i.From) })
                    .ToArray();
                return new Status
                {
                    players = players,
                    invite = invites,
                    group = mine == null ? Array.Empty<GroupJson>() : new[] { ToJson(mine) }
                };
            }
        }

        public static string? Create(string sessionId, string location)
        {
            lock (Lock)
            {
                var me = ProfileOf(sessionId);
                if (me == null) return "Character not found";
                Tick();
                if (PartyOf(me) != null) return "You are already in a group";
                var p = new Party { Id = Utils.CreateNewID(), Owner = me, Location = location ?? "" };
                p.Members.Add(me);
                Parties[p.Id] = p;
                Looking.Remove(me);
                Debug.PrintInfo($"Group {p.Id} created by {NameOf(me)} on {p.Location}", "Groups");
                return null;
            }
        }

        public static string? SendInvite(string sessionId, string uid)
        {
            lock (Lock)
            {
                var me = ProfileOf(sessionId);
                if (me == null) return "Character not found";
                Tick();
                var p = PartyOf(me);
                if (p == null) return "You are not in a group";
                if (p.Owner != me) return "Only the group leader can invite players";
                if (p.Status != "wait") return "The group is already starting the raid";
                if (uid == me) return "You cannot invite yourself";
                if (p.Members.Count >= MaxMembers) return $"The group is full ({MaxMembers} players)";
                if (!IsReady(uid, p.Location)) return "That player is no longer looking at this location";
                if (PartyOf(uid) != null) return "That player is already in a group";
                if (Invites.Any(i => i.GroupId == p.Id && i.To == uid)) return "That player is already invited";
                Invites.Add(new Invite { Id = Utils.CreateNewID(), GroupId = p.Id, From = me, To = uid, Dt = Now });
                Debug.PrintInfo($"Group {p.Id}: {NameOf(me)} invited {NameOf(uid)}", "Groups");
                return null;
            }
        }

        /// <summary>
        /// 0.5.0 (2026-12-01, user: "Clans can invite each other to matchmaking ... They will be notified and have the
        /// option to join"): the leader invites an online member of their clan (uid = profile id) who need not be on the
        /// map's screen. The invite is a normal one (it shows in their panel once they open that map); a clan push
        /// "group_invite" (extra = location id) lets their client offer JOIN, which opens the map.
        /// </summary>
        public static string? SendClanInvite(string sessionId, string uid)
        {
            string? toAid = CharacterController.AidOfProfile(uid);
            if (toAid == null) return "No such player";
            if (!ClanController.SameClan(sessionId, toAid)) return "That player is not in your clan";
            if (!NotifierController.ChatOnline(toAid)) return "That player is not online";
            string location;
            lock (Lock)
            {
                var me = ProfileOf(sessionId);
                if (me == null) return "Character not found";
                Tick();
                var p = PartyOf(me);
                if (p == null)
                {
                    // the leader-to-be is on a map screen (ready): a group is made for the invite, like the panel does
                    if (!ReadyByProfile.TryGetValue(me, out var ready)) return "Open a map's screen first";
                    p = new Party { Id = Utils.CreateNewID(), Owner = me, Location = ready.Location };
                    p.Members.Add(me);
                    Parties[p.Id] = p;
                    Looking.Remove(me);
                    Debug.PrintInfo($"Group {p.Id} created by {NameOf(me)} on {p.Location} (clan invite)", "Groups");
                }
                if (p.Owner != me) return "Only the group leader can invite players";
                if (p.Status != "wait") return "The group is already starting the raid";
                if (uid == me) return "You cannot invite yourself";
                if (p.Members.Count >= MaxMembers) return $"The group is full ({MaxMembers} players)";
                if (PartyOf(uid) != null) return "That player is already in a group";
                if (Invites.Any(i => i.GroupId == p.Id && i.To == uid)) return "That player is already invited";
                SessionOfProfile[uid] = toAid;
                Invites.Add(new Invite { Id = Utils.CreateNewID(), GroupId = p.Id, From = me, To = uid, Dt = Now });
                location = p.Location;
                Debug.PrintInfo($"Group {p.Id}: {NameOf(me)} invited clan member {NameOf(uid)}", "Groups");
            }
            ClanController.Notify(toAid, "group_invite", sessionId, $"invites you to a group on", location);
            return null;
        }

        public static string? CancelInvite(string sessionId, string uid)
        {
            lock (Lock)
            {
                var me = ProfileOf(sessionId);
                if (me == null) return "Character not found";
                var p = PartyOf(me);
                if (p == null || p.Owner != me) return "Only the group leader can cancel invites";
                int n = Invites.RemoveAll(i => i.GroupId == p.Id && i.To == uid);
                return n == 0 ? "No invite to that player" : null;
            }
        }

        /// <summary>invite/accept {uid}: uid = the inviting player (the invite's "from").</summary>
        public static string? AcceptInvite(string sessionId, string from)
        {
            lock (Lock)
            {
                var me = ProfileOf(sessionId);
                if (me == null) return "Character not found";
                Tick();
                var inv = Invites.FirstOrDefault(i => i.To == me && i.From == from);
                if (inv == null) return "The invitation is no longer valid";
                if (!Parties.TryGetValue(inv.GroupId, out var p)) { Invites.Remove(inv); return "That group no longer exists"; }
                if (!IsReady(me, p.Location)) return "That group plays another map";
                if (PartyOf(me) != null) return "You are already in a group";
                if (p.Status != "wait") return "That group is already starting the raid";
                if (p.Members.Count >= MaxMembers) return "That group is full";
                p.Members.Add(me);
                Invites.RemoveAll(i => i.To == me);
                Looking.Remove(me);
                Debug.PrintInfo($"Group {p.Id}: {NameOf(me)} joined ({p.Members.Count} players)", "Groups");
                return null;
            }
        }

        public static string? DeclineInvite(string sessionId, string from)
        {
            lock (Lock)
            {
                var me = ProfileOf(sessionId);
                if (me == null) return "Character not found";
                Invites.RemoveAll(i => i.To == me && i.From == from);
                return null;
            }
        }

        static string? OwnParty(string sessionId, string groupId, bool leader, out Party? p, out string me)
        {
            p = null;
            me = ProfileOf(sessionId) ?? "";
            if (me == "") return "Character not found";
            if (!Parties.TryGetValue(groupId ?? "", out p) || !p.Members.Contains(me)) { p = null; return "You are not in that group"; }
            if (leader && p.Owner != me) return "Only the group leader can do that";
            return null;
        }

        public static string? Delete(string sessionId, string groupId)
        {
            lock (Lock)
            {
                var err = OwnParty(sessionId, groupId, true, out var p, out var me);
                if (err != null) return err;
                Dissolve(p!, "disbanded by " + NameOf(me));
                return null;
            }
        }

        public static string? Leave(string sessionId, string groupId)
        {
            lock (Lock)
            {
                var err = OwnParty(sessionId, groupId, false, out var p, out var me);
                if (err != null) return err;
                Debug.PrintInfo($"Group {p!.Id}: {NameOf(me)} left", "Groups");
                RemoveMember(p, me);
                return null;
            }
        }

        public static string? RemovePlayer(string sessionId, string groupId, string uid)
        {
            lock (Lock)
            {
                var err = OwnParty(sessionId, groupId, true, out var p, out var me);
                if (err != null) return err;
                if (uid == me) return "Use Leave or Disband for yourself";
                if (!p!.Members.Contains(uid)) return "That player is not in the group";
                Debug.PrintInfo($"Group {p.Id}: {NameOf(uid)} removed by {NameOf(me)}", "Groups");
                RemoveMember(p, uid);
                return null;
            }
        }

        public static string? Transfer(string sessionId, string groupId, string uid)
        {
            lock (Lock)
            {
                var err = OwnParty(sessionId, groupId, true, out var p, out var me);
                if (err != null) return err;
                if (!p!.Members.Contains(uid) || uid == me) return "That player is not in the group";
                p.Owner = uid;
                p.Members.Remove(uid);
                p.Members.Insert(0, uid);
                Debug.PrintInfo($"Group {p.Id}: {NameOf(uid)} is the leader now", "Groups");
                return null;
            }
        }

        public static string? SetLooking(string sessionId, bool looking)
        {
            lock (Lock)
            {
                var me = ProfileOf(sessionId);
                if (me == null) return "Character not found";
                if (looking && PartyOf(me) != null) return "You are already in a group";
                if (looking) Looking.Add(me); else Looking.Remove(me);
                return null;
            }
        }

        /// <summary>exit_from_menu: the player left the accept screen (accepted alone or went back).</summary>
        public static void ExitFromMenu(string sessionId)
        {
            lock (Lock)
            {
                var me = ProfileOf(sessionId);
                if (me != null) ReadyByProfile.Remove(me);
            }
        }

        // ---- raid start (called by Web/ClientMatch.Join before MatchController.JoinMatch; never with MatchController's lock) ----

        /// <summary>
        /// Before a /client/match/join: null = not in a group (queue alone). Otherwise the group id to queue with, or
        /// an error (member queueing before the leader started, a member not on the screen, ...).
        /// leaderWaitsFor = the members' session ids when this call is the leader starting the raid.
        /// </summary>
        public static string? BeforeJoin(string sessionId, string location, out string? error, out List<string>? leaderWaitsFor)
        {
            lock (Lock)
            {
                error = null;
                leaderWaitsFor = null;
                var me = ProfileOf(sessionId);
                if (me == null) return null;
                Tick();
                var p = PartyOf(me);
                if (p == null) return null;
                if (p.Location != (location ?? ""))
                {
                    error = "Your group is on another location. Leave the group to play here.";
                    return null;
                }
                if (p.Owner == me)
                {
                    if (p.Status == "wait")
                    {
                        var away = p.Members.Where(m => m != me && !IsReady(m, p.Location)).Select(NameOf).ToList();
                        if (away.Count > 0)
                        {
                            error = "Not every group member is on this raid's screen: " + string.Join(", ", away);
                            return null;
                        }
                        p.Status = "matching";
                        p.MatchingSince = Now;
                        Invites.RemoveAll(i => i.GroupId == p.Id);
                        Debug.PrintInfo($"Group {p.Id}: {NameOf(me)} starts the raid on {p.Location} with {p.Members.Count} player(s)", "Groups");
                    }
                    leaderWaitsFor = p.Members.Where(m => m != me && SessionOfProfile.ContainsKey(m)).Select(m => SessionOfProfile[m]).ToList();
                }
                else if (p.Status != "matching")
                {
                    error = "Only the group leader can start the raid. Wait for the leader to press Ready.";
                    return null;
                }
                p.Joined.Add(me);
                return p.Id;
            }
        }

        /// <summary>After a successful join: dissolves the party once every member queued.</summary>
        public static void AfterJoin(string groupId)
        {
            lock (Lock)
            {
                if (Parties.TryGetValue(groupId, out var p) && p.Status == "matching" && p.Members.All(m => p.Joined.Contains(m)))
                    Dissolve(p, "every member queued for the raid");
            }
        }

        /// <summary>A failed join of the leader puts the party back to "wait" (members stay on the screen).</summary>
        public static void JoinFailed(string groupId, string sessionId)
        {
            lock (Lock)
            {
                var me = ProfileOf(sessionId);
                if (Parties.TryGetValue(groupId, out var p) && p.Owner == me && p.Status == "matching" && p.Joined.Count <= 1)
                {
                    p.Status = "wait";
                    p.Joined.Clear();
                }
            }
        }

        public static string Dump()
        {
            lock (Lock)
                return JsonConvert.SerializeObject(new { parties = Parties.Values, invites = Invites, ready = ReadyByProfile.Values, looking = Looking }, Formatting.Indented);
        }
    }
}
