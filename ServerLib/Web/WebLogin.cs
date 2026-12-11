using NetCoreServer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Controllers;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>
    /// Web account routes (plain JSON bodies). 0.5.0 (2026-12-01): login answers the session token; delete needs that
    /// session (X-WSSE or "token") and the password ("password", MD5 hex like the game sends), and only deletes the
    /// caller's own account. Bodies (password hashes) are no longer printed on the console.
    /// </summary>
    public class WebLogin
    {
        [HTTP("POST", "/webprofile/login")]
        public static bool GameStart(HttpRequest request, HttpsBackendSession session)
        {
            Json.Classes.Requests.Login? login = null;
            try { login = JsonConvert.DeserializeObject<Json.Classes.Requests.Login>(request.Body); } catch (JsonException) { }
            var result = AccountController.LoginFull(login, session.RemoteIp);
            session.SendResponse(session.Response.MakeGetResponse(result.Ok ? result.Token! : result.Error == "BANNED" ? "BANNED" : "FAILED"));
            return true;
        }

        [HTTP("POST", "/webprofile/register")]
        public static bool LauncherRegister(HttpRequest request, HttpsBackendSession session)
        {
            Json.Classes.Requests.Register? register = null;
            try { register = JsonConvert.DeserializeObject<Json.Classes.Requests.Register>(request.Body); } catch (JsonException) { }
            session.SendResponse(session.Response.MakeGetResponse(register == null ? "INVALID" : AccountController.Register(register)));
            return true;
        }

        [HTTP("POST", "/webprofile/delete")]
        public static bool LauncherDelete(HttpRequest request, HttpsBackendSession session)
        {
            JObject? body = null;
            try { body = JObject.Parse(request.Body); } catch (JsonException) { }
            string aid = Utils.GetSessionId(session.Headers);
            if (aid.Length == 0)
                aid = Utils.ResolveSession(body?["token"]?.ToString() ?? "", session.RemoteIp);
            var account = aid.Length > 0 ? AccountController.FindAccount(aid) : null;
            string resp = "FAILED";
            if (account != null && AccountController.CheckPassword(account, body?["password"]?.ToString()))
                resp = AccountController.DeleteAccount(aid);
            else
                Utilities.Debug.PrintWarn($"Web account deletion refused (no session or wrong password) from {session.RemoteIp}", "ACCOUNT");
            session.SendResponse(session.Response.MakeGetResponse(resp));
            return true;
        }
    }
}
