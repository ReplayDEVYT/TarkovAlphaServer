using NetCoreServer;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>
    /// Bot loadouts for offline raids (the game's own bots, 1191 bot AI port). The game fetches this at the start of every
    /// offline raid (EFT/Reconstruction/BotLoadout.cs) and gives each bot a random loadout and normal health from it.
    /// File: Files/bot/loadouts.json (made by Tools/port1191/make_bot_loadouts.py, editable; read per request, so an edit
    /// applies to the next raid). Plain JSON (not zlib), read with the game's own web request, like /client/raid/loot.
    /// </summary>
    public class ClientBot
    {
        [HTTP("GET", "/client/bot/loadouts")]
        public static bool Loadouts(HttpRequest request, HttpsBackendSession session)
        {
            string? text = Modding.GameFiles.Text("bot/loadouts.json"); // 2026-12-06: + mods
            if (text == null)
            {
                ServerMatch.SendJson(session, new { error = "no bot loadouts" }, 404);
                return true;
            }
            session.SendResponse(session.Response.MakeGetResponse(text, "application/json"));
            return true;
        }
    }
}
