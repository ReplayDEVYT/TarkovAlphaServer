using NetCoreServer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Controllers;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>
    /// Group (party) requests of client 0.1.0.1002 (ported from 0.1.0.1191, GClass202 imethod_7..22): bodies
    /// {location} / {uid} / {groupId} / {groupId, uid} as JSON. Rules: Controllers/GroupController. Errors are sent
    /// as errmsg (the client shows them; 1191 showed accept/decline errors only).
    /// </summary>
    public class ClientGroup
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

        static bool Answer(HttpsBackendSession session, string? error, string what)
        {
            if (error != null) Debug.PrintWarn($"{what}: {error}", "Groups");
            Utils.SendUnityResponse(session, error == null ? ResponseControl.GetBody("null") : ResponseControl.GetBody("null", 228, error));
            return true;
        }

        /// <summary>0.5.0 (2026-12-03, user: group screen "preview of teammates"): {"ids": [profile ids]} (at most 5) ->
        /// [{"_id", "look"}], look = the profile JSON of what the character wears (ProfilesController.LookOfProfile),
        /// for the group screen's 3D line-up. Logged-in players only.</summary>
        [HTTP("POST", "/client/match/group/looks")]
        public static bool Looks(HttpRequest request, HttpsBackendSession session)
        {
            var sessionId = Utils.GetSessionId(session.Headers);
            var list = new JArray();
            if (!string.IsNullOrEmpty(sessionId) && Body(request)["ids"] is JArray ids)
                foreach (var id in ids.Take(5))
                {
                    string? look = ProfilesController.LookOfProfile(id.ToString());
                    if (look != null) list.Add(new JObject { ["_id"] = id.ToString(), ["look"] = look });
                }
            Utils.SendUnityResponse(session, ResponseControl.GetBody(list.ToString(Formatting.None)));
            return true;
        }

        [HTTP("POST", "/client/match/group/status")]
        public static bool Status(HttpRequest request, HttpsBackendSession session)
        {
            var sessionId = Utils.GetSessionId(session.Headers);
            var status = GroupController.GetStatus(sessionId, S(Body(request), "location"), out string? error);
            Utils.SendUnityResponse(session, status == null
                ? ResponseControl.GetBody("null", 228, error ?? "Group status failed")
                : ResponseControl.GetBody(JsonConvert.SerializeObject(status)));
            return true;
        }

        [HTTP("POST", "/client/match/group/create")]
        public static bool Create(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            return Answer(session, GroupController.Create(Utils.GetSessionId(session.Headers), S(Body(request), "location")), "create");
        }

        [HTTP("POST", "/client/match/group/delete")]
        public static bool Delete(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            return Answer(session, GroupController.Delete(Utils.GetSessionId(session.Headers), S(Body(request), "groupId")), "delete");
        }

        [HTTP("POST", "/client/match/group/invite/send")]
        public static bool InviteSend(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            return Answer(session, GroupController.SendInvite(Utils.GetSessionId(session.Headers), S(Body(request), "uid")), "invite");
        }

        [HTTP("POST", "/client/match/group/invite/cancel")]
        public static bool InviteCancel(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            return Answer(session, GroupController.CancelInvite(Utils.GetSessionId(session.Headers), S(Body(request), "uid")), "cancel invite");
        }

        [HTTP("POST", "/client/match/group/invite/accept")]
        public static bool InviteAccept(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            return Answer(session, GroupController.AcceptInvite(Utils.GetSessionId(session.Headers), S(Body(request), "uid")), "accept invite");
        }

        [HTTP("POST", "/client/match/group/invite/decline")]
        public static bool InviteDecline(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            return Answer(session, GroupController.DeclineInvite(Utils.GetSessionId(session.Headers), S(Body(request), "uid")), "decline invite");
        }

        [HTTP("POST", "/client/match/group/leave")]
        public static bool Leave(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            return Answer(session, GroupController.Leave(Utils.GetSessionId(session.Headers), S(Body(request), "groupId")), "leave");
        }

        [HTTP("POST", "/client/match/group/player/remove")]
        public static bool PlayerRemove(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            var body = Body(request);
            return Answer(session, GroupController.RemovePlayer(Utils.GetSessionId(session.Headers), S(body, "groupId"), S(body, "uid")), "remove player");
        }

        [HTTP("POST", "/client/match/group/transfer")]
        public static bool Transfer(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            var body = Body(request);
            return Answer(session, GroupController.Transfer(Utils.GetSessionId(session.Headers), S(body, "groupId"), S(body, "uid")), "transfer");
        }

        [HTTP("POST", "/client/match/group/looking/start")]
        public static bool LookingStart(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            return Answer(session, GroupController.SetLooking(Utils.GetSessionId(session.Headers), true), "looking start");
        }

        [HTTP("POST", "/client/match/group/looking/stop")]
        public static bool LookingStop(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            return Answer(session, GroupController.SetLooking(Utils.GetSessionId(session.Headers), false), "looking stop");
        }

        [HTTP("POST", "/client/match/group/exit_from_menu")]
        public static bool ExitFromMenu(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            GroupController.ExitFromMenu(Utils.GetSessionId(session.Headers));
            return Answer(session, null, "exit from menu");
        }
    }
}
