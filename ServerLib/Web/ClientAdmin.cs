using NetCoreServer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Controllers;
using ServerLib.Json.Enums;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>Admin panel (client EFT.Reconstruction.AdminTools) and, since 0.5.0 (2026-12-01), server commands from
    /// the in-game console. The panel's actions are items/moving actions (AdminGive/AdminQuest/AdminStanding) and
    /// in-raid messages, each checked again; commands are checked by CommandsController against the caller's rank.</summary>
    public class ClientAdmin
    {
        /// <summary>{"admin": bool, "rank": "User|Moderator|Admin|Owner", "memberCategory": n}</summary>
        [HTTP("POST", "/client/admin/status")]
        public static bool Status(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string aid = Utils.GetSessionId(session.Headers);
            var rank = AdminController.RankOf(aid);
            var data = new JObject
            {
                ["admin"] = aid.Length > 0 && rank >= EPerms.Admin,
                ["rank"] = AdminController.RankName(rank),
                ["memberCategory"] = AdminController.MemberCategoryOf(aid)
            };
            Utils.SendUnityResponse(session, ResponseControl.GetBody(data.ToString(Formatting.None)));
            return true;
        }

        /// <summary>
        /// 0.5.0: {"command": "ban Bob 1d cheating"} -> {"err":0,"data":{"lines":["..."]}}. Runs with the caller's rank
        /// (commands above it answer "Unknown command"). err 1 without a session.
        /// </summary>
        [HTTP("POST", "/client/admin/command")]
        public static bool Command(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string aid = Utils.GetSessionId(session.Headers);
            if (aid.Length == 0)
            {
                Utils.SendUnityResponse(session, ResponseControl.GetBody("null", 1, "Not logged in."));
                return true;
            }
            string line = "";
            try
            {
                var body = JObject.Parse(ResponseControl.DeCompressReq(request.BodyBytes));
                line = body["command"]?.ToString() ?? "";
            }
            catch (Exception)
            {
                try { line = JObject.Parse(request.Body)["command"]?.ToString() ?? ""; } catch (Exception) { }
            }
            if (line.Length > 1000) line = line.Substring(0, 1000);
            var lines = CommandsController.Run(aid, line);
            var data = new JObject { ["lines"] = new JArray(lines) };
            Utils.SendUnityResponse(session, ResponseControl.GetBody(data.ToString(Formatting.None)));
            return true;
        }

        /// <summary>
        /// 0.5.0: the commands the caller may use: {"err":0,"data":[{"name","usage","description","rank"}]} (for the
        /// console's help and completion). Answers GET and POST (routes are matched by URL only).
        /// </summary>
        [HTTP("GET", "/client/admin/commands")]
        public static bool Commands(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string aid = Utils.GetSessionId(session.Headers);
            if (aid.Length == 0)
            {
                Utils.SendUnityResponse(session, ResponseControl.GetBody("null", 1, "Not logged in."));
                return true;
            }
            var rank = AdminController.RankOf(aid);
            var list = new JArray();
            if (rank != EPerms.Blocked)
                foreach (var c in CommandsController.CommandsFor(rank))
                    list.Add(new JObject
                    {
                        ["name"] = c.Name,
                        ["usage"] = c.Usage,
                        ["description"] = c.Description,
                        ["rank"] = AdminController.RankName(CommandsController.MinRank(c))
                    });
            Utils.SendUnityResponse(session, ResponseControl.GetBody(list.ToString(Formatting.None)));
            return true;
        }
            /// <summary>0.5.0 (2026-12-03) the request body as JSON (compressed or plain); empty object when unreadable.</summary>
        static JObject BodyOf(HttpRequest request)
        {
            try { return JObject.Parse(ResponseControl.DeCompressReq(request.BodyBytes)); }
            catch (Exception)
            {
                try { return JObject.Parse(request.Body); } catch (Exception) { return new JObject(); }
            }
        }

        static bool RefuseNonAdmin(HttpsBackendSession session, string aid)
        {
            if (aid.Length > 0 && AdminController.IsAdminSession(aid)) return false;
            Utils.SendUnityResponse(session, ResponseControl.GetBody("null", 403, "You are not a server admin."));
            return true;
        }

        /// <summary>0.5.0 (2026-12-03) character editor: {"query": text} -> accounts with their characters
        /// (AdminCharacterController.Search).</summary>
        [HTTP("POST", "/client/admin/players")]
        public static bool Players(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string aid = Utils.GetSessionId(session.Headers);
            if (RefuseNonAdmin(session, aid)) return true;
            var body = BodyOf(request);
            var list = AdminCharacterController.Search(aid, body["query"]?.ToString() ?? "");
            Utils.SendUnityResponse(session, ResponseControl.GetBody(list.ToString(Formatting.None)));
            return true;
        }

        /// <summary>0.5.0 (2026-12-03) character editor: {"aid", "id"} -> the character's editable values.</summary>
        [HTTP("POST", "/client/admin/character")]
        public static bool Character(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string aid = Utils.GetSessionId(session.Headers);
            if (RefuseNonAdmin(session, aid)) return true;
            var body = BodyOf(request);
            var data = AdminCharacterController.Get(aid, body["aid"]?.ToString() ?? "", body["id"]?.ToString() ?? "", out string? error);
            Utils.SendUnityResponse(session, data == null
                ? ResponseControl.GetBody("null", 404, error ?? "Not found.")
                : ResponseControl.GetBody(data.ToString(Formatting.None)));
            return true;
        }

        /// <summary>0.5.0 (2026-12-03) character editor: {"aid", "id", "changes": {...}} -> {"done": [...], "character":
        /// the new values} or an error message.</summary>
        [HTTP("POST", "/client/admin/character/edit")]
        public static bool CharacterEdit(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string aid = Utils.GetSessionId(session.Headers);
            if (RefuseNonAdmin(session, aid)) return true;
            var body = BodyOf(request);
            string target = body["aid"]?.ToString() ?? "";
            string id = body["id"]?.ToString() ?? "";
            var done = new List<string>();
            string? error;
            try { error = AdminCharacterController.Edit(aid, target, id, body["changes"] as JObject ?? new JObject(), done); }
            catch (Exception e)
            {
                Debug.PrintError($"character edit failed: {e}", "ADMIN");
                error = "The change failed: " + e.Message;
            }
            if (error != null)
            {
                Utils.SendUnityResponse(session, ResponseControl.GetBody("null", 400, error));
                return true;
            }
            var data = new JObject
            {
                ["done"] = new JArray(done),
                ["character"] = AdminCharacterController.Get(aid, target, id, out _)
            };
            Utils.SendUnityResponse(session, ResponseControl.GetBody(data.ToString(Formatting.None)));
            return true;
        }

    }
}
