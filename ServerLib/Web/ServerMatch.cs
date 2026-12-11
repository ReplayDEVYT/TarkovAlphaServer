using NetCoreServer;
using Newtonsoft.Json;
using ServerLib.Controllers;
using ServerLib.Utilities;
using System.Net;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>
    /// Matchmaking endpoints that the stock 2016 client never calls: for game-server processes,
    /// for players who host, and for debugging. See MatchController.
    /// </summary>
    public class ServerMatch
    {
        public static string? RemoteIp(HttpsBackendSession session)
        {
            try
            {
                return (session.Socket?.RemoteEndPoint as IPEndPoint)?.Address.ToString();
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }

        /// <summary>How this request reached the backend (for MatchController.AddressFor).</summary>
        public static MatchController.ClientEndpoint Endpoint(HttpsBackendSession session)
        {
            var ep = new MatchController.ClientEndpoint { Remote = RemoteIp(session) ?? "", Host = session.HostHeader };
            try
            {
                ep.Local = (session.Socket?.LocalEndPoint as IPEndPoint)?.Address.ToString() ?? "";
            }
            catch (ObjectDisposedException) { }
            return ep;
        }

        /// <summary>
        /// Why the player's last match ended before the raid ("" = nothing to tell): game server did not start in time,
        /// exited, ... The game asks after matching failed and shows it (EFT.Reconstruction.RaidConnectionNotice).
        /// </summary>
        [HTTP("POST", "/client/match/problem")]
        public static bool MatchProblem(HttpRequest request, HttpsBackendSession session)
        {
            var sessionId = Utils.GetSessionId(session.Headers);
            string text = MatchController.TakeProblem(sessionId);
            Utils.SendUnityResponse(session, ResponseControl.GetBody(JsonConvert.SerializeObject(text)));
            return true;
        }

        /// <summary>
        /// The backend's own machine. 2026-11-29: also its own interface addresses. A backend bound to one address (a
        /// VPS on its public IP) hands its game servers that address (HTTPServer.LocalUrl), so their requests come from
        /// it, not 127.0.0.1: /server/loot and /server/ammo answered 403 and online raids had no exits and flat damage.
        /// </summary>
        static bool IsLoopback(string? ip) => !string.IsNullOrWhiteSpace(ip) && NetAddress.IsThisMachine(ip);

        /// <summary>The X-Match-Secret header of a game server's request, or "".</summary>
        static string SecretOf(HttpsBackendSession session)
        {
            foreach (var pair in session.Headers)
                if (string.Equals(pair.Key, "X-Match-Secret", StringComparison.OrdinalIgnoreCase)) return pair.Value.Trim();
            return "";
        }

        /// <summary>
        /// Who may control a match (game-server routes). 0.5.0 (2026-12-01): the backend's own machine; a request with the
        /// match's secret (X-Match-Secret, given to the game server as -matchSecret= or to the hosting player in
        /// /client/profile/status "matchSecret"); or, with security.allowMatchIpAuth (default on, older game servers
        /// started by hand), the address the match was handed out to.
        /// </summary>
        static bool MayControl(HttpsBackendSession session, MatchController.MatchData? match)
        {
            var ip = RemoteIp(session);
            if (IsLoopback(ip)) return true;
            if (match == null || ip == null) return false;
            string secret = SecretOf(session);
            if (secret.Length > 0) return Utilities.PasswordHash.SameSecret(secret, match.Secret);
            if (ConfigController.Configs.Server?.Security?.AllowMatchIpAuth == false) return false;
            if (ip.StartsWith("::ffff:")) ip = ip.Substring(7);
            return ip == match.Ip;
        }

        /// <summary>Loopback, or any running match's secret (routes not tied to one match: /server/ammo, /server/loot).</summary>
        static bool IsGameServer(HttpsBackendSession session) =>
            IsLoopback(RemoteIp(session)) || MatchController.FindBySecret(SecretOf(session)) != null;

        /// <summary>The character with this profile id and the match its account is in (null when none).</summary>
        static (Json.Classes.Character.Base? found, MatchController.MatchData? match) ProfileAndMatch(string profileId)
        {
            var found = CharacterController.FindByProfileId(profileId);
            MatchController.MatchData? match = null;
            if (found != null)
            {
                var (m, isNew) = MatchController.GetMatch(found.Aid);
                if (!isNew) match = m;
            }
            return (found, match);
        }

        internal static void SendJson(HttpsBackendSession session, object value, int code = 200)
        {
            session.SendResponse(Utils.BuildResponse(session.Response, code, "application/json", JsonConvert.SerializeObject(value)));
        }

        static object Describe(MatchController.MatchData m) => new
        {
            matchId = m.MatchId,
            location = m.Location,
            mode = m.Mode,
            ip = m.Ip,
            port = m.Port,
            hostType = m.HostType.ToString(),
            hostId = m.HostId,
            started = m.IsStarted,
            serverReady = m.ServerReady,
            createdAt = m.CreatedAt,
            startedAt = m.StartedAt,
            raidSeconds = Math.Max(0, (ConfigController.Configs.Server?.Matchmaking ?? new ServerLib.Json.MatchmakingConfig()).RaidMinutes) * 60,
            reconnectSeconds = (ConfigController.Configs.Server?.Matchmaking ?? new ServerLib.Json.MatchmakingConfig()).ReconnectSeconds,
            groupSpawnRadius = (ConfigController.Configs.Server?.Matchmaking ?? new ServerLib.Json.MatchmakingConfig()).GroupSpawnRadius,
            // world clock (Utilities/WorldClock): the game server starts the raid at this time and runs it this fast
            worldTime = WorldClock.Now().ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            timeAcceleration = WorldClock.Acceleration,
            // where the raid's bots run (EFT.Reconstruction.RaidServer): "server", "host" or "off"
            bots = m.Bots,
            // 0.5.0 (2026-12-01): bot caps for this map (server.json "bots", ServerConfig.Bots.cs)
            botLimits = (ConfigController.Configs.Server?.Bots ?? new ServerLib.Json.ServerConfig.BotsConfig()).For(m.Location),
            // 0.5.0: the game server refuses UNET joins without a valid ticket (/server/match/ticket/...)
            requireJoinTicket = ConfigController.Configs.Server?.Security?.RequireJoinTicket ?? true,
            // 0.5.0: refuse inventory commands the server's item copy cannot apply (matchmaking.strictItemCopy)
            strictItemCopy = (ConfigController.Configs.Server?.Matchmaking ?? new ServerLib.Json.MatchmakingConfig()).StrictItemCopy,
            // 0.5.0: "sessionId" (the account id, which was the login session) is no longer sent; RaidServer never used it
            players = m.Users.Select(u => new
            {
                group = u.group,
                profileId = CharacterController.GetCharacter(u.sessionId)?.Id,
                nickname = CharacterController.GetCharacter(u.sessionId)?.Info?.Nickname,
                memberCategory = AdminController.MemberCategoryOf(u.sessionId)
            })
        };

        /// <summary>All matches. Loopback only.</summary>
        [HTTP("GET", "/server/match/list")]
        public static bool List(HttpRequest request, HttpsBackendSession session)
        {
            if (!IsLoopback(RemoteIp(session))) { SendJson(session, new { error = "forbidden" }, 403); return true; }
            SendJson(session, MatchController.Snapshot().Select(Describe).ToList());
            return true;
        }

        /// <summary>A game server asks what it is hosting: location, mode, the players to expect.</summary>
        [HTTP("GET", "/server/match/info/{matchId}")]
        public static bool Info(HttpRequest request, HttpsBackendSession session)
        {
            var match = MatchController.FindById(session.HttpParam["matchId"]);
            if (!MayControl(session, match)) { SendJson(session, new { error = "forbidden" }, 403); return true; }
            if (match == null) { SendJson(session, new { error = "no such match" }, 404); return true; }
            SendJson(session, Describe(match));
            return true;
        }

        /// <summary>A game server reports it is listening on the match's port (needed when matchmaking.requireServerReady is on).</summary>
        [HTTP("GET", "/server/match/ready/{matchId}")]
        public static bool Ready(HttpRequest request, HttpsBackendSession session)
        {
            var id = session.HttpParam["matchId"];
            var match = MatchController.FindById(id);
            if (!MayControl(session, match)) { SendJson(session, new { error = "forbidden" }, 403); return true; }
            SendJson(session, new { ok = MatchController.SetServerReady(id) });
            return true;
        }

        /// <summary>A game server reports the raid is over; the match is removed and its port freed.</summary>
        [HTTP("GET", "/server/match/end/{matchId}")]
        public static bool End(HttpRequest request, HttpsBackendSession session)
        {
            var id = session.HttpParam["matchId"];
            var match = MatchController.FindById(id);
            if (!MayControl(session, match)) { SendJson(session, new { error = "forbidden" }, 403); return true; }
            SendJson(session, new { ok = MatchController.EndMatch(id) });
            return true;
        }

        /// <summary>
        /// 0.5.0 (2026-12-01): a game server checks the join ticket a player sent in UNET msg 147. {"ok":true} or
        /// {"ok":false,"reason":"..."} (wrong/missing ticket, not in this match, banned). Loopback or the match's secret.
        /// </summary>
        [HTTP("GET", "/server/match/ticket/{matchId}/{profileId}/{ticket}")]
        public static bool Ticket(HttpRequest request, HttpsBackendSession session)
        {
            var match = MatchController.FindById(session.HttpParam["matchId"]);
            // always 200 with ok/reason (the game server reads only the body)
            if (!MayControl(session, match)) { SendJson(session, new { ok = false, reason = match == null ? "no such match" : "forbidden" }); return true; }
            string matchId = session.HttpParam["matchId"], profileId = session.HttpParam["profileId"];
            string? reason = MatchController.CheckTicket(matchId, profileId, session.HttpParam["ticket"]);
            if (reason != null)
                Debug.PrintWarn($"Join ticket of {profileId} for match [{matchId}] refused: {reason}", "MatchController");
            SendJson(session, new { ok = reason == null, reason = reason ?? "" });
            return true;
        }

        /// <summary>
        /// 0.5.0: kicks/bans for the players of this match, polled by its game server every few seconds; taken actions
        /// are cleared. {"actions":[{"type":"kick","profileId":"..","reason":".."}]}. Loopback or the match's secret.
        /// </summary>
        [HTTP("GET", "/server/match/actions/{matchId}")]
        public static bool Actions(HttpRequest request, HttpsBackendSession session)
        {
            var match = MatchController.FindById(session.HttpParam["matchId"]);
            if (!MayControl(session, match)) { SendJson(session, new { error = "forbidden" }, 403); return true; }
            SendJson(session, new { actions = MatchController.TakeActions(session.HttpParam["matchId"]) });
            return true;
        }

        /// <summary>
        /// A game server reports that a player left or disconnected, so the backend no longer reports them
        /// as "Busy" in that match (which would block their next queue). The match ends once empty.
        /// </summary>
        [HTTP("GET", "/server/match/leave/{profileId}")]
        public static bool Leave(HttpRequest request, HttpsBackendSession session)
        {
            var profileId = session.HttpParam["profileId"];
            var (found, match) = ProfileAndMatch(profileId);
            if (!MayControl(session, match)) { SendJson(session, new { error = "forbidden" }, 403); return true; }
            if (found != null && match != null) MatchController.Exit(found.Aid);
            SendJson(session, new { ok = match != null });
            return true;
        }

        /// <summary>
        /// 2026-12-10: a game server reports that a player died in its raid; the gear is removed from the stored profile
        /// at once (GameProfile.Died), so closing the game on the death screen keeps nothing. Loopback or the match's
        /// secret / address; the player must still be in a match.
        /// </summary>
        [HTTP("GET", "/server/match/died/{profileId}")]
        public static bool Died(HttpRequest request, HttpsBackendSession session)
        {
            var profileId = session.HttpParam["profileId"];
            var (found, match) = ProfileAndMatch(profileId);
            if (match == null || !MayControl(session, match)) { SendJson(session, new { ok = false }, match == null ? 200 : 403); return true; }
            bool ok = found != null && Responders.GameProfile.Died(found.Aid, match.MatchId);
            SendJson(session, new { ok });
            return true;
        }

        /// <summary>
        /// A game server fetches the profile of a player who joined it (the client only sends its profile id).
        /// Plain JSON in the same format as /client/game/profile/list. Allowed from loopback or from the
        /// address of the match that player is in.
        /// </summary>
        /// <summary>Game server: is this player a server admin (in-raid admin tools, RaidServer.method_OnAdmin). Same
        /// access rule as /server/profile.</summary>
        [HTTP("GET", "/server/admin/{profileId}")]
        public static bool AdminCheck(HttpRequest request, HttpsBackendSession session)
        {
            var profileId = session.HttpParam["profileId"];
            var (found, match) = ProfileAndMatch(profileId);
            if (!MayControl(session, match)) { SendJson(session, new { error = "forbidden" }, 403); return true; }
            SendJson(session, new { admin = AdminController.IsAdminProfile(profileId) });
            return true;
        }

        [HTTP("GET", "/server/profile/{profileId}")]
        public static bool Profile(HttpRequest request, HttpsBackendSession session)
        {
            var profileId = session.HttpParam["profileId"];
            var (found, match) = ProfileAndMatch(profileId);
            if (!MayControl(session, match)) { SendJson(session, new { error = "forbidden" }, 403); return true; }
            if (found == null) { SendJson(session, new { error = "no such profile" }, 404); return true; }
            // 0.5.0: Info.MemberCategory (0.8 EMemberCategory flags) for the name icon others see in the raid; the game
            // server forwards this JSON as the player's profile to every client (ProfileZip)
            string json = Json.Classes.Converters.ToJson(found);
            try
            {
                var root = Newtonsoft.Json.Linq.JObject.Parse(json);
                if (root["Info"] is Newtonsoft.Json.Linq.JObject info)
                    info["MemberCategory"] = AdminController.MemberCategoryOf(found.Aid);
                json = root.ToString(Formatting.None);
            }
            catch (Exception) { }
            var rsp = session.Response.MakeGetResponse(json, "application/json");
            session.SendResponse(rsp);
            return true;
        }

        /// <summary>
        /// Asset bundles a client needs before it can show this player: the prefab of every item the
        /// player carries plus their head/body/feet/hands. JSON string[]; the game server puts the union
        /// for all players of the match into its join answer (147). Same access rule as /server/profile.
        /// </summary>
        [HTTP("GET", "/server/profile/{profileId}/bundles")]
        public static bool ProfileBundles(HttpRequest request, HttpsBackendSession session)
        {
            var profileId = session.HttpParam["profileId"];
            var (found, match) = ProfileAndMatch(profileId);
            if (!MayControl(session, match)) { SendJson(session, new { error = "forbidden" }, 403); return true; }
            if (found == null) { SendJson(session, new { error = "no such profile" }, 404); return true; }

            var bundles = new HashSet<string>();
            var items = DatabaseController.DataBase.Items;
            if (found.Inventory?.Items != null && items != null)
                foreach (var item in found.Inventory.Items)
                    if (item?.Tpl != null && items.TryGetValue(item.Tpl, out var template))
                    {
                        var path = template?.Props?.Prefab?.Path;
                        if (!string.IsNullOrEmpty(path)) bundles.Add(path);
                    }
            var look = found.Customization;
            foreach (var part in new[] { look?.Head, look?.Body, look?.Feet, look?.Hands })
                if (!string.IsNullOrEmpty(part?.Path)) bundles.Add(part.Path);
            // 2026-12-03: a voice ported from EFT 1.0 has its own bundle
            if (found.Info?.Voice != null && ClientCustomization.GoldenVoices.TryGetValue(found.Info.Voice, out var voiceBundle))
                bundles.Add(voiceBundle);
            SendJson(session, bundles.ToArray());
            return true;
        }

        /// <summary>
        /// Current health of a player's body parts for the game server's damage model: plain text, seven
        /// comma-separated numbers in the client's EBodyPart order (Head, Chest, Stomach, LeftArm, RightArm,
        /// LeftLeg, RightLeg). Same access rule as /server/profile.
        /// </summary>
        [HTTP("GET", "/server/profile/{profileId}/health")]
        public static bool ProfileHealth(HttpRequest request, HttpsBackendSession session)
        {
            var profileId = session.HttpParam["profileId"];
            var (found, match) = ProfileAndMatch(profileId);
            if (!MayControl(session, match)) { SendJson(session, new { error = "forbidden" }, 403); return true; }
            if (found == null) { SendJson(session, new { error = "no such profile" }, 404); return true; }
            var parts = found.Health?.BodyPartsHealth;
            var values = new[] { parts?.Head, parts?.Chest, parts?.Stomach, parts?.LeftArm, parts?.RightArm, parts?.LeftLeg, parts?.RightLeg }
                .Select(p => (p?.CurrAndMaxValue?.CurrentValue ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture));
            session.SendResponse(session.Response.MakeGetResponse(string.Join(",", values), "text/plain"));
            return true;
        }

        /// <summary>
        /// Bullet damage of every item template that has one, for the game server's damage model: plain text,
        /// one "templateId damage" per line. Loopback only (the backend starts its game servers locally).
        /// </summary>
        [HTTP("GET", "/server/ammo")]
        public static bool Ammo(HttpRequest request, HttpsBackendSession session)
        {
            if (!IsGameServer(session)) { SendJson(session, new { error = "forbidden" }, 403); return true; }
            var sb = new System.Text.StringBuilder();
            var items = DatabaseController.DataBase.Items;
            if (items != null)
                foreach (var pair in items)
                {
                    var damage = pair.Value?.Props?.Damage;
                    if (damage != null && damage > 0) sb.Append(pair.Key).Append(' ').Append(damage.Value).Append('\n');
                }
            session.SendResponse(session.Response.MakeGetResponse(sb.ToString(), "text/plain"));
            return true;
        }

        /// <summary>
        /// Loot data of one location for the game server's loot generator (EFT/Reconstruction/RaidLoot.cs):
        /// Files/loot/{locationId}.json = spawn rules (editable), the scene's loot containers and loose-loot
        /// points (written by Tools/extract_loot_points.py). 404 when the location has none. Loopback only.
        /// </summary>
        [HTTP("GET", "/server/loot/{locationId}")]
        public static bool Loot(HttpRequest request, HttpsBackendSession session)
        {
            if (!IsGameServer(session)) { SendJson(session, new { error = "forbidden" }, 403); return true; }
            string id = session.HttpParam["locationId"];
            string? path = id.Contains('/') || id.Contains('\\') || id.Contains("..") ? null : Modding.GameFiles.PathOf("loot/" + id + ".json"); // 2026-12-06: or a mod's
            if (path == null)
            {
                SendJson(session, new { error = "no loot data" }, 404);
                return true;
            }
            session.SendResponse(session.Response.MakeGetResponse(File.ReadAllText(path), "application/json"));
            return true;
        }

        /// <summary>
        /// Loot data for an offline raid, which the game generates itself (EFT/Reconstruction/RaidLoot.cs,
        /// smethod_OfflineLoot): {"location": Files/loot/{locationId}.json, "tables": Files/loot/tables.json}.
        /// Plain JSON (not zlib), read by the game with its own web request. Open to any address: the same data
        /// decides loot online, where the game server reads it through /server/loot/.
        /// </summary>
        [HTTP("GET", "/client/raid/loot/{locationId}")]
        public static bool ClientRaidLoot(HttpRequest request, HttpsBackendSession session)
        {
            string id = session.HttpParam["locationId"];
            string? path = id.Contains('/') || id.Contains('\\') || id.Contains("..") || id == "tables" ? null : Modding.GameFiles.PathOf("loot/" + id + ".json"); // 2026-12-06: or a mod's
            if (path == null)
            {
                SendJson(session, new { error = "no loot data" }, 404);
                return true;
            }
            string tables = Modding.GameFiles.Text("loot/tables.json") ?? "null";
            string body = "{\"location\":" + File.ReadAllText(path) + ",\"tables\":" + tables + "}";
            session.SendResponse(session.Response.MakeGetResponse(body, "application/json"));
            return true;
        }

        /// <summary>
        /// A logged-in player sets how long the matches they create wait for other players, in seconds
        /// (0 = the server's startDelaySeconds; capped at maxStartDelaySeconds). Sent by the game right
        /// before each queue (EFT.Reconstruction.MatchOptions).
        /// </summary>
        [HTTP("POST", "/client/match/wait/{seconds}")]
        public static bool MatchWait(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            var sessionId = Utils.GetSessionId(session.Headers);
            if (!int.TryParse(session.HttpParam["seconds"], out int seconds) || seconds < 0)
            {
                Utils.SendUnityResponse(session, ResponseControl.GetBody("null", 400, "Invalid wait"));
                return true;
            }
            int kept = MatchController.SetWaitSeconds(sessionId, seconds);
            Debug.PrintInfo(kept == 0 ? $"{sessionId}: matches wait the server default" : $"{sessionId}: new matches wait {kept} s for players", "MatchController");
            Utils.SendUnityResponse(session, ResponseControl.GetBody("true"));
            return true;
        }

        // Removed 2026-11-18: POST /client/match/group/{name} (typed group name). Groups are 1191's parties now
        // (/client/match/group/create, status, invite/..., the route would have caught those too). Released clients
        // that still post group/- get the server's empty answer for unknown URLs and queue as before.

        /// <summary>
        /// A logged-in player gives the address others connect to when he hosts ("-" = the address the backend sees,
        /// or matchmaking.hostPublicIp for a host on the backend's machine). Sent before each queue
        /// (EFT.Reconstruction.MatchOptions).
        /// </summary>
        [HTTP("POST", "/client/match/host/ip/{ip}")]
        public static bool HostIp(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            var sessionId = Utils.GetSessionId(session.Headers);
            string ip = Uri.UnescapeDataString(session.HttpParam["ip"] ?? "").Trim();
            if (ip == "-" || ip.Length > 253 || ip.Any(char.IsWhiteSpace)) ip = "";
            MatchController.SetHostIp(sessionId, ip);
            if (ip != "") Debug.PrintInfo($"{sessionId}: others connect to {ip} when this player hosts", "MatchController");
            Utils.SendUnityResponse(session, ResponseControl.GetBody("true"));
            return true;
        }

        /// <summary>
        /// Where the bots of this player's raids run: server (the game server, default), host (a player's game) or off.
        /// Sent before each queue (EFT.Reconstruction.MatchOptions). 2026-11-30: a match runs its creator's setting;
        /// players with another setting join it too unless one side sent /client/match/sameoptions/1.
        /// </summary>
        [HTTP("POST", "/client/match/bots/{mode}")]
        public static bool Bots(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            var sessionId = Utils.GetSessionId(session.Headers);
            MatchController.SetBotsMode(sessionId, session.HttpParam["mode"]);
            Debug.PrintInfo($"{sessionId}: bots {MatchController.BotsModeOf(sessionId)}", "MatchController");
            Utils.SendUnityResponse(session, ResponseControl.GetBody("true"));
            return true;
        }

        /// <summary>
        /// Reconstruction fix (2026-11-30): "Only join matches with the same options as above" (1/0, off by default). With
        /// 1 the player only joins matches with his bots setting and his own matches take only such players. Sent before
        /// each queue (EFT.Reconstruction.MatchOptions).
        /// </summary>
        [HTTP("POST", "/client/match/sameoptions/{on}")]
        public static bool SameOptions(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            var sessionId = Utils.GetSessionId(session.Headers);
            string on = (session.HttpParam["on"] ?? "0").Trim().ToLowerInvariant();
            bool sameOnly = on == "1" || on == "true";
            MatchController.SetSameOptionsOnly(sessionId, sameOnly);
            Debug.PrintInfo($"{sessionId}: same options only {(sameOnly ? "on" : "off")}", "MatchController");
            Utils.SendUnityResponse(session, ResponseControl.GetBody("true"));
            return true;
        }

        /// <summary>
        /// "Allow late joining" (1/0): with 0 the player never joins a raid in progress and his own matches take nobody
        /// once started. Sent before each queue (EFT.Reconstruction.MatchOptions).
        /// </summary>
        [HTTP("POST", "/client/match/latejoin/{allow}")]
        public static bool LateJoin(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            var sessionId = Utils.GetSessionId(session.Headers);
            bool allow = (session.HttpParam["allow"] ?? "1").Trim() != "0";
            MatchController.SetLateJoin(sessionId, allow);
            if (!allow) Debug.PrintInfo($"{sessionId}: no late joining", "MatchController");
            Utils.SendUnityResponse(session, ResponseControl.GetBody("true"));
            return true;
        }

        /// <summary>
        /// A logged-in player registers the port they host matches on (0 = stop hosting).
        /// With matchmaking.mode "auto", their next match is hosted by them on this port.
        /// </summary>
        [HTTP("POST", "/client/match/host/port/{port}")]
        public static bool HostPort(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            var sessionId = Utils.GetSessionId(session.Headers);
            if (!int.TryParse(session.HttpParam["port"], out int port) || port < 0 || port > 65535)
            {
                Utils.SendUnityResponse(session, ResponseControl.GetBody("null", 400, "Invalid port"));
                return true;
            }
            MatchController.SetHostPort(sessionId, port);
            Debug.PrintInfo(port == 0 ? $"{sessionId} stopped hosting" : $"{sessionId} hosts matches on port {port}", "MatchController");
            Utils.SendUnityResponse(session, ResponseControl.GetBody("true"));
            return true;
        }
    }
}
