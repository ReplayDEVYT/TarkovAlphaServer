using NetCoreServer;
using Newtonsoft.Json;
using ServerLib.Controllers;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>
    /// 0.5.0 (2026-12-01): the handbook's data for the client's handbook screen (Controllers/HandbookController).
    /// data = the JSON text as a JSON string, read with the client's text request (like the chat's reads).
    /// </summary>
    public class ClientHandbook
    {
        [HTTP("POST", "/client/handbook")]
        public static bool Handbook(HttpRequest request, HttpsBackendSession session)
        {
            if (Utils.GetSessionId(session.Headers).Length == 0)
            {
                Utils.SendUnityResponse(session, ResponseControl.GetBody("null", 1, "Not logged in."));
                return true;
            }
            Utils.SendUnityResponse(session, ResponseControl.GetBody(JsonConvert.SerializeObject(HandbookController.Get())));
            return true;
        }
    }
}
