using NetCoreServer;
using ServerLib.Controllers;
using ServerLib.Utilities;
using ServerLib.Utilities.Helpers;
using static ServerLib.Web.HTTPServer;
using ServerLib.Responders;
using Newtonsoft.Json;

namespace ServerLib.Web
{
    public class ClientGameProfile
    {
        [HTTP("POST", "/client/game/profile/list")]
        public static bool ProfileList(HttpRequest request, HttpsBackendSession session)
        {
            //REQ stuff
            string SessionId = Utils.GetSessionId(session.Headers);
            Utils.PrintRequest(request, session);

            var rsp = GameProfile.ProfileList(SessionId);
            Utils.SendUnityResponse(session, rsp);
            return true;
        }

      
        [HTTP("POST", "/client/game/profile/select")]
        public static bool ProfileSelect(HttpRequest request, HttpsBackendSession session)
        {
            //REQ stuff
            string SessionId = Utils.GetSessionId(session.Headers);
            Utils.PrintRequest(request, session);

            var rsp = GameProfile.ProfileSelect(SessionId, session.HostHeader, Utils.GetSessionToken(session.Headers));
            Utils.SendUnityResponse(session, rsp);
            return true;
        }

        /// <summary>0.5.0 fix (2026-12-01): the game asks for new notifier links when a long poll is refused (403, e.g. after
        /// a server restart); there was no such route, the empty answer crashed its notification manager (GClass749) and
        /// chat / server notices stopped until the next login. Same links as the profile select.</summary>
        [HTTP("POST", "/client/notifier/channel/create")]
        public static bool NotifierChannelCreate(HttpRequest request, HttpsBackendSession session)
        {
            string SessionId = Utils.GetSessionId(session.Headers);
            Utils.PrintRequest(request, session);
            if (string.IsNullOrEmpty(SessionId))
            {
                Utils.SendUnityResponse(session, ResponseControl.GetBody("null", 1, "Not logged in."));
                return true;
            }
            Utils.SendUnityResponse(session, GameProfile.ProfileSelect(SessionId, session.HostHeader, Utils.GetSessionToken(session.Headers)));
            return true;
        }

        [HTTP("POST", "/client/game/profile/create")]
        public static bool ProfileCreate(HttpRequest request, HttpsBackendSession session)
        {
            //REQ stuff
            string SessionId = Utils.GetSessionId(session.Headers);
            Utils.PrintRequest(request, session);
            string Uncompressed = ResponseControl.DeCompressReq(request.BodyBytes);

            var rsp = GameProfile.ProfileCreate(SessionId, Uncompressed);
            Utils.SendUnityResponse(session, rsp);
            return true;
        }

        [HTTP("POST", "/client/game/profile/save")]
        public static bool ProfileSave(HttpRequest request, HttpsBackendSession session)
        {
            //REQ stuff
            string SessionId = Utils.GetSessionId(session.Headers);
            Utils.PrintRequest(request, session);
            string Uncompressed = ResponseControl.DeCompressReq(request.BodyBytes);

            var rsp = GameProfile.Save(SessionId, Uncompressed);
            Utils.SendUnityResponse(session, rsp);
            return true;
        }

        [HTTP("POST", "/client/game/profile/nickname/reserved")]
        public static bool ProfileNicknameReserved(HttpRequest request, HttpsBackendSession session)
        {
            //REQ stuff
            string SessionId = Utils.GetSessionId(session.Headers);
            Utils.PrintRequest(request, session);
            string resp = AccountController.GetReservedNickname(SessionId);
            // RPS
            var rsp = ResponseControl.GetBody($"\"{resp}\"");
            Utils.SendUnityResponse(session, rsp);
            return true;
        }

        [HTTP("POST", "/client/game/profile/nickname/validate")]
        public static bool ProfileNicknameValidate(HttpRequest request, HttpsBackendSession session)
        {
            //REQ stuff
            Utils.PrintRequest(request, session);
            string Uncompressed = ResponseControl.DeCompressReq(request.BodyBytes);
            // RPS
            var rsp = GameProfile.ProfileNicknameValidate(Uncompressed);
            Utils.SendUnityResponse(session, rsp);
            return true;
        }

        [HTTP("POST", "/client/game/profile/nickname/change")]
        public static bool ProfileNicknameChange(HttpRequest request, HttpsBackendSession session)
        {
            //REQ stuff
            string SessionId = Utils.GetSessionId(session.Headers);
            Utils.PrintRequest(request, session);
            string Uncompressed = ResponseControl.DeCompressReq(request.BodyBytes);

            var nickname = CharacterController.ChangeNickname(Uncompressed, SessionId);
            var resp = ResponseControl.GetBody("{\"status\": 0, \"nicknamechangedate\": " + TimeHelper.UnixTimeNow_Int() + "}");
            if (nickname == "taken")
            {
                resp = ResponseControl.GetBody("null", 216, "The nickname is already in use");
            }

            if (nickname == "tooshort")
            {
                resp = ResponseControl.GetBody("null", 225, "The nickname is too short");
            }
            // RPS
            Utils.SendUnityResponse(session, resp);
            return true;
        }

        [HTTP("POST", "/client/game/profile/items/moving")]
        public static bool ProfileItemsMoving(HttpRequest request, HttpsBackendSession session)
        {
            //REQ stuff
            string SessionId = Utils.GetSessionId(session.Headers);
            Utils.PrintRequest(request, session);
            string Uncompressed = ResponseControl.DeCompressReq(request.BodyBytes);
            Console.WriteLine("Items Moving: " + Uncompressed);
            var body = JsonConvert.DeserializeObject<dynamic>(Uncompressed);
            Debug.PrintDebug(body.ToString());
            string moved = ItemController.HandleMoving(SessionId, body);
            // a refused QuestAccept/QuestComplete answers with its error code, so the client keeps the quest's status
            string resp = QuestController.LastErrorCode != 0
                ? ResponseControl.GetBody(moved, QuestController.LastErrorCode, JsonConvert.SerializeObject(QuestController.LastErrorMessage ?? "Quest error"))
                : ResponseControl.GetBody(moved);
            // RPS
            Utils.SendUnityResponse(session, resp);
            return true;
        }

        [HTTP("POST", "/client/profile/status")]
        public static bool ProfileStatus(HttpRequest request, HttpsBackendSession session)
        {
            //REQ stuff
            string SessionId = Utils.GetSessionId(session.Headers);
            Utils.PrintRequest(request, session);

            var rsp = GameProfile.ProfileStatus(SessionId, ServerMatch.Endpoint(session));
            Utils.SendUnityResponse(session, rsp);
            return true;
        }
    }
}
