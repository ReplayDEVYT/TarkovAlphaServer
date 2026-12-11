using NetCoreServer;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>
    /// Recoil springs per weapon class (pistol, shotgun, rifle). The game fetches this at the start of every raid
    /// (EFT/Reconstruction/RecoilSettings.cs) and gives each player's springs the settings of the class of the gun in hand;
    /// the guns keep their own pivots and items.json values. Edited with the recoil editor (Tools/RecoilEditor), which
    /// writes Files/configs/recoil.json; without it the shipped Files/configs/recoil_base.json (the game's own values) is
    /// sent. Read per request, so a change applies to the next raid without a restart. Plain JSON, read with the game's own
    /// web request, like /client/bot/loadouts.
    /// </summary>
    public class ClientRecoil
    {
        [HTTP("GET", "/client/settings/recoil")]
        public static bool Recoil(HttpRequest request, HttpsBackendSession session)
        {
            string path = Path.Combine("Files", "configs", "recoil.json");
            if (!File.Exists(path))
            {
                path = Path.Combine("Files", "configs", "recoil_base.json");
            }
            if (!File.Exists(path))
            {
                ServerMatch.SendJson(session, new { error = "no recoil settings" }, 404);
                return true;
            }
            session.SendResponse(session.Response.MakeGetResponse(File.ReadAllText(path), "application/json"));
            return true;
        }
    }
}
