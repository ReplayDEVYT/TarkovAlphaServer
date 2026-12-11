using NetCoreServer;
using Newtonsoft.Json.Linq;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>Repair at a trader (client 0.1.0.1002, ported from 0.1.0.1191): Controllers.RepairController.</summary>
    public class ClientRepair
    {
        [HTTP("POST", "/client/repair/exec")]
        public static bool ClientRepairExec(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string resp;
            try
            {
                string text = ResponseControl.DeCompressReq(request.BodyBytes);
                var body = JObject.Parse(text);
                resp = Controllers.RepairController.Exec(Utils.GetSessionId(session.Headers), body);
            }
            catch (Exception ex)
            {
                Debug.PrintError($"/client/repair/exec failed: {ex}", "REPAIR");
                resp = ResponseControl.GetBody("null", 500, "Repair failed on the server");
            }
            Utils.SendUnityResponse(session, resp);
            return true;
        }
    }
}
