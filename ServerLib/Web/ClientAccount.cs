using NetCoreServer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Controllers;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>
    /// Account requests from the game's login screen (before login, so no session): create an account and reset a
    /// forgotten password. Bodies come zlib-compressed like every /client request; "pass" is the MD5 hex the game
    /// makes of the typed password (LoginScreen.method_4), the same value /client/game/login receives.
    /// 0.5.0 (2026-12-01): account options of a logged-in player (settings screen, password prompt): change username,
    /// change password, wipe the character. Passwords are the client's MD5 hex as well.
    /// Answers: {"err":0,"data":"..."} on success, err 1 with errmsg on failure.
    /// </summary>
    public class ClientAccount
    {
        static JObject? ReadBody(HttpRequest request)
        {
            try
            {
                return JObject.Parse(ResponseControl.DeCompressReq(request.BodyBytes));
            }
            catch
            {
                try { return JObject.Parse(request.Body); } catch { return null; }
            }
        }

        static bool Answer(HttpsBackendSession session, string? error, string data = "ok")
        {
            string rsp = error == null
                ? ResponseControl.GetBody(JsonConvert.SerializeObject(data))
                : ResponseControl.GetBody("null", 1, JsonConvert.SerializeObject(error));
            Utils.SendUnityResponse(session, rsp);
            return true;
        }

        static List<string>? Macs(JObject? body) => (body?["macs"] as JArray)?.Select(t => t.ToString()).ToList();

        /// <summary>{"email","pass","device_id"?,"macs"?} -> the new account id. The game then logs in and creates the character.</summary>
        [HTTP("POST", "/client/account/register")]
        public static bool Register(HttpRequest request, HttpsBackendSession session)
        {
            var body = ReadBody(request);
            string email = body?["email"]?.ToString().Trim() ?? "";
            string pass = body?["pass"]?.ToString() ?? "";
            if (email.Length == 0 || pass.Length == 0)
                return Answer(session, "Enter a username and a password.");
            var problem = AccountController.UsernameProblem(email);
            if (problem != null)
                return Answer(session, problem);
            if (AccountController.IsEmailAlreadyInUse(email))
                return Answer(session, "An account with this username already exists.");
            string id = AccountController.Register(new Json.Classes.Requests.Register
            {
                email = email,
                pass = pass,
                device_id = body?["device_id"]?.ToString(),
                macs = Macs(body)
            });
            if (id == "BANNED")
                return Answer(session, "You are banned from this server.");
            if (id == "ALREADY_IN_USE")
                return Answer(session, "An account with this username already exists.");
            if (id == "INVALID")
                return Answer(session, "This username cannot be used.");
            Utilities.Debug.PrintInfo($"Account created from the game: {email} ({id}) from {session.RemoteIp}", "ACCOUNT");
            return Answer(session, null, id);
        }

        /// <summary>{"email"}: a reset code is printed on the server console.</summary>
        [HTTP("POST", "/client/account/reset/request")]
        public static bool ResetRequest(HttpRequest request, HttpsBackendSession session)
        {
            var body = ReadBody(request);
            string email = body?["email"]?.ToString().Trim() ?? "";
            return Answer(session, email.Length == 0 ? "Enter your username." : AccountController.RequestPasswordReset(email));
        }

        /// <summary>{"email","code","pass"}: sets the new password (every session of the account ends).</summary>
        [HTTP("POST", "/client/account/reset/confirm")]
        public static bool ResetConfirm(HttpRequest request, HttpsBackendSession session)
        {
            var body = ReadBody(request);
            string email = body?["email"]?.ToString().Trim() ?? "";
            return Answer(session, AccountController.ResetPassword(email, body?["code"]?.ToString() ?? "", body?["pass"]?.ToString() ?? ""));
        }

        /// <summary>0.5.0: {"newUsername","password"}: renames the account (unique without case, 3-32 characters). The
        /// session stays valid. data = the new username.</summary>
        [HTTP("POST", "/client/account/username")]
        public static bool ChangeUsername(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Utils.GetSessionId(session.Headers);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            var body = ReadBody(request);
            string name = body?["newUsername"]?.ToString().Trim() ?? "";
            string? error = AccountController.ChangeUsername(aid, name, body?["password"]?.ToString());
            return Answer(session, error, name);
        }

        /// <summary>0.5.0: {"oldPassword","newPassword"}: new password; the account's other sessions end and the
        /// admin's password-reset request is cleared.</summary>
        [HTTP("POST", "/client/account/password")]
        public static bool ChangePassword(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Utils.GetSessionId(session.Headers);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            var body = ReadBody(request);
            string? error = AccountController.ChangePassword(aid, body?["oldPassword"]?.ToString(), body?["newPassword"]?.ToString(),
                Utils.GetSessionToken(session.Headers));
            return Answer(session, error);
        }

        /// <summary>0.5.0: {"password"}: backs up and removes the character (account, username, password, rank and
        /// dialogues stay); the game then goes to character creation with the old nickname allowed.</summary>
        [HTTP("POST", "/client/account/wipe")]
        public static bool Wipe(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Utils.GetSessionId(session.Headers);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            var body = ReadBody(request);
            string? error = AccountController.WipeCharacter(aid, body?["password"]?.ToString());
            return Answer(session, error, AccountController.GetReservedNickname(aid));
        }
    }
}
