using NetCoreServer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Controllers;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>
    /// 0.5.0 (2026-12-02): several characters per account (Controllers/ProfilesController). List answers as a JSON text
    /// (the client's text request); switch, new and delete take {"id": ...} and answer null or an error. After switch
    /// or new the client reloads its session data (the active character changed or is gone).
    /// </summary>
    public class ClientProfiles
    {
        static string Aid(HttpsBackendSession session) => Utils.GetSessionId(session.Headers);

        static bool Answer(HttpsBackendSession session, string? error)
        {
            Utils.SendUnityResponse(session, error == null ? ResponseControl.GetBody("null") : ResponseControl.GetBody("null", 1, error));
            return true;
        }

        static string? IdOf(HttpRequest request)
        {
            try { return JObject.Parse(ResponseControl.DeCompressReq(request.BodyBytes))["id"]?.ToString(); }
            catch (Exception) { return null; }
        }

        [HTTP("POST", "/client/profiles/list")]
        public static bool List(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            string json = JsonConvert.SerializeObject(ProfilesController.List(aid));
            Utils.SendUnityResponse(session, ResponseControl.GetBody(JsonConvert.SerializeObject(json)));
            return true;
        }

        [HTTP("POST", "/client/profiles/switch")]
        public static bool Switch(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            return Answer(session, ProfilesController.Switch(aid, IdOf(request)));
        }

        [HTTP("POST", "/client/profiles/new")]
        public static bool New(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            return Answer(session, ProfilesController.New(aid));
        }

        /// <summary>2026-12-03: {"id"} becomes the account's main character (its name and stats are public).</summary>
        [HTTP("POST", "/client/profiles/main")]
        public static bool Main(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            return Answer(session, ProfilesController.SetMain(aid, IdOf(request)));
        }

        /// <summary>2026-12-03: the active character's perks (the game applies the stamina one), as a JSON text.</summary>
        [HTTP("POST", "/client/profiles/perks")]
        public static bool Perks(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            string json = JsonConvert.SerializeObject(ProfilesController.ActivePerks(aid));
            Utils.SendUnityResponse(session, ResponseControl.GetBody(JsonConvert.SerializeObject(json)));
            return true;
        }

        /// <summary>2026-12-03: what the character creation needs before the character exists: {tier, golden, canSkip}
        /// (the pending slot of /client/profiles/new; canSkip when the account finished the tutorial once).</summary>
        [HTTP("POST", "/client/profiles/creation")]
        public static bool Creation(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            string json = JsonConvert.SerializeObject(ProfilesController.Creation(aid));
            Utils.SendUnityResponse(session, ResponseControl.GetBody(JsonConvert.SerializeObject(json)));
            return true;
        }

        [HTTP("POST", "/client/profiles/delete")]
        public static bool Delete(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            return Answer(session, ProfilesController.Delete(aid, IdOf(request)));
        }
    }
}
