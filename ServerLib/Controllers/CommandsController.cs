using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Handlers;
using ServerLib.Json.Classes;
using ServerLib.Json.Enums;
using ServerLib.Utilities;
using System.Diagnostics;
using DB = ServerLib.Utilities.Debug;

namespace ServerLib.Controllers
{
    /// <summary>
    /// Server commands. 0.5.0 (2026-12-01) permission rewrite: one command path for the server console (Program.cs, runs
    /// as Owner) and the game (in-game console / chat, POST /client/admin/command, runs with the player's rank):
    /// <see cref="Run(string?, string)"/>. Each command has a minimum rank; Files/configs/permissions.json (made from
    /// permissions_base.json on first start, re-read when edited) can change it per command. Commands that act on an
    /// account need a higher rank than that account's (the console may do anything). Other features add their own
    /// commands with <see cref="Register"/> (e.g. the chat's mute/slowmode).
    /// </summary>
    public class CommandsController
    {
        public sealed class CommandContext
        {
            /// <summary>Account id of the player who runs it; null = the server console.</summary>
            public string? CallerAid;
            public EPerms Rank;
            public string CallerName = "console";
            public bool IsConsole => CallerAid == null;
            public readonly List<string> Lines = new();

            public void Reply(string text)
            {
                foreach (var line in (text ?? "").Split('\n')) Lines.Add(line);
                if (IsConsole) DB.PrintInfo(text ?? "", "CMD");
            }

            public void Fail(string text)
            {
                foreach (var line in (text ?? "").Split('\n')) Lines.Add(line);
                if (IsConsole) DB.PrintWarn(text ?? "", "CMD");
            }

            /// <summary>The caller may act on this account (higher rank; console always).</summary>
            public bool Outranks(Account target) => IsConsole || Rank > AdminController.RankOf(target.Aid) || target.Aid == CallerAid && Rank >= EPerms.Owner;
        }

        public delegate void CommandHandler(CommandContext ctx, string[] args);

        public sealed class Command
        {
            public string Name = "";
            public EPerms DefaultRank;
            public string Usage = "";
            public string Description = "";
            public CommandHandler Handler = (c, a) => { };
        }

        static readonly Dictionary<string, Command> Registry = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Adds (or replaces) a command. name without "!" or "/"; minRank is the default, permissions.json may change it;
        /// usage like "mute &lt;name&gt; &lt;time&gt; [reason]". The handler answers with ctx.Reply / ctx.Fail.
        /// </summary>
        public static void Register(string name, EPerms minRank, string usage, CommandHandler handler, string description = "")
        {
            lock (Registry)
                Registry[name.Trim().TrimStart('!', '/')] = new Command { Name = name.Trim().TrimStart('!', '/').ToLowerInvariant(), DefaultRank = minRank, Usage = usage, Description = description, Handler = handler };
        }

        static CommandsController()
        {
            Register("help", EPerms.User, "help [command]", Help, "Commands you can use");
            Register("players", EPerms.Moderator, "players", Players, "Players online and in raids");
            Register("kick", EPerms.Moderator, "kick <name> [reason]", Kick, "Throw a player out of the menu or the raid");
            Register("ban", EPerms.Moderator, "ban <name|aid> [time e.g. 1d/12h/30m/perm] [reason]", Ban, "Ban an account (and its addresses, devices, MACs)");
            Register("banip", EPerms.Admin, "banip <ip|name> [time] [reason]", BanIp, "Ban an address (and the devices/MACs seen from it)");
            Register("unban", EPerms.Moderator, "unban <name|aid|ip|banId>", UnBan, "Lift bans");
            Register("bans", EPerms.Moderator, "bans", Bans, "Active bans");
            Register("resetpassword", EPerms.Admin, "resetpassword <name|all>", ResetPassword, "Ask a player (or everyone) to change the password at the next login");
            Register("setrank", EPerms.Admin, "setrank <name> <user|moderator|admin|owner|blocked>", SetRank, "Set an account's rank (below your own)");
            Register("setcategory", EPerms.Admin, "setcategory <name> <Default|Developer|UniqueId|ChatModerator|Emissary|number|rank>", SetCategory, "Name icon (rank = from the rank again)");
            Register("notify", EPerms.Admin, "notify <text>  or  notify <all|nickname> <small|alert|full> <text>", Notify, "Notice to players (\\n = new line)");
            Register("op", EPerms.Owner, "op <name>", Op, "Make an account Admin");
            Register("deop", EPerms.Owner, "deop <name>", DeOp, "Make an account User again");
            Register("setpermission", EPerms.Admin, "setpermission <name> <-1..3>", SetPerm, "Old form of setrank (numbers)");
            Register("registeruser", EPerms.Admin, "registeruser <username> <password>", RegisterUser, "Create an account");
            Register("listmatches", EPerms.Moderator, "listmatches", ListMatches, "All matches");
            Register("deletematches", EPerms.Admin, "deletematches", DeleteMatches, "Remove every match");
            Register("startmatch", EPerms.Admin, "startmatch <matchId>", StartMatch, "Start a waiting match now");
            Register("endmatch", EPerms.Admin, "endmatch <matchId>", EndMatch, "End a match and free its port");
            Register("hostport", EPerms.Admin, "hostport <nickname> <port>", HostPort, "Player hosts their next match on this port (0 = stop)");
            Register("traders", EPerms.User, "traders", Traders, "Restock countdown and sales");
            Register("restock", EPerms.Admin, "restock [traderId|all]", Restock, "Restock traders now");
            Register("sale", EPerms.Admin, "sale <traderId|all> <percent>", Sale, "Start a sale until the next restock (0 ends it)");
            Register("softshutdown", EPerms.Owner, "softshutdown [seconds] [text]", SoftShutdown, "Warn every player, then stop the server");
            Register("updatestop", EPerms.Owner, "updatestop [minutes] [text]  or  updatestop cancel", UpdateStop, "End every raid within N minutes (10), allow no new raids, stop the server once the last raid has ended");
            Register("restart", EPerms.Owner, "restart", Restart, "Restart the server program");
            Register("reload", EPerms.Owner, "reload", Reload, "Reload the server");
            Register("stop", EPerms.Owner, "stop", Stop, "Stop the server");
            Register("debug", EPerms.Owner, "debug", DebugEnable, "Debug output on");
        }

        // ---------------------------------------------------------------- permissions.json

        const string PermissionsPath = "Files/configs/permissions.json";
        const string PermissionsBasePath = "Files/configs/permissions_base.json";
        static Dictionary<string, EPerms> overrides = new(StringComparer.OrdinalIgnoreCase);
        static DateTime overridesTime = DateTime.MinValue;

        /// <summary>The minimum rank of a command: permissions.json "commands" entry, else the command's default.</summary>
        public static EPerms MinRank(Command command)
        {
            LoadOverrides();
            lock (Registry)
                return overrides.TryGetValue(command.Name, out var r) ? r : command.DefaultRank;
        }

        static void LoadOverrides()
        {
            try
            {
                if (!File.Exists(PermissionsPath) && File.Exists(PermissionsBasePath))
                    File.Copy(PermissionsBasePath, PermissionsPath);
                if (!File.Exists(PermissionsPath)) return;
                var time = File.GetLastWriteTimeUtc(PermissionsPath);
                if (time == overridesTime) return;
                var root = JObject.Parse(File.ReadAllText(PermissionsPath));
                var map = new Dictionary<string, EPerms>(StringComparer.OrdinalIgnoreCase);
                if (root["commands"] is JObject commands)
                    foreach (var p in commands.Properties())
                    {
                        if (AdminController.TryParseRank(p.Value.ToString(), out var rank)) map[p.Name] = rank;
                        else DB.PrintWarn($"permissions.json: \"{p.Name}\": \"{p.Value}\" is not a rank (User, Moderator, Admin, Owner)", "CMD");
                    }
                lock (Registry) overrides = map;
                overridesTime = time;
            }
            catch (Exception ex)
            {
                DB.PrintWarn("Files/configs/permissions.json unreadable (defaults used): " + ex.Message, "CMD");
                overridesTime = DateTime.UtcNow;
            }
        }

        /// <summary>The commands this rank may use, sorted.</summary>
        public static List<Command> CommandsFor(EPerms rank)
        {
            List<Command> all;
            lock (Registry) all = Registry.Values.ToList();
            return all.Where(c => rank >= MinRank(c)).OrderBy(c => c.Name).ToList();
        }

        // ---------------------------------------------------------------- running

        /// <summary>
        /// Runs one command line ("ban Bob 1d cheating"; a leading ! or / is ignored). callerAid null = the server
        /// console (Owner). Returns the answer lines (the console also prints them).
        /// </summary>
        public static List<string> Run(string? callerAid, string line)
        {
            var ctx = new CommandContext { CallerAid = callerAid };
            if (callerAid == null)
                ctx.Rank = EPerms.Owner;
            else
            {
                ctx.Rank = AdminController.RankOf(callerAid);
                var account = AccountController.FindAccount(callerAid);
                ctx.CallerName = CharacterController.NicknameOf(callerAid) ?? account?.Email ?? callerAid;
            }
            var parts = (line ?? "").Trim().TrimStart('!', '/').Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) { ctx.Fail("Type help for the commands."); return ctx.Lines; }
            Command? command;
            lock (Registry) Registry.TryGetValue(parts[0], out command);
            if (command == null || (ctx.Rank < MinRank(command) && !ctx.IsConsole))
            {
                // commands above the caller's rank look like unknown ones
                ctx.Fail($"Unknown command {parts[0]}. Type help for the commands you can use.");
                return ctx.Lines;
            }
            if (ctx.Rank == EPerms.Blocked) { ctx.Fail("You are blocked."); return ctx.Lines; }
            if (!ctx.IsConsole)
                DB.PrintInfo($"{ctx.CallerName} ({AdminController.RankName(ctx.Rank)}) runs: {string.Join(" ", parts)}", "CMD");
            try
            {
                command.Handler(ctx, parts[1..]);
            }
            catch (Exception ex)
            {
                ctx.Fail($"{command.Name} failed: {ex.Message}");
                DB.logger.Log("ERROR", "command " + line + "\n" + ex);
            }
            return ctx.Lines;
        }

        /// <summary>Server console (older callers): runs as Owner.</summary>
        public static void Run(string CommandName) => Run(null, CommandName);

        // ---------------------------------------------------------------- helpers

        /// <summary>An account by account id, username or character nickname (no case).</summary>
        public static Account? ResolveAccount(string? nameOrAid)
        {
            if (string.IsNullOrWhiteSpace(nameOrAid)) return null;
            string n = nameOrAid.Trim();
            var byAid = AccountController.FindAccount(n);
            if (byAid != null) return byAid;
            string? aid = CharacterController.AidOfNickname(n);
            if (aid != null) return AccountController.FindAccount(aid);
            return AccountController.FindAccountByEmail(n);
        }

        static string Who(Account a)
        {
            string? nick = CharacterController.NicknameOf(a.Aid);
            return (nick != null && nick != a.Email ? $"{nick} ({a.Email})" : a.Email) + $" [{a.Aid}]";
        }

        static string Rest(string[] x, int from) => x.Length > from ? string.Join(" ", x[from..]) : "";

        static void Push(string aid, string type, string title, string text, string? action = null)
        {
            var message = new JObject { ["type"] = type, ["text"] = text };
            if (!string.IsNullOrEmpty(title)) message["title"] = title;
            // 0.5.0 clients show their own modal for these (EFT.Reconstruction.ServerNotices: "action"); older ones the text
            if (action != null) message["action"] = action;
            NotifierController.Notice(aid, message, out _);
        }

        /// <summary>
        /// Throws an account out: a kick for its raid's game server (when in a started raid), out of the matching queue,
        /// a full-screen notice, and its sessions end a few seconds later (after the notice was picked up).
        /// Returns where it was ("raid", "queue", "menu").
        /// </summary>
        public static string KickAccount(Account account, string reason, string title, string type = "kick")
        {
            string where = "menu";
            if (MatchController.QueueKick(account.Aid, reason, type))
                where = "raid";
            else if (!MatchController.GetMatch(account.Aid).IsNew)
            {
                MatchController.Exit(account.Aid);
                where = "queue";
            }
            Push(account.Aid, "server_fullscreen", title, reason);
            string aid = account.Aid;
            Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(8));
                SessionController.RemoveAll(aid);
                lock (AccountController.ActiveAccountIds) AccountController.ActiveAccountIds.Remove(aid);
            });
            return where;
        }

        // ---------------------------------------------------------------- commands

        static void Help(CommandContext ctx, string[] x)
        {
            var list = CommandsFor(ctx.Rank);
            if (x.Length > 0)
            {
                var one = list.FirstOrDefault(c => c.Name.Equals(x[0].TrimStart('!', '/'), StringComparison.OrdinalIgnoreCase));
                if (one == null) { ctx.Fail($"No command {x[0]}."); return; }
                ctx.Reply(one.Usage + (one.Description != "" ? "  -  " + one.Description : "") + $"  (rank {AdminController.RankName(MinRank(one))})");
                return;
            }
            ctx.Reply($"Your rank: {AdminController.RankName(ctx.Rank)}. Commands:");
            foreach (var c in list)
                ctx.Reply("  " + c.Usage + (c.Description != "" ? "  -  " + c.Description : ""));
            if (ctx.IsConsole)
                ctx.Reply("Names can be a character nickname, a username or an account id (folder name in profiles).");
        }

        static void Players(CommandContext ctx, string[] x)
        {
            var online = SessionController.ActiveAccounts(300);
            var matches = MatchController.Snapshot();
            foreach (var m in matches) foreach (var u in m.Users) online.Add(u.sessionId);
            if (online.Count == 0) { ctx.Reply("Nobody online."); return; }
            ctx.Reply($"{online.Count} player(s):");
            foreach (var aid in online.OrderBy(a => CharacterController.NicknameOf(a) ?? a))
            {
                var account = AccountController.FindAccount(aid);
                if (account == null) continue;
                var m = matches.FirstOrDefault(mm => mm.Users.Any(u => u.sessionId == aid));
                string state = m == null ? "menu" : m.IsStarted ? $"in raid {m.Location} [{m.MatchId}]" : $"queue {m.Location}";
                string ip = ctx.Rank >= EPerms.Admin && account.Seen?.Ips.Count > 0 ? " " + account.Seen.Ips[^1] : "";
                ctx.Reply($"  {Who(account)} {AdminController.RankName(AdminController.RankOf(aid))}, {state}{ip}");
            }
        }

        static void Kick(CommandContext ctx, string[] x)
        {
            if (x.Length < 1) { ctx.Fail("Use: kick <name> [reason]"); return; }
            var account = ResolveAccount(x[0]);
            if (account == null) { ctx.Fail($"No player {x[0]}."); return; }
            if (!ctx.Outranks(account)) { ctx.Fail($"{account.Email} has the same or a higher rank."); return; }
            string reason = Rest(x, 1);
            string text = "You were kicked from the server" + (reason != "" ? ": " + reason : ".");
            string where = KickAccount(account, text, "Kicked");
            ctx.Reply($"{Who(account)} kicked ({where}).");
            ServerEvents.RaiseStaffNotice($"{ctx.CallerName} kicked {Who(account)} ({where})" + (reason != "" ? ": " + reason : ""));
        }

        static void Ban(CommandContext ctx, string[] x)
        {
            if (x.Length < 1) { ctx.Fail("Use: ban <name|aid> [time e.g. 1d/12h/perm] [reason]"); return; }
            var account = ResolveAccount(x[0]);
            if (account == null) { ctx.Fail($"No player {x[0]}."); return; }
            if (!ctx.Outranks(account)) { ctx.Fail($"{account.Email} has the same or a higher rank."); return; }
            int next = 1;
            long until = 0;
            if (x.Length > 1 && BanController.TryParseDuration(x[1], out long parsed)) { until = parsed; next = 2; }
            string reason = Rest(x, next);
            var ban = BanController.BanAccount(account, until, reason, ctx.CallerName);
            KickAccount(account, BanController.Message(ban), "Banned", "ban");
            ctx.Reply($"{Who(account)} banned {ban.ExpiryText()} (ban {ban.Id}; {ban.Ips.Count} address(es), {ban.Hwids.Count} device(s), {ban.Macs.Count} MAC(s)).");
            ServerEvents.RaiseStaffNotice($"{ctx.CallerName} banned {Who(account)} {ban.ExpiryText()}" + (reason != "" ? ": " + reason : ""));
        }

        static void BanIp(CommandContext ctx, string[] x)
        {
            if (x.Length < 1) { ctx.Fail("Use: banip <ip|name> [time] [reason]"); return; }
            string ip;
            if (BanController.IsIpAddress(x[0]))
                ip = NetAddress.Normalize(x[0]);
            else
            {
                var account = ResolveAccount(x[0]);
                if (account == null) { ctx.Fail($"{x[0]} is neither an address nor a player."); return; }
                if (!ctx.Outranks(account)) { ctx.Fail($"{account.Email} has the same or a higher rank."); return; }
                if (account.Seen == null || account.Seen.Ips.Count == 0) { ctx.Fail($"No address known for {account.Email}."); return; }
                ip = account.Seen.Ips[^1];
            }
            if (NetAddress.IsLoopback(ip) || NetAddress.IsThisMachine(ip)) { ctx.Fail($"{ip} is the server's own address."); return; }
            int next = 1;
            long until = 0;
            if (x.Length > 1 && BanController.TryParseDuration(x[1], out long parsed)) { until = parsed; next = 2; }
            string reason = Rest(x, next);
            var ban = BanController.BanIp(ip, until, reason, ctx.CallerName);
            int kicked = 0;
            foreach (var a in AccountController.AllAccounts().ToList())
                if (a.Seen != null && a.Seen.Ips.Contains(ip) && a.Permission < EPerms.Admin && SessionController.LastUsed(a.Aid) > 0)
                {
                    KickAccount(a, BanController.Message(ban), "Banned", "ban");
                    kicked++;
                }
            ctx.Reply($"Address {ip} banned {ban.ExpiryText()} (ban {ban.Id}; {ban.Hwids.Count} device(s), {ban.Macs.Count} MAC(s)); {kicked} account(s) thrown out.");
            ServerEvents.RaiseStaffNotice($"{ctx.CallerName} banned the address {ip} {ban.ExpiryText()}" + (reason != "" ? ": " + reason : ""));
        }

        static void UnBan(CommandContext ctx, string[] x)
        {
            if (x.Length < 1) { ctx.Fail("Use: unban <name|aid|ip|banId>"); return; }
            int removed = 0;
            string what = x[0];
            var account = BanController.IsIpAddress(x[0]) ? null : ResolveAccount(x[0]);
            if (account != null)
            {
                what = Who(account);
                removed += BanController.Unban(account.Aid);
                if (account.Permission == EPerms.Blocked)
                {
                    account.Permission = EPerms.User;
                    AccountController.Save(account);
                    removed++;
                }
            }
            removed += BanController.Unban(x[0]);
            if (removed == 0) { ctx.Fail($"No ban for {x[0]}."); return; }
            ctx.Reply($"Unbanned {what} ({removed} ban(s) lifted).");
            ServerEvents.RaiseStaffNotice($"{ctx.CallerName} unbanned {what}");
        }

        static void Bans(CommandContext ctx, string[] x)
        {
            var list = BanController.Active();
            if (list.Count == 0) { ctx.Reply("No active bans."); return; }
            foreach (var b in list.OrderBy(b => b.Created))
            {
                string target = b.Type == "aid" ? (AccountController.FindAccount(b.Value) is Account a ? Who(a) : b.Value) : "address " + b.Value;
                ctx.Reply($"  [{b.Id}] {target} {b.ExpiryText()} by {b.By}" + (b.Reason != "" ? ": " + b.Reason : "") +
                    $" ({b.Ips.Count} addr, {b.Hwids.Count} dev, {b.Macs.Count} MAC)");
            }
        }

        static void ResetPassword(CommandContext ctx, string[] x)
        {
            if (x.Length < 1) { ctx.Fail("Use: resetpassword <name|all>"); return; }
            var targets = new List<Account>();
            if (x[0].Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                if (!ctx.IsConsole && ctx.Rank < EPerms.Owner) { ctx.Fail("Only the owner can ask everyone."); return; }
                targets = AccountController.AllAccounts().Where(a => ctx.Outranks(a) || a.Aid == ctx.CallerAid).ToList();
            }
            else
            {
                var account = ResolveAccount(x[0]);
                if (account == null) { ctx.Fail($"No player {x[0]}."); return; }
                if (!ctx.Outranks(account) && account.Aid != ctx.CallerAid) { ctx.Fail($"{account.Email} has the same or a higher rank."); return; }
                targets.Add(account);
            }
            foreach (var a in targets)
            {
                a.PasswordResetRequested = true;
                AccountController.Save(a);
                Push(a.Aid, "server_fullscreen", "Password change requested",
                    "Your server admin asks you to change your password. Open the settings (Account) or log in again to change it.", "password_reset");
            }
            ctx.Reply(targets.Count == 1 ? $"{Who(targets[0])} is asked to change the password." : $"{targets.Count} accounts are asked to change the password.");
            ServerEvents.RaiseStaffNotice($"{ctx.CallerName} asked {(targets.Count == 1 ? Who(targets[0]) : targets.Count + " accounts")} to change the password");
        }

        static void ApplyRank(CommandContext ctx, Account account, EPerms rank)
        {
            if (!ctx.Outranks(account) && account.Aid != ctx.CallerAid) { ctx.Fail($"{account.Email} has the same or a higher rank."); return; }
            if (!ctx.IsConsole && rank >= ctx.Rank) { ctx.Fail($"You can only give ranks below your own ({AdminController.RankName(ctx.Rank)})."); return; }
            var before = AdminController.RankOf(account.Aid);
            account.Permission = rank;
            AccountController.Save(account);
            ctx.Reply($"{Who(account)}: {AdminController.RankName(before)} -> {AdminController.RankName(rank)}" +
                (AdminController.RankOf(account.Aid) != rank ? $" (still {AdminController.RankName(AdminController.RankOf(account.Aid))}: server.json admins / ban)" : ""));
            ServerEvents.RaiseStaffNotice($"{ctx.CallerName} set the rank of {Who(account)} to {AdminController.RankName(rank)}");
        }

        static void SetRank(CommandContext ctx, string[] x)
        {
            if (x.Length < 2 || !AdminController.TryParseRank(x[1], out var rank)) { ctx.Fail("Use: setrank <name> <user|moderator|admin|owner|blocked>"); return; }
            var account = ResolveAccount(x[0]);
            if (account == null) { ctx.Fail($"No player {x[0]}."); return; }
            ApplyRank(ctx, account, rank);
        }

        static void SetPerm(CommandContext ctx, string[] x)
        {
            // Reconstruction fix (0.5.0): the check was inverted ("> 2" refused the only valid form) and parsing threw
            if (x.Length < 2 || !int.TryParse(x[1], out int perm) || perm < -1 || perm > 3) { ctx.Fail("Use: setpermission <name> <-1..3>  (-1 blocked, 0 user, 1 moderator, 2 admin, 3 owner)"); return; }
            var account = ResolveAccount(x[0]);
            if (account == null) { ctx.Fail($"No player {x[0]}."); return; }
            ApplyRank(ctx, account, (EPerms)perm);
        }

        static void Op(CommandContext ctx, string[] x)
        {
            var account = x.Length > 0 ? ResolveAccount(x[^1]) : null;
            if (account == null) { ctx.Fail("Use: op <name>"); return; }
            ApplyRank(ctx, account, EPerms.Admin);
        }

        static void DeOp(CommandContext ctx, string[] x)
        {
            var account = x.Length > 0 ? ResolveAccount(x[0]) : null;
            if (account == null) { ctx.Fail("Use: deop <name>"); return; }
            ApplyRank(ctx, account, EPerms.User);
        }

        static void SetCategory(CommandContext ctx, string[] x)
        {
            if (x.Length < 2) { ctx.Fail("Use: setcategory <name> <Default|Developer|UniqueId|ChatModerator|Emissary|number|rank>  (several: Developer,UniqueId)"); return; }
            var account = ResolveAccount(x[0]);
            if (account == null) { ctx.Fail($"No player {x[0]}."); return; }
            if (!ctx.Outranks(account) && account.Aid != ctx.CallerAid) { ctx.Fail($"{account.Email} has the same or a higher rank."); return; }
            string value = Rest(x, 1).Trim();
            int? flags = 0;
            if (value.Equals("rank", StringComparison.OrdinalIgnoreCase) || value.Equals("auto", StringComparison.OrdinalIgnoreCase))
                flags = null;
            else
                foreach (var part in value.Split(new[] { ',', '|', '+', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (AdminController.MemberCategories.TryGetValue(part, out int f)) flags |= f;
                    else if (part.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && int.TryParse(part.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out int h)) flags |= h;
                    else if (int.TryParse(part, out int n) && n >= 0) flags |= n;
                    else { ctx.Fail($"Unknown category {part}. Known: {string.Join(", ", AdminController.MemberCategories.Keys)}, a number, or rank."); return; }
                }
            account.MemberCategory = flags;
            AccountController.Save(account);
            ctx.Reply($"{Who(account)}: name icon {(flags == null ? "from the rank" : flags.ToString())} (now {AdminController.MemberCategoryOf(account.Aid)}).");
            ServerEvents.RaiseStaffNotice($"{ctx.CallerName} set the name icon of {Who(account)} to {(flags == null ? "rank default" : flags.ToString())}");
        }

        /// <summary>
        /// notify &lt;text&gt; (everyone, alert) or notify &lt;all|nickname&gt; &lt;small|alert|full&gt; &lt;text&gt; (2026-11-29): small =
        /// the corner notification, alert = the same with the alert icon, full = the game's error screen with an OK
        /// button. Only clients 0.4.2+ show it (NotifierController.Notice).
        /// </summary>
        static void Notify(CommandContext ctx, string[] x)
        {
            string[] styles = { "small", "alert", "full" };
            if (x.Length < 1) { ctx.Fail("Use: notify <text>  or  notify <all|nickname> <small|alert|full> <text>"); return; }
            string target = "all", style = "alert";
            string text;
            if (x.Length >= 3 && styles.Contains(x[1].ToLowerInvariant()))
            {
                target = x[0];
                style = x[1].ToLowerInvariant();
                text = Rest(x, 2);
            }
            else
                text = Rest(x, 0);
            text = text.Replace("\\n", "\n");
            string type = style == "small" ? "server_message" : style == "alert" ? "server_alert" : "server_fullscreen";
            var message = new JObject { ["type"] = type, ["text"] = text };
            if (style == "full")
                message["title"] = "Server message";
            string? channel = null;
            if (!target.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                var account = ResolveAccount(target);
                if (account == null) { ctx.Fail($"No player {target}."); return; }
                channel = account.Aid;
            }
            int sent = NotifierController.Notice(channel, message, out int skipped);
            ctx.Reply($"Notice sent to {sent} player(s)" + (skipped > 0 ? $"; {skipped} on an older client could not get it" : "") +
                (sent == 0 && skipped == 0 ? (channel == null ? " (nobody online)" : $" ({target} is not online)") : ""));
        }

        static int shutdownPending;

        /// <summary>
        /// softshutdown [seconds] [text] (2026-11-29): every player online sees the error screen "The server will shut
        /// down in N seconds" with a countdown (default 30), then the server stops and the console closes.
        /// </summary>
        static void SoftShutdown(CommandContext ctx, string[] x)
        {
            int seconds = 30;
            int first = 0;
            if (x.Length > 0 && int.TryParse(x[0], out int s))
            {
                seconds = Math.Clamp(s, 5, 3600);
                first = 1;
            }
            if (Interlocked.Exchange(ref shutdownPending, 1) == 1)
            {
                ctx.Fail("A shutdown is already counting down.");
                return;
            }
            string text = x.Length > first ? string.Join(" ", x[first..]).Replace("\\n", "\n") : "";
            if (text == "")
                text = $"The server will shut down in {seconds} seconds. Finish what you are doing; anything not saved by then may be lost.";
            var message = new JObject
            {
                ["type"] = "server_shutdown",
                ["title"] = "Server shutting down",
                ["text"] = text,
                ["seconds"] = seconds
            };
            int sent = NotifierController.Notice(null, message, out int skipped);
            ctx.Reply($"Shutdown in {seconds} s; told {sent} player(s)" + (skipped > 0 ? $", {skipped} on an older client could not be told" : ""));
            new Thread(() =>
            {
                Thread.Sleep(TimeSpan.FromSeconds(seconds));
                DB.PrintInfo("Shutting down now", "Shutdown");
                try { ServerLibClass.Stop(); }
                catch (Exception e) { DB.PrintWarn("Stop failed: " + e.Message, "Shutdown"); }
                Environment.Exit(0);
            }) { IsBackground = true, Name = "SoftShutdown" }.Start();
        }

        /// <summary>updatestop [minutes] [text] / updatestop cancel (0.5.3, UpdateStopController).</summary>
        static void UpdateStop(CommandContext ctx, string[] x)
        {
            if (x.Length > 0 && x[0].Equals("cancel", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Reply(UpdateStopController.Cancel());
                return;
            }
            int minutes = 10;
            int first = 0;
            if (x.Length > 0 && int.TryParse(x[0], out int m))
            {
                minutes = Math.Clamp(m, 1, 120);
                first = 1;
            }
            string text = x.Length > first ? string.Join(" ", x[first..]).Replace("\\n", "\n") : "";
            ctx.Reply(UpdateStopController.Start(minutes, text));
        }

        static void DebugEnable(CommandContext ctx, string[] x)
        {
            ArgumentHandler.Debug = true;
            ctx.Reply("Debug has been enabled!");
        }

        static void Restart(CommandContext ctx, string[] x)
        {
            var path = AppDomain.CurrentDomain.FriendlyName;
            ProcessStartInfo Info = new ProcessStartInfo();
            Info.Arguments = "/C timeout /T 3 && \"" + path + "\"";
            Info.FileName = "cmd.exe";
            Process.Start(Info);
            try { SessionController.Flush(); } catch (Exception) { }
            if (ctx.IsConsole) Console.Clear();
            Environment.Exit(0);
        }

        static void Reload(CommandContext ctx, string[] x)
        {
            ServerLibClass.Stop();
            ServerLibClass.Init();
        }

        static void Stop(CommandContext ctx, string[] x)
        {
            ServerLibClass.Stop();
            ctx.Reply("Server stopped.");
        }

        static IEnumerable<string> TraderIds() =>
            Modding.GameFiles.Files("assort").Select(f => Path.GetFileNameWithoutExtension(f)!);

        static void Traders(CommandContext ctx, string[] x)
        {
            foreach (var id in TraderIds())
            {
                long left = TraderStock.SecondsToRestock(id);
                int sale = TraderStock.SalePercent(id);
                ctx.Reply($"{id}: restock in {(left > 0 ? TimeSpan.FromSeconds(left).ToString() : "never")}{(sale > 0 ? $", sale -{sale}%" : "")}");
            }
        }

        static void Restock(CommandContext ctx, string[] x)
        {
            var ids = x.Length < 1 || x[0] == "all" ? TraderIds().ToList() : new List<string> { x[0] };
            foreach (var id in ids) TraderStock.RestockNow(id);
            ctx.Reply($"Restocked {ids.Count} trader(s). Players see it when they reopen or reload the trader.");
        }

        static void Sale(CommandContext ctx, string[] x)
        {
            if (x.Length < 2 || !int.TryParse(x[1], out int percent)) { ctx.Fail("Use: sale <traderId|all> <percent>"); return; }
            var ids = x[0] == "all" ? TraderIds().ToList() : new List<string> { x[0] };
            foreach (var id in ids) TraderStock.SetSale(id, percent);
            ctx.Reply(percent > 0 ? $"Sale -{percent}% at {ids.Count} trader(s) until their next restock." : $"Sale ended at {ids.Count} trader(s).");
        }

        static void ListMatches(CommandContext ctx, string[] x)
        {
            var matches = MatchController.Snapshot();
            if (matches.Count == 0) { ctx.Reply("No matches."); return; }
            foreach (var m in matches)
                ctx.Reply($"[{m.MatchId}] {m.Location}/{m.Mode} {(m.IsStarted ? "started" : "waiting")} {m.Ip}:{m.Port} ({m.HostType}) players: {m.Users.Count}");
        }

        static void DeleteMatches(CommandContext ctx, string[] x)
        {
            MatchController.ClearAll();
            ctx.Reply("Matches Cleared!");
        }

        static void StartMatch(CommandContext ctx, string[] x)
        {
            if (x.Length < 1) { ctx.Fail("Use: startmatch <matchId>"); return; }
            ctx.Reply(MatchController.ForceStart(x[0]) ? $"Match {x[0]} started." : $"No match {x[0]}.");
        }

        static void EndMatch(CommandContext ctx, string[] x)
        {
            if (x.Length < 1) { ctx.Fail("Use: endmatch <matchId>"); return; }
            ctx.Reply(MatchController.EndMatch(x[0]) ? $"Match {x[0]} ended." : $"No match {x[0]}.");
        }

        static void HostPort(CommandContext ctx, string[] x)
        {
            if (x.Length < 2 || !int.TryParse(x[1], out int port) || port < 0 || port > 65535)
            {
                ctx.Fail("Use: hostport <nickname> <port>   (port 0 = stop hosting)");
                return;
            }
            var account = ResolveAccount(x[0]);
            if (account == null) { ctx.Fail($"No player {x[0]}."); return; }
            MatchController.SetHostPort(account.Aid, port);
            ctx.Reply(port == 0 ? $"{x[0]} no longer hosts." : $"{x[0]} hosts their next match on port {port}.");
        }

        static void RegisterUser(CommandContext ctx, string[] x)
        {
            // Reconstruction fix (0.5.0): x[0]/x[1] were read before the length check (crash), and the plain password was
            // stored while the game logs in with its MD5 hex, so these accounts could never log in
            if (x.Length < 2)
            {
                ctx.Fail("Use: registeruser <username> <password>");
                return;
            }
            string result = AccountController.Register(new Requests.Register { email = x[0], pass = PasswordHash.ClientHashOf(x[1]) });
            if (result == "ALREADY_IN_USE") ctx.Fail($"The username {x[0]} is taken.");
            else if (result == "INVALID") ctx.Fail(AccountController.UsernameProblem(x[0]) ?? "This username cannot be used.");
            else if (result == "BANNED") ctx.Fail("Refused: banned address.");
            else ctx.Reply($"Account {x[0]} created (AID {result}).");
        }
    }
}
