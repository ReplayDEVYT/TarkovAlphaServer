using NetCoreServer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Controllers;
using ServerLib.Json.Classes;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    public class ClientGame
    {

        [HTTP("POST", "/client/game/keepalive")]
        public static bool GameKeepalive(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string SessionId = Utils.GetSessionId(session.Headers);
            Utilities.Debug.PrintDebug($"User ({SessionId}) is still in the server!");
            Utils.SendUnityResponse(session, ResponseControl.NullResponse());
            return true;
        }

        [HTTP("POST", "/client/game/version/validate")]
        public static bool GameVersionValidate(HttpRequest request, HttpsBackendSession session)
        {
            //REQ stuff
            string resp;
            Utils.PrintRequest(request, session);
            string SessionId = Utils.GetSessionId(session.Headers);
            string Uncompressed = ResponseControl.DeCompressReq(request.BodyBytes);
            Utilities.Debug.PrintDebug(Uncompressed);
            Requests.Validate validate = JsonConvert.DeserializeObject<Requests.Validate>(Uncompressed);
            if (AccountController.FindAccount(SessionId) != null)
            {
                Utilities.Debug.PrintDebug($"User ({SessionId}) connected with client version {validate.version.ToString()}");
            }
            else
            {
                Utilities.Debug.PrintDebug($"Unknown User connected with client version {validate.version.ToString()}");
            }
            var rsp = ResponseControl.NullResponse();
            Utils.SendUnityResponse(session, rsp);
            return true;
        }

        /// <summary>
        /// {"email","pass","version","device_id","develop","macs"} -> GClass155 {aid, token, ...}.
        /// 0.5.0 (2026-12-01): "token" is a random session token (SessionController); the game sends it back as the X-WSSE
        /// Username (client 0.5.0 GClass183) and every route resolves it to the account id. Old clients send "aid" there,
        /// which works only with security.allowLegacyAidSessions. A refused ban: err 205, errmsg with the reason, data
        /// {banTime} (the login screen adds "Account is blocked until ..."). "passwordResetRequested": an admin asked
        /// for a new password (client 0.5.0 shows the prompt, EFT.Reconstruction.PasswordResetPromptRecon).
        /// </summary>
        [HTTP("POST", "/client/game/login")]
        public static bool GameLoging(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string Uncompressed = ResponseControl.DeCompressReq(request.BodyBytes);
            Requests.Login? login = null;
            try { login = JsonConvert.DeserializeObject<Requests.Login>(Uncompressed); } catch (JsonException) { }
            // 2026-12-01: no login without the server's required client mods running (ModController.MissingAtLogin)
            string? modsMissing = ModController.MissingAtLogin(login?.mods);
            if (modsMissing != null)
            {
                Debug.logger.Log("MODS", $"login of {login?.email} refused from {session.RemoteIp}: {modsMissing}");
                Utils.SendUnityResponse(session, ResponseControl.GetBody("null", 206, modsMissing));
                return true;
            }
            var result = AccountController.LoginFull(login, session.RemoteIp);
            string rsp;
            if (result.Ok)
            {
                var account = result.Account!;
                var response = new JObject
                {
                    ["lang"] = "en",
                    ["aid"] = result.Aid,
                    ["activeProfileId"] = result.Aid,
                    ["token"] = result.Token,
                    ["nickname"] = account.Email,
                    ["taxonomy"] = "105",
                    ["rank"] = AdminController.RankName(AdminController.RankOf(result.Aid)),
                    ["passwordResetRequested"] = account.PasswordResetRequested
                };
                rsp = ResponseControl.GetBody(response.ToString(Formatting.None));
            }
            else if (result.Error == "BANNED" && result.Ban != null)
            {
                var data = new JObject { ["banTime"] = result.Ban.Until };
                rsp = ResponseControl.GetBody(data.ToString(Formatting.None), 205, BanController.Message(result.Ban));
            }
            else if (result.Error == "LOCKED")
                rsp = ResponseControl.GetBody("null", 206, "Too many wrong passwords. Wait a few minutes and try again.");
            else
                rsp = ResponseControl.GetBody("null", 206, "Login failed: wrong username or password.");
            Utils.SendUnityResponse(session, rsp);
            return true;
        }

        [HTTP("POST", "/client/game/logout")]
        public static bool GameLogout(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string SessionId = Utils.GetSessionId(session.Headers);
            if (SessionId.Length > 0)
            {
                try { ClanController.OnLogout(SessionId); } catch (Exception e) { Utilities.Debug.PrintError("clan logout: " + e.Message, "CLANS"); }
                var character = CharacterController.GetCharacter(SessionId);
                if (character != null) Handlers.SaveHandler.SaveCharacter(SessionId, character);
                MatchController.Exit(SessionId);
                // 0.5.0: the token ends here (a legacy account-id session has none to end)
                AccountController.SessionLogout(SessionId, Utils.GetSessionToken(session.Headers));
                Utilities.ServerEvents.RaisePlayerLogout(SessionId); // 2026-12-06: modding API v2
            }
            var rsp = ResponseControl.GetBody("{\"status\": \"ok\"}");
            Utils.SendUnityResponse(session, rsp);
            return true;
        }
    }
}
