using NetCoreServer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Controllers;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>
    /// 0.5.0 (2026-12-03): skill points and presets (Controllers/SkillsController). Status and presets answer as a JSON
    /// text (the client's text request); spend answers null or an error.
    /// </summary>
    public class ClientSkills
    {
        static string Aid(HttpsBackendSession session) => Utils.GetSessionId(session.Headers);

        static bool Answer(HttpsBackendSession session, string? error)
        {
            Utils.SendUnityResponse(session, error == null ? ResponseControl.GetBody("null") : ResponseControl.GetBody("null", 1, error));
            return true;
        }

        static bool Text(HttpsBackendSession session, object value)
        {
            string json = JsonConvert.SerializeObject(value);
            Utils.SendUnityResponse(session, ResponseControl.GetBody(JsonConvert.SerializeObject(json)));
            return true;
        }

        /// <summary>2026-12-06 (modding API v2): skills defined on the server for the client (SkillDefinitionsRecon):
        /// {"Skills": [...], "Icons": [{Id, Url}]}; an icon is res/skills/&lt;id&gt;.png of Files/ or a mod's data/.</summary>
        [HTTP("POST", "/client/skills/definitions")]
        public static bool Definitions(HttpRequest request, HttpsBackendSession session)
        {
            var root = SkillsController.Definitions();
            var icons = new Newtonsoft.Json.Linq.JArray();
            foreach (var skill in root["Skills"] as Newtonsoft.Json.Linq.JArray ?? new Newtonsoft.Json.Linq.JArray())
            {
                string? id = skill["Id"]?.ToString();
                if (string.IsNullOrEmpty(id)) continue;
                foreach (string ext in new[] { "png", "jpg" })
                {
                    if (Modding.GameFiles.Exists($"res/skills/{id}.{ext}"))
                    {
                        icons.Add(new Newtonsoft.Json.Linq.JObject { ["Id"] = int.Parse(id), ["Url"] = $"files/skill/icon/{id}.{ext}" });
                        break;
                    }
                }
            }
            root["Icons"] = icons;
            Utils.SendUnityResponse(session, ResponseControl.GetBody(JsonConvert.SerializeObject(root.ToString(Formatting.None))));
            return true;
        }

        [HTTP("POST", "/client/skills/status")]
        public static bool Status(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            return Text(session, SkillsController.Status(aid));
        }

        /// <summary>2026-12-04: skill names, descriptions and bonus texts (Files/locales/{lang}/skills.json, a flat
        /// key -> text map; Tools/analysis/make_skill_locale.py) merged into the client's string table at login. Edit the
        /// file to change the texts; no session needed.</summary>
        [HTTP("POST", "/client/skills/locale/{locale}")]
        public static bool Locale(HttpRequest request, HttpsBackendSession session)
        {
            string locale = session.HttpParam["locale"].ToLower();
            if (locale.Length == 0 || !System.Linq.Enumerable.All(locale, char.IsLetter)) locale = "en";
            // 2026-12-06: Files/ + mods' skill texts (GameFiles)
            string json = Modding.GameFiles.Text($"locales/{locale}/skills.json") ?? Modding.GameFiles.Text("locales/en/skills.json") ?? "{}";
            Utils.SendUnityResponse(session, ResponseControl.GetBody(JsonConvert.SerializeObject(json)));
            return true;
        }

        /// <summary>No session needed: the creation screen shows them before the character exists.</summary>
        [HTTP("POST", "/client/skills/presets")]
        public static bool Presets(HttpRequest request, HttpsBackendSession session)
        {
            return Text(session, SkillsController.Presets());
        }

        /// <summary>{"skill": "Endurance"}</summary>
        [HTTP("POST", "/client/skills/spend")]
        public static bool Spend(HttpRequest request, HttpsBackendSession session)
        {
            string aid = Aid(session);
            if (aid.Length == 0) return Answer(session, "Not logged in.");
            string skill = "";
            try
            {
                var body = JObject.Parse(ResponseControl.DeCompressReq(request.BodyBytes));
                skill = body["skill"]?.ToString() ?? "";
            }
            catch
            {
                return Answer(session, "Bad request.");
            }
            return Answer(session, SkillsController.Spend(aid, skill));
        }
    }
}
