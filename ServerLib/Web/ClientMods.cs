using System.Text;
using NetCoreServer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Controllers;
using ServerLib.Json.Enums;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    /// <summary>
    /// 0.5.0 (2026-12-01): mod routes (Controllers/ModController.cs; game: EFT.Reconstruction.Mod*).
    /// Game-format answers are zlib {"err":0,"errmsg":null,"data":"&lt;json text&gt;"} (data is a string, read by the game
    /// without a typed answer class, like /client/server/info). Routes are keyed by URL only (HTTPServer), so each
    /// answers GET and POST. Not written to ServerResponses/.
    /// <list type="bullet">
    /// <item>/client/mods/list: every enabled mod (admins: all) with files (size, sha256), configs, forced values;
    /// no session needed (the game asks before login).</item>
    /// <item>/client/mods/summary: guid, name, version, required, side of the enabled mods (server list).</item>
    /// <item>GET /client/mods/file/{guid}: zip of the mod's client/ folder. GET /client/mods/file/{guid}/{index}: one
    /// client file (index in the list's "files"), raw bytes.</item>
    /// <item>/client/mods/admin/*: rank Admin or higher (AdminController.RankOf).</item>
    /// </list>
    /// </summary>
    public class ClientMods
    {
        class ModDto
        {
            public string guid = "";
            public string name = "";
            public string version = "";
            public string author = "";
            public string description = "";
            public string side = "client";
            public bool required;
            public bool enabled;
            public bool restart;
            public bool hasClient;
            public bool hasServer;
            public bool hasGameServer;
            public string? error;
            public List<ModController.ModFile> files = new();
            public List<ConfigDto> configs = new();
            public List<ModController.ForcedValue> forced = new();
        }

        class ConfigDto
        {
            public string file = "";
            public string editableBy = "none";
            public string side = "client";
        }

        class ListDto
        {
            public bool isAdmin;
            public int rank;
            public List<ModDto> mods = new();
        }

        class SummaryMod
        {
            public string guid = "";
            public string name = "";
            public string version = "";
            public bool required;
            public string side = "client";
        }

        class SummaryDto
        {
            public int count;
            public List<SummaryMod> mods = new();
        }

        static bool SendData(HttpsBackendSession session, object data)
        {
            string rsp = ResponseControl.GetBody(JsonConvert.SerializeObject(JsonConvert.SerializeObject(data)));
            return Utils.SendUnityResponse(session, ResponseControl.CompressRsp(rsp));
        }

        static bool SendOk(HttpsBackendSession session)
        {
            return Utils.SendUnityResponse(session, ResponseControl.CompressRsp(ResponseControl.GetBody("null")));
        }

        static bool SendError(HttpsBackendSession session, int code, string message)
        {
            return Utils.SendUnityResponse(session, ResponseControl.CompressRsp(ResponseControl.GetBody("null", code, message)));
        }

        /// <summary>The request body as JSON: zlib like every game request, plain JSON for tools (curl).</summary>
        static JObject Body(HttpRequest request)
        {
            byte[] bytes = request.BodyBytes ?? Array.Empty<byte>();
            if (bytes.Length == 0) return new JObject();
            string? text = null;
            try { text = ResponseControl.DeCompressReq(bytes); } catch (Exception) { }
            if (string.IsNullOrEmpty(text)) text = Encoding.UTF8.GetString(bytes);
            try { return JObject.Parse(text); } catch (Exception) { return new JObject(); }
        }

        static EPerms Rank(HttpsBackendSession session)
        {
            try { return AdminController.RankOf(Utils.GetSessionId(session.Headers)); }
            catch (Exception) { return EPerms.User; }
        }

        static ModDto ToDto(ModController.Mod mod)
        {
            var dto = new ModDto
            {
                guid = mod.Guid,
                name = mod.Manifest.Name,
                version = mod.Manifest.Version ?? "",
                author = mod.Manifest.Author ?? "",
                description = mod.Manifest.Description ?? "",
                side = mod.Side,
                required = mod.Required,
                enabled = mod.Enabled,
                restart = mod.Manifest.Restart,
                hasClient = mod.HasClient,
                hasServer = mod.HasServer,
                hasGameServer = mod.HasGameServer,
                error = mod.Error,
            };
            if (mod.Enabled && mod.HasClient) dto.files = ModController.ClientFiles(mod);
            foreach (var def in mod.Manifest.Configs)
            {
                dto.configs.Add(new ConfigDto
                {
                    file = def.File ?? "",
                    editableBy = (def.EditableBy ?? "none").ToLowerInvariant(),
                    side = ModController.ConfigSide(mod, def),
                });
            }
            dto.forced = ModController.Forced(mod);
            return dto;
        }

        [HTTP("POST", "/client/mods/list")]
        public static bool List(HttpRequest request, HttpsBackendSession session)
        {
            EPerms rank = Rank(session);
            bool admin = rank >= EPerms.Admin;
            var list = new ListDto { isAdmin = admin, rank = (int)rank };
            foreach (var mod in ModController.All())
            {
                if (!mod.Enabled && !admin) continue;
                list.mods.Add(ToDto(mod));
            }
            return SendData(session, list);
        }

        [HTTP("POST", "/client/mods/summary")]
        public static bool Summary(HttpRequest request, HttpsBackendSession session)
        {
            var summary = new SummaryDto();
            foreach (var mod in ModController.All())
            {
                if (!mod.Enabled) continue;
                summary.mods.Add(new SummaryMod
                {
                    guid = mod.Guid,
                    name = mod.Manifest.Name,
                    version = mod.Manifest.Version ?? "",
                    required = mod.Required && mod.HasClient,
                    side = mod.Side,
                });
            }
            summary.count = summary.mods.Count;
            return SendData(session, summary);
        }

        [HTTP("GET", "/client/mods/file/{guid}")]
        public static bool FileZip(HttpRequest request, HttpsBackendSession session)
        {
            session.HttpParam.TryGetValue("guid", out string? guid);
            var mod = ModController.Find(guid);
            if (mod == null || !mod.Enabled || !mod.HasClient)
            {
                session.SendResponse(Utils.BuildResponse(session.Response, 404, "text/plain", "No such mod."));
                return true;
            }
            byte[]? zip = ModController.ClientZip(mod);
            if (zip == null)
            {
                session.SendResponse(Utils.BuildResponse(session.Response, 404, "text/plain", "This mod has no client files."));
                return true;
            }
            var response = session.Response;
            response.Clear();
            response.SetBegin(200);
            response.SetHeader("Content-Type", "application/zip");
            response.SetHeader("Content-Disposition", $"attachment; filename=\"{mod.Guid}.zip\"");
            response.SetBody(zip);
            session.SendResponse(response);
            return true;
        }

        [HTTP("GET", "/client/mods/file/{guid}/{index}")]
        public static bool FileOne(HttpRequest request, HttpsBackendSession session)
        {
            session.HttpParam.TryGetValue("guid", out string? guid);
            session.HttpParam.TryGetValue("index", out string? indexText);
            var mod = ModController.Find(guid);
            string? path = null;
            if (mod != null && mod.Enabled && int.TryParse(indexText, out int index))
                path = ModController.ClientFilePath(mod, index);
            if (path == null || !File.Exists(path))
            {
                session.SendResponse(Utils.BuildResponse(session.Response, 404, "text/plain", "No such file."));
                return true;
            }
            session.SendResponse(Utils.BuildResponse(session.Response, 200, "application/octet-stream", File.ReadAllBytes(path)));
            return true;
        }

        // ------------------------------------------------------------------ admin

        static ModController.Mod? AdminMod(HttpsBackendSession session, string? guid, out bool answered)
        {
            answered = false;
            EPerms rank = Rank(session);
            if (rank < EPerms.Admin)
            {
                SendError(session, 403, "Only server admins can change mods.");
                answered = true;
                return null;
            }
            var mod = ModController.Find(guid);
            if (mod == null)
            {
                SendError(session, 404, "No such mod: " + guid);
                answered = true;
            }
            return mod;
        }

        /// <summary>Body {guid, enabled?, required?}.</summary>
        [HTTP("POST", "/client/mods/admin/state")]
        public static bool AdminState(HttpRequest request, HttpsBackendSession session)
        {
            var body = Body(request);
            var mod = AdminMod(session, body.Value<string>("guid"), out bool answered);
            if (answered) return true;
            bool? enabled = body["enabled"] != null && body["enabled"]!.Type == JTokenType.Boolean ? body.Value<bool>("enabled") : null;
            bool? required = body["required"] != null && body["required"]!.Type == JTokenType.Boolean ? body.Value<bool>("required") : null;
            string? error = ModController.SetState(mod!.Guid, enabled, required);
            Debug.logger.Log("MODS", $"{Utils.GetSessionId(session.Headers)} set {mod.Guid} enabled={enabled} required={required}");
            return error == null ? SendOk(session) : SendError(session, 400, error);
        }

        /// <summary>The mod's server-side config files with their text: data = {configs: [{file, editableBy, exists, text}]}.</summary>
        [HTTP("POST", "/client/mods/admin/configs/{guid}")]
        public static bool AdminConfigs(HttpRequest request, HttpsBackendSession session)
        {
            session.HttpParam.TryGetValue("guid", out string? guid);
            var mod = AdminMod(session, guid, out bool answered);
            if (answered) return true;
            return SendData(session, new { configs = ModController.ServerConfigs(mod!) });
        }

        /// <summary>Body {guid, file, text}: writes a server-side config file listed in mod.json.</summary>
        [HTTP("POST", "/client/mods/admin/config")]
        public static bool AdminConfig(HttpRequest request, HttpsBackendSession session)
        {
            var body = Body(request);
            var mod = AdminMod(session, body.Value<string>("guid"), out bool answered);
            if (answered) return true;
            string? file = body.Value<string>("file");
            string? error = ModController.WriteServerConfig(mod!, file, body.Value<string>("text"));
            Debug.logger.Log("MODS", $"{Utils.GetSessionId(session.Headers)} wrote {mod!.Guid}/{file}: {error ?? "ok"}");
            return error == null ? SendOk(session) : SendError(session, 400, error);
        }

        /// <summary>Body {guid, file, section, key, value, release}: forces a client config value (release true or value
        /// null = stop forcing it).</summary>
        [HTTP("POST", "/client/mods/admin/forced")]
        public static bool AdminForced(HttpRequest request, HttpsBackendSession session)
        {
            var body = Body(request);
            var mod = AdminMod(session, body.Value<string>("guid"), out bool answered);
            if (answered) return true;
            // the game's JSON writer cannot be trusted with null: it sends "release": true instead
            JToken? value = body["value"];
            bool release = body["release"] != null && body["release"]!.Type == JTokenType.Boolean && body.Value<bool>("release");
            string? text = release || value == null || value.Type == JTokenType.Null ? null : value.ToString();
            string? error = ModController.SetForced(mod!, body.Value<string>("file"), body.Value<string>("section"), body.Value<string>("key"), text);
            return error == null ? SendOk(session) : SendError(session, 400, error);
        }
    }
}
