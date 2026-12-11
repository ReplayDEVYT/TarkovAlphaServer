using NetCoreServer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Controllers;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>
    /// 0.5.0 (2026-12-01): clan routes (Controllers/ClanController). Same answer style as the chat routes: reads answer
    /// data = the JSON text as a string; changes answer data null or an error (code 1, errmsg). Creating a clan and the
    /// clan stash are items/moving actions ("ClanCreate", "ClanStashOpen", "ClanStashClose"; ItemController).
    /// </summary>
    public class ClientClan
    {
        static JObject Body(HttpRequest request)
        {
            try
            {
                string text = ResponseControl.DeCompressReq(request.BodyBytes);
                return string.IsNullOrWhiteSpace(text) ? new JObject() : JObject.Parse(text);
            }
            catch (Exception)
            {
                return new JObject();
            }
        }

        static string S(JObject body, string key) => body[key]?.ToString() ?? "";

        static bool? B(JObject body, string key) => body[key] != null && body[key]!.Type == JTokenType.Boolean ? body.Value<bool>(key) : null;

        static string Aid(HttpsBackendSession session) => Utils.GetSessionId(session.Headers);

        static bool Answer(HttpsBackendSession session, string? error)
        {
            Utils.SendUnityResponse(session, error == null ? ResponseControl.GetBody("null") : ResponseControl.GetBody("null", 1, error));
            return true;
        }

        static bool Text(HttpsBackendSession session, string json)
        {
            Utils.SendUnityResponse(session, ResponseControl.GetBody(JsonConvert.SerializeObject(json)));
            return true;
        }

        static bool Refuse(HttpsBackendSession session) => Answer(session, "Not logged in.");

        [HTTP("POST", "/client/clan/info")]
        public static bool Info(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Text(session, ClanController.Info(aid));
        }

        [HTTP("POST", "/client/clan/log")]
        public static bool Log(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            string json = ClanController.LogOf(aid, out string? error);
            return error != null ? Answer(session, error) : Text(session, json);
        }

        /// <summary>Online clan members for the matchmaking panel: [{_id (profile id), aid, name, level, side}].</summary>
        [HTTP("POST", "/client/clan/online")]
        public static bool Online(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            var list = new JArray();
            foreach (var (member, name, level, side) in ClanController.OnlineMembers(aid))
            {
                var ch = CharacterController.GetCharacter(member);
                list.Add(new JObject { ["_id"] = ch?.Id ?? "", ["aid"] = member, ["name"] = name, ["level"] = level, ["side"] = side });
            }
            return Text(session, list.ToString(Formatting.None));
        }

        /// <summary>{name}: player name (or account id).</summary>
        [HTTP("POST", "/client/clan/invite")]
        public static bool Invite(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, ClanController.Invite(aid, S(Body(request), "name")));
        }

        [HTTP("POST", "/client/clan/invite/cancel")]
        public static bool InviteCancel(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, ClanController.CancelInvite(aid, S(Body(request), "name")));
        }

        /// <summary>{clanId}.</summary>
        [HTTP("POST", "/client/clan/accept")]
        public static bool Accept(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, ClanController.Accept(aid, S(Body(request), "clanId")));
        }

        [HTTP("POST", "/client/clan/decline")]
        public static bool Decline(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, ClanController.Decline(aid, S(Body(request), "clanId")));
        }

        [HTTP("POST", "/client/clan/leave")]
        public static bool Leave(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, ClanController.Leave(aid));
        }

        /// <summary>{name}.</summary>
        [HTTP("POST", "/client/clan/kick")]
        public static bool Kick(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, ClanController.Kick(aid, S(Body(request), "name")));
        }

        /// <summary>{name, rank: owner|officer|member}.</summary>
        [HTTP("POST", "/client/clan/rank")]
        public static bool Rank(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            var b = Body(request);
            return Answer(session, ClanController.SetRank(aid, S(b, "name"), S(b, "rank")));
        }

        /// <summary>{stash?: bool, membersMayTake?: bool}.</summary>
        [HTTP("POST", "/client/clan/settings")]
        public static bool Settings(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            var b = Body(request);
            return Answer(session, ClanController.Settings(aid, B(b, "stash"), B(b, "membersMayTake")));
        }

        /// <summary>2026-12-02: every clan by XP (the window's clans leaderboard).</summary>
        [HTTP("POST", "/client/clan/leaderboard")]
        public static bool Leaderboard(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Text(session, ClanController.Board(aid));
        }

        /// <summary>2026-12-02: {motto}.</summary>
        [HTTP("POST", "/client/clan/motto")]
        public static bool Motto(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, ClanController.SetMotto(aid, S(Body(request), "motto")));
        }

        [HTTP("POST", "/client/clan/disband")]
        public static bool Disband(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, ClanController.Disband(aid));
        }

        /// <summary>{uid (profile id), location}: invites an online clan member to the leader's group even when they are
        /// not on the map's screen; they get a push with JOIN.</summary>
        [HTTP("POST", "/client/match/group/invite/clan")]
        public static bool GroupInvite(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            var b = Body(request);
            return Answer(session, GroupController.SendClanInvite(aid, S(b, "uid")));
        }
    }
}
