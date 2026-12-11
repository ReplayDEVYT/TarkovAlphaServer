using NetCoreServer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Controllers;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>
    /// 0.5.0 (2026-12-01): chat routes (Controllers/DialogueController), names as in EFT 0.8 / later clients.
    /// The 1001 client (EFT.Reconstruction.ChatClient) has two request helpers: a request with a JSON body whose answer
    /// is only ok/error (all changes here: data null, errors as errmsg), and a request without body whose data is a
    /// string (reads here: data = the JSON text as a JSON string; parameters in the path). Item actions (receive
    /// attachments, send items) are items/moving actions "MailReceive" / "MailSend" (ItemController).
    /// </summary>
    public class ClientDialogue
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

        static string Aid(HttpsBackendSession session) => Utils.GetSessionId(session.Headers);

        static bool Answer(HttpsBackendSession session, string? error)
        {
            Utils.SendUnityResponse(session, error == null ? ResponseControl.GetBody("null") : ResponseControl.GetBody("null", 1, error)); // 0.5.0 fix: code 1 has no client text (228 added "(Move error)")
            return true;
        }

        /// <summary>data = the JSON text as a string (the client's text request reads a string).</summary>
        static bool Text(HttpsBackendSession session, string json)
        {
            Utils.SendUnityResponse(session, ResponseControl.GetBody(JsonConvert.SerializeObject(json)));
            return true;
        }

        static bool Refuse(HttpsBackendSession session)
        {
            return Answer(session, "Not logged in.");
        }

        // ---------------------------------------------------------------- reads

        [HTTP("POST", "/client/mail/dialog/list")]
        public static bool DialogList(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Text(session, DialogueController.List(aid));
        }

        [HTTP("POST", "/client/mail/dialog/view/{dialogId}/{since}/{rev}")]
        public static bool DialogView(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            long.TryParse(session.HttpParam["since"], out long since);
            long.TryParse(session.HttpParam["rev"], out long rev);
            string json = DialogueController.View(aid, session.HttpParam["dialogId"], since, rev, out string? error);
            return error != null ? Answer(session, error) : Text(session, json);
        }

        [HTTP("POST", "/client/friend/list")]
        public static bool FriendList(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Text(session, DialogueController.Friends(aid));
        }

        [HTTP("POST", "/client/friend/search/{text}")]
        public static bool FriendSearch(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Text(session, DialogueController.Search(aid, session.HttpParam["text"]));
        }

        // ---------------------------------------------------------------- changes

        /// <summary>{channel}: the client reads chat_* notifier events on this channel.</summary>
        [HTTP("POST", "/client/chat/hello")]
        public static bool Hello(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            NotifierController.ChatHello(aid, S(Body(request), "channel"));
            DialogueController.Init();
            return Answer(session, null);
        }

        /// <summary>{dialogId, text, replyTo}</summary>
        [HTTP("POST", "/client/mail/msg/send")]
        public static bool MsgSend(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            var b = Body(request);
            // 2026-12-01: "share" {kind: map|note, title, data}: a shared map code or note (client 0.5.0 ChatShare)
            DialogueController.ChatShare? share = null;
            if (b["share"] is JObject s)
                share = new DialogueController.ChatShare { kind = S(s, "kind"), title = S(s, "title"), data = S(s, "data") };
            return Answer(session, DialogueController.Send(aid, S(b, "dialogId"), S(b, "text"), S(b, "replyTo"), share));
        }

        /// <summary>{dialogId, msgId}: own message, or any in a room / group chat for moderators.</summary>
        [HTTP("POST", "/client/mail/msg/delete")]
        public static bool MsgDelete(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            var b = Body(request);
            return Answer(session, DialogueController.DeleteMessage(aid, S(b, "dialogId"), S(b, "msgId")));
        }

        /// <summary>{dialogId, msgId}</summary>
        [HTTP("POST", "/client/mail/msg/report")]
        public static bool MsgReport(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            var b = Body(request);
            return Answer(session, DialogueController.Report(aid, S(b, "dialogId"), S(b, "msgId")));
        }

        [HTTP("POST", "/client/mail/dialog/remove")]
        public static bool DialogRemove(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, DialogueController.Remove(aid, S(Body(request), "dialogId")));
        }

        [HTTP("POST", "/client/mail/dialog/pin")]
        public static bool DialogPin(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, DialogueController.Pin(aid, S(Body(request), "dialogId"), true));
        }

        [HTTP("POST", "/client/mail/dialog/unpin")]
        public static bool DialogUnpin(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, DialogueController.Pin(aid, S(Body(request), "dialogId"), false));
        }

        /// <summary>{dialogs: [ids]} (0.8) or {dialogId}</summary>
        [HTTP("POST", "/client/mail/dialog/read")]
        public static bool DialogRead(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            var b = Body(request);
            var ids = (b["dialogs"] as JArray)?.Select(t => t.ToString()).ToList() ?? new List<string>();
            if (S(b, "dialogId").Length > 0) ids.Add(S(b, "dialogId"));
            return Answer(session, DialogueController.Read(aid, ids));
        }

        /// <summary>{name, members: [account ids]}</summary>
        [HTTP("POST", "/client/mail/dialog/group/create")]
        public static bool GroupCreate(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            var b = Body(request);
            var members = (b["members"] as JArray)?.Select(t => t.ToString()) ?? Enumerable.Empty<string>();
            return Answer(session, DialogueController.CreateGroup(aid, S(b, "name"), members));
        }

        /// <summary>{dialogId, uid}</summary>
        [HTTP("POST", "/client/mail/dialog/group/users/add")]
        public static bool GroupAdd(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            var b = Body(request);
            return Answer(session, DialogueController.GroupInvite(aid, S(b, "dialogId"), S(b, "uid")));
        }

        /// <summary>{dialogId, uid}</summary>
        [HTTP("POST", "/client/mail/dialog/group/users/remove")]
        public static bool GroupRemove(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            var b = Body(request);
            return Answer(session, DialogueController.GroupKick(aid, S(b, "dialogId"), S(b, "uid")));
        }

        /// <summary>{dialogId, name}</summary>
        [HTTP("POST", "/client/mail/dialog/group/rename")]
        public static bool GroupRename(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            var b = Body(request);
            return Answer(session, DialogueController.GroupRename(aid, S(b, "dialogId"), S(b, "name")));
        }

        /// <summary>{dialogId}</summary>
        [HTTP("POST", "/client/mail/dialog/leave")]
        public static bool GroupLeave(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, DialogueController.GroupLeave(aid, S(Body(request), "dialogId")));
        }

        /// <summary>{to} (account id or nickname)</summary>
        [HTTP("POST", "/client/friend/request/send")]
        public static bool FriendRequest(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, DialogueController.RequestFriend(aid, S(Body(request), "to")));
        }

        /// <summary>{from}</summary>
        [HTTP("POST", "/client/friend/request/accept")]
        public static bool FriendAccept(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, DialogueController.FriendAccept(aid, S(Body(request), "from")));
        }

        /// <summary>{from}</summary>
        [HTTP("POST", "/client/friend/request/decline")]
        public static bool FriendDecline(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, DialogueController.FriendDecline(aid, S(Body(request), "from")));
        }

        /// <summary>{to}</summary>
        [HTTP("POST", "/client/friend/request/cancel")]
        public static bool FriendCancel(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, DialogueController.FriendCancel(aid, S(Body(request), "to")));
        }

        /// <summary>{friend_id}</summary>
        [HTTP("POST", "/client/friend/delete")]
        public static bool FriendDelete(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, DialogueController.FriendRemove(aid, S(Body(request), "friend_id")));
        }

        /// <summary>{uid}</summary>
        [HTTP("POST", "/client/friend/ignore/set")]
        public static bool IgnoreSet(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, DialogueController.Ignore(aid, S(Body(request), "uid"), true));
        }

        /// <summary>{uid}</summary>
        [HTTP("POST", "/client/friend/ignore/remove")]
        public static bool IgnoreRemove(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Refuse(session);
            return Answer(session, DialogueController.Ignore(aid, S(Body(request), "uid"), false));
        }
    }
}
