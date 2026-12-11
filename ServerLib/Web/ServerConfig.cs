using NetCoreServer;
using Newtonsoft.Json;
using ServerLib.Controllers;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    public class ServerConfig
    {
        /// <summary>0.5.0 (2026-12-01): these answers hold admins, the Discord webhook and other secrets; only callers on
        /// the backend machine get them, even with PublicConfigEnabled.</summary>
        static bool LocalOnly(HttpsBackendSession session)
        {
            string ip = session.Socket.RemoteEndPoint is System.Net.IPEndPoint ep ? ep.Address.ToString() : "";
            return NetAddress.IsLoopback(ip) || NetAddress.IsThisMachine(ip);
        }

        [HTTP("GET", "/server/config/server")]
        public static bool ConfigServer(HttpRequest request, HttpsBackendSession session)
        {
            string resp = "";
            if (ConfigController.Configs.CustomSettings.Server.PublicConfigEnabled && LocalOnly(session))
            {
                resp = JsonConvert.SerializeObject(ConfigController.Configs.Server);
            }
            session.SendResponse(session.Response.MakeGetResponse(resp));
            return true;
        }

        [HTTP("GET", "/server/config/plugin")]
        public static bool ConfigPlugin(HttpRequest request, HttpsBackendSession session)
        {
            string resp = "";
            if (ConfigController.Configs.CustomSettings.Server.PublicConfigEnabled && LocalOnly(session))
            {
                resp = JsonConvert.SerializeObject(ConfigController.Configs.Plugins);
            }
            session.SendResponse(session.Response.MakeGetResponse(resp));
            return true;
        }

        [HTTP("GET", "/server/config/custom")]
        public static bool ConfigCustom(HttpRequest request, HttpsBackendSession session)
        {
            string resp = "";
            if (ConfigController.Configs.CustomSettings.Server.PublicConfigEnabled && LocalOnly(session))
            {
                resp = JsonConvert.SerializeObject(ConfigController.Configs.CustomSettings);
            }
            session.SendResponse(session.Response.MakeGetResponse(resp));
            return true;
        }
    }
}
