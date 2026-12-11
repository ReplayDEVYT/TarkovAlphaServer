using NetCoreServer;
using Newtonsoft.Json;
using ServerLib.Controllers;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>
    /// 0.5.0 (2026-12-02): the tutorial raid (Controllers/TutorialController). Status answers as a JSON text (the
    /// client's text request); start and done answer null or an error.
    /// </summary>
    public class ClientTutorial
    {
        static string Aid(HttpsBackendSession session) => Utils.GetSessionId(session.Headers);

        static bool Answer(HttpsBackendSession session, string? error)
        {
            Utils.SendUnityResponse(session, error == null ? ResponseControl.GetBody("null") : ResponseControl.GetBody("null", 1, error));
            return true;
        }

        [HTTP("POST", "/client/tutorial/status")]
        public static bool Status(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            string json = JsonConvert.SerializeObject(TutorialController.Status(aid));
            Utils.SendUnityResponse(session, ResponseControl.GetBody(JsonConvert.SerializeObject(json)));
            return true;
        }

        [HTTP("POST", "/client/tutorial/start")]
        public static bool Start(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            return Answer(session, TutorialController.Start(aid));
        }

        /// <summary>End of the tutorial raid: body as /client/game/profile/save ({profile, status}); only items are kept.</summary>
        [HTTP("POST", "/client/tutorial/save")]
        public static bool SaveItems(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            TutorialController.SaveItems(aid, ResponseControl.DeCompressReq(request.BodyBytes));
            return Answer(session, null);
        }

        /// <summary>2026-12-03: skip the pending tutorial (only on accounts that finished it once).</summary>
        [HTTP("POST", "/client/tutorial/skip")]
        public static bool Skip(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            return Answer(session, TutorialController.Skip(aid));
        }

        [HTTP("POST", "/client/tutorial/done")]
        public static bool Done(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            TutorialController.Done(aid);
            return Answer(session, null);
        }
    }
}
