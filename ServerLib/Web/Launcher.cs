using NetCoreServer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Controllers;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>
    /// Launcher routes (zlib bodies, text answers). 0.5.0 (2026-12-01): login answers the session token (not the account
    /// id); profile/get and profile/remove need that session (X-WSSE, or "token" in the body) and only ever touch the
    /// caller's own account; nothing returns a password; server/connect no longer sends the whole server.json.
    /// </summary>
    public class Launcher
    {
        static void SendText(HttpsBackendSession session, string text)
        {
            var rsp = ResponseControl.CompressRsp(text);
            session.SendResponse(Utils.BuildResponse(session.Response, 200, "text/plain; charset=UTF-8", rsp, "deflate"));
        }

        static string Body(HttpRequest request)
        {
            try { return ResponseControl.DeCompressReq(request.BodyBytes); }
            catch (Exception) { return request.Body ?? ""; }
        }

        /// <summary>The caller's account id: X-WSSE session, else a "token" in a JSON body, else a bare token body.</summary>
        static string Caller(HttpsBackendSession session, string body, out string token)
        {
            token = Utils.GetSessionToken(session.Headers);
            string aid = Utils.GetSessionId(session.Headers);
            if (aid.Length > 0) return aid;
            string candidate = body.Trim();
            try
            {
                if (candidate.StartsWith("{"))
                    candidate = JObject.Parse(candidate)["token"]?.ToString() ?? "";
            }
            catch (JsonException) { candidate = ""; }
            token = candidate;
            return Utils.ResolveSession(candidate, session.RemoteIp);
        }

        [HTTP("POST", "/launcher/profile/login")]
        public static bool LauncherLogin(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            Json.Classes.Requests.Login? login = null;
            try { login = JsonConvert.DeserializeObject<Json.Classes.Requests.Login>(Body(request)); } catch (JsonException) { }
            var result = AccountController.LoginFull(login, session.RemoteIp);
            SendText(session, result.Ok ? result.Token! : result.Error == "BANNED" ? "BANNED" : "FAILED");
            return true;
        }

        [HTTP("POST", "/launcher/profile/register")]
        public static bool LauncherRegister(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            Json.Classes.Requests.Register? register = null;
            try { register = JsonConvert.DeserializeObject<Json.Classes.Requests.Register>(Body(request)); } catch (JsonException) { }
            SendText(session, register == null ? "INVALID" : AccountController.Register(register));
            return true;
        }

        /// <summary>The caller's own account: {aid, username, rank, memberCategory, hasCharacter}; "null" without a session.</summary>
        [HTTP("POST", "/launcher/profile/get")]
        public static bool LauncherGet(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string aid = Caller(session, Body(request), out _);
            var account = aid.Length > 0 ? AccountController.FindAccount(aid) : null;
            if (account == null)
            {
                SendText(session, "null");
                return true;
            }
            var info = new JObject
            {
                ["aid"] = account.Aid,
                ["email"] = account.Email,
                ["rank"] = AdminController.RankName(AdminController.RankOf(account.Aid)),
                ["memberCategory"] = AdminController.MemberCategoryOf(account.Aid),
                ["hasCharacter"] = CharacterController.NicknameOf(account.Aid) != null,
                ["passwordResetRequested"] = account.PasswordResetRequested
            };
            SendText(session, info.ToString(Formatting.None));
            return true;
        }

        [HTTP("POST", "/launcher/server/connect")]
        public static bool LauncherServerConnect(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            var server = ConfigController.Configs.Server;
            // 0.5.0: only what a launcher needs (server.json also holds admins, the Discord webhook, ...)
            var info = new JObject
            {
                ["backendUrl"] = (HTTPServer.HttpsEnabled ? "https://" : "http://") + server.Ip + ":" + server.Port,
                ["name"] = server.Name,
                ["version"] = server.Version
            };
            SendText(session, info.ToString(Formatting.None));
            return true;
        }

        /// <summary>{"password": MD5 hex, "token"?}: deletes the caller's own account (session + password needed).</summary>
        [HTTP("POST", "/launcher/profile/remove")]
        public static bool LauncherRemove(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string body = Body(request);
            string aid = Caller(session, body, out _);
            string? password = null;
            try { password = JObject.Parse(body)["password"]?.ToString(); } catch (JsonException) { }
            var account = aid.Length > 0 ? AccountController.FindAccount(aid) : null;
            if (account == null || !AccountController.CheckPassword(account, password))
            {
                Utilities.Debug.PrintWarn($"Account removal refused (no session or wrong password) from {session.RemoteIp}", "ACCOUNT");
                SendText(session, "FAILED");
                return true;
            }
            SendText(session, AccountController.RemoveAccount(aid));
            return true;
        }
    }
}
