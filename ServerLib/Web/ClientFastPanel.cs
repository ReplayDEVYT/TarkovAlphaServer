using NetCoreServer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Controllers;
using ServerLib.Handlers;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>
    /// Quick slots (fast panel) set in the menu (Unity project, EFT.Reconstruction.QuickSlotSync; patch 1110 "quick slots
    /// kept across raids"). The client has no inventory action for binding: bindings only reached the backend inside a
    /// raid-end profile, so ones set in the menu were lost on the next login and missing in online raids (the game server
    /// loads the stored profile). POST /client/game/profile/fastpanel {"fastPanel": {"Item4": "<item id>", ...}} replaces
    /// the stored panel; keys are EBoundItem names, ids must be items of this character. Answer "ok", or err 1.
    /// </summary>
    public class ClientFastPanel
    {
        static readonly HashSet<string> Keys = new()
        {
            "ItemV", "Item1", "Item2", "Item3", "Item4", "Item5", "Item6", "Item7", "Item8", "Item9", "Item10"
        };

        static bool Answer(HttpsBackendSession session, string? error)
        {
            string rsp = error == null
                ? ResponseControl.GetBody(JsonConvert.SerializeObject("ok"))
                : ResponseControl.GetBody("null", 1, JsonConvert.SerializeObject(error));
            return Utils.SendUnityResponse(session, rsp);
        }

        [HTTP("POST", "/client/game/profile/fastpanel")]
        public static bool Save(HttpRequest request, HttpsBackendSession session)
        {
            string sessionId = Utils.GetSessionId(session.Headers);
            var character = CharacterController.GetCharacter(sessionId);
            if (character?.Inventory == null) return Answer(session, "No character for this session.");
            JObject? body;
            try { body = JObject.Parse(ResponseControl.DeCompressReq(request.BodyBytes)); }
            catch
            {
                try { body = JObject.Parse(request.Body); } catch { body = null; }
            }
            if (body?["fastPanel"] is not JObject panel) return Answer(session, "Bad request.");
            var ids = new HashSet<string>((character.Inventory.Items ?? new()).Select(i => i.Id).Where(i => i != null)!);
            var result = new JObject();
            foreach (var p in panel.Properties())
            {
                if (!Keys.Contains(p.Name) || p.Value.Type != JTokenType.String) continue;
                string id = p.Value.ToString();
                if (string.IsNullOrEmpty(id)) continue;
                if (!ids.Contains(id))
                {
                    Debug.PrintWarn($"fast panel {p.Name}: item {id} is not in {character.Info?.Nickname}'s inventory", "FASTPANEL");
                    continue;
                }
                result[p.Name] = id;
            }
            character.Inventory.FastPanel = result;
            SaveHandler.SaveCharacter(sessionId, character);
            Debug.PrintInfo($"{character.Info?.Nickname}: fast panel {result.Count} slot(s)", "FASTPANEL");
            return Answer(session, null);
        }
    }
}
