using Newtonsoft.Json.Linq;
using ServerLib.Json.Classes;
using ServerLib.Json.Enums;
using ServerLib.Utilities;

namespace ServerLib.Controllers
{
    /// <summary>
    /// Server admins (the game's admin panel, client EFT.Reconstruction.AdminTools). An account is an admin when its
    /// Permission is Admin or higher (console: !op &lt;account id&gt;, saved in profiles/&lt;id&gt;/account.json) or when
    /// its username or account id is in server.json "admins". Every admin action is checked here (stash/quests/traders,
    /// items/moving actions AdminGive / AdminQuest / AdminStanding) or by the game server (in-raid: godmode, noclip,
    /// infinite stamina, spawning), which asks GET /server/admin/{profileId}. The client only shows the panel.
    /// </summary>
    public static class AdminController
    {
        public const int MaxCount = 1000;

        /// <summary>0.5.0 (2026-12-01) shared contract: the rank of the account behind a session id / account id
        /// (Blocked, User, Moderator, Admin, Owner; EPerms). server.json "admins" makes an account at least Admin; an
        /// account with an active ban counts as Blocked. Unknown/empty = User.</summary>
        public static EPerms RankOf(string? sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return EPerms.User;
            var account = AccountController.FindAccount(sessionId);
            if (account == null) return EPerms.User;
            if (account.Permission == EPerms.Blocked || BanController.Blocking(account.Aid, null) != null) return EPerms.Blocked;
            if (account.Permission < EPerms.Admin && InAdminList(account)) return EPerms.Admin;
            return account.Permission > EPerms.Owner ? EPerms.Owner : account.Permission;
        }

        /// <summary>Display name of a rank (Enum.ToString may print the old alias names Mod/Console).</summary>
        public static string RankName(EPerms rank) => rank switch
        {
            EPerms.Blocked => "Blocked",
            EPerms.User => "User",
            EPerms.Moderator => "Moderator",
            EPerms.Admin => "Admin",
            EPerms.Owner => "Owner",
            _ => ((int)rank).ToString()
        };

        /// <summary>"user", "mod", "moderator", "admin", "owner", "blocked" or -1..3 -> rank.</summary>
        public static bool TryParseRank(string? text, out EPerms rank)
        {
            rank = EPerms.User;
            string t = (text ?? "").Trim().ToLowerInvariant();
            switch (t)
            {
                case "blocked": case "banned": rank = EPerms.Blocked; return true;
                case "user": case "player": rank = EPerms.User; return true;
                case "mod": case "moderator": rank = EPerms.Moderator; return true;
                case "admin": rank = EPerms.Admin; return true;
                case "owner": case "console": rank = EPerms.Owner; return true;
            }
            if (int.TryParse(t, out int n) && n >= -1 && n <= 3) { rank = (EPerms)n; return true; }
            return false;
        }

        /// <summary>0.8 EMemberCategory flags (Default 0, Developer 1, UniqueId 2, Trader 4, Group 8, System 16,
        /// ChatModerator 32, ...). Emissary = 0x100 (the newer client's icon; our own value).</summary>
        public static readonly Dictionary<string, int> MemberCategories = new(StringComparer.OrdinalIgnoreCase)
        {
            { "Default", 0 }, { "Developer", 1 }, { "UniqueId", 2 }, { "EOD", 2 }, { "Trader", 4 }, { "Group", 8 },
            { "System", 16 }, { "ChatModerator", 32 }, { "Emissary", 0x100 }
        };

        /// <summary>0.5.0 shared contract: the EMemberCategory flags shown next to this account's name: the account's own
        /// "memberCategory" (setcategory) if set, else server.json "rankIcons" for its rank (default Owner/Admin =
        /// Developer 1, Moderator = ChatModerator 32, User = 0). Chat, group panels and raid lists use this.</summary>
        public static int MemberCategoryOf(string? sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return 0;
            var account = AccountController.FindAccount(sessionId);
            if (account?.MemberCategory != null) return account.MemberCategory.Value;
            EPerms rank = RankOf(sessionId);
            var icons = ConfigController.Configs.Server?.RankIcons;
            if (icons != null)
                foreach (var pair in icons)
                    if (TryParseRank(pair.Key, out var r) && r == rank && pair.Value != 0) return pair.Value; // 0: no rank icon, the character may give one
            if (rank >= EPerms.Admin) return 1;
            if (rank == EPerms.Moderator) return 32;
            // 2026-12-03: the golden slot's character (as the account's public one) shows the Emissary icon
            return ProfilesController.MemberCategoryOf(sessionId);
        }

        static bool InAdminList(Json.Classes.Account account)
        {
            var list = ConfigController.Configs.Server?.Admins;
            if (list == null) return false;
            foreach (var name in list)
                if (!string.IsNullOrWhiteSpace(name) &&
                    (string.Equals(name.Trim(), account.Email, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(name.Trim(), account.Aid, StringComparison.OrdinalIgnoreCase)))
                    return true;
            return false;
        }

        public static bool IsAdminSession(string? sessionId) => RankOf(sessionId) >= EPerms.Admin;

        /// <summary>For the game server: the player with this profile id (character _id) is an admin.</summary>
        public static bool IsAdminProfile(string? profileId)
        {
            string? aid = CharacterController.AidOfProfile(profileId);
            return aid != null && IsAdminSession(aid);
        }

        static bool Check(string sessionId, string action)
        {
            if (IsAdminSession(sessionId)) return true;
            Debug.PrintWarn($"{action} refused: {sessionId} is not an admin", "ADMIN");
            ItemController.Fail(403, "You are not a server admin");
            return false;
        }

        /// <summary>{"Action":"AdminGive","tpl":..,"count":..}: items into the stash (stackables topped up first).</summary>
        public static void Give(string sessionId, Character.Base ch, JToken action, ItemController.MoveItems result)
        {
            if (!Check(sessionId, "AdminGive")) return;
            string tpl = action["tpl"]?.ToString() ?? "";
            int count = Math.Clamp(action["count"]?.Value<int>() ?? 1, 1, MaxCount);
            var template = InventoryHelper.GetTemplate(tpl);
            if (template == null || template.Type == Item.TypeEnum.Node)
            {
                ItemController.Fail(404, $"No item template {tpl}");
                return;
            }
            var added = new List<Character.Item>();
            var changed = new List<Character.Item>();
            int left = 0;
            if (InventoryHelper.StackMax(tpl) > 1)
                left = InventoryHelper.AddStackable(ch, tpl, count, changed, added);
            else
                for (int i = 0; i < count; i++)
                {
                    var item = new Character.Item { Id = InventoryHelper.NewId(), Tpl = tpl };
                    if (!InventoryHelper.PlaceInStash(ch, new List<Character.Item> { item }, added)) { left = count - i; break; }
                }
            result.items.@new.AddRange(added);
            foreach (var c in changed) if (!result.items.change.Contains(c)) result.items.change.Add(c);
            Debug.PrintInfo($"{ch.Info?.Nickname}: gave {count - left} x {tpl}" + (left > 0 ? $" ({left} did not fit)" : ""), "ADMIN");
            if (left > 0 && count == left) ItemController.Fail(705, "No room in the stash");
        }

        /// <summary>{"Action":"AdminQuest","qid":..,"status":"Locked|AvailableForStart|Started|AvailableForFinish|Success|Fail"}</summary>
        public static void SetQuest(string sessionId, Character.Base ch, JToken action)
        {
            if (!Check(sessionId, "AdminQuest")) return;
            string qid = action["qid"]?.ToString() ?? "";
            string status = action["status"]?.ToString() ?? "";
            if (QuestController.Template(qid) == null) { ItemController.Fail(703, $"Quest {qid} not found"); return; }
            if (Array.IndexOf(Character.QuestStatusNames, status) < 0) { ItemController.Fail(400, $"Unknown quest status {status}"); return; }
            var quest = QuestController.GetOrAddQuest(ch, qid);
            quest.status = status;
            if (status == "Started" || status == "AvailableForStart" || status == "Locked")
                quest.completedConditions = new List<string>();
            if (status == "Started") quest.startTime = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Debug.PrintInfo($"{ch.Info?.Nickname}: quest {qid} set to {status}", "ADMIN");
        }

        /// <summary>{"Action":"AdminStanding","tid":..,"standing":..,"salesSum":..(optional)}</summary>
        public static void SetStanding(string sessionId, Character.Base ch, JToken action)
        {
            if (!Check(sessionId, "AdminStanding")) return;
            string tid = action["tid"]?.ToString() ?? "";
            QuestController.EnsureTraderStandings(ch);
            if (ch.TraderStandings == null || !ch.TraderStandings.TryGetValue(tid, out var s))
            {
                ItemController.Fail(404, $"Unknown trader {tid}");
                return;
            }
            if (action["standing"] != null) s.standing = (float)Math.Clamp(action["standing"]!.Value<double>(), -10, 10);
            if (action["salesSum"] != null) s.sales_sum = Math.Max(0, action["salesSum"]!.Value<int>());
            TraderProgress.Update(ch, tid);
            Debug.PrintInfo($"{ch.Info?.Nickname}: trader {tid} standing {s.standing}, sales {s.sales_sum}, level {s.level}", "ADMIN");
        }
    }
}
