using NetCoreServer;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    public class Client
    {

        [HTTP("POST", "/client/quest/list")]
        public static bool ClientQuestList(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            // body {"completed": bool} (Class1031); templates from Files/quests (QuestController)
            string SessionId = Utils.GetSessionId(session.Headers);
            bool completed = false;
            try
            {
                var body = Newtonsoft.Json.Linq.JObject.Parse(ResponseControl.DeCompressReq(request.BodyBytes));
                completed = (bool?)body["completed"] ?? false;
            }
            catch { }
            string resp = ResponseControl.GetBody(Controllers.QuestController.QuestList(SessionId, completed));
            Utils.SendUnityResponse(session, resp);
            return true;
        }

        [HTTP("POST", "/client/items")]
        public static bool ClientItems(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            // 0.5.0 (2026-12-01): the 1.6 MB answer was read, wrapped and compressed again for every call; now once per
            // change of Files/static/items.json (2026-12-06: or of a mod's copy - GameFiles)
            Utils.SendUnityResponse(session, ItemsAnswer());
            return true;
        }

        static readonly object ItemsLock = new();
        static byte[]? itemsZip;
        static string itemsStamp = "";

        static byte[] ItemsAnswer()
        {
            const string relative = "static/items.json";
            string stamp = Modding.GameFiles.Stamp(relative);
            lock (ItemsLock)
            {
                if (itemsZip == null || stamp != itemsStamp)
                {
                    itemsZip = ResponseControl.CompressRsp(ResponseControl.GetBody(Modding.GameFiles.Text(relative) ?? "{}"));
                    itemsStamp = stamp;
                }
                return itemsZip;
            }
        }

        [HTTP("POST", "/client/globals")]
        public static bool ClientGlobals(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            var rsp = Modding.GameFiles.Text("static/globals.json") ?? "";
            Utils.SendUnityResponse(session, rsp);
            return true;
        }

        [HTTP("POST", "/client/weather")]
        public static bool ClientWeather(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            var rsp = Modding.GameFiles.Text("static/weather.json") ?? "";
            Utils.SendUnityResponse(session, rsp);
            return true;
        }

        /// <summary>
        /// 0.1.0.1191's /client/weather2 (JsonType.LocationWeatherTime): {"weather": the same node as /client/weather,
        /// "acceleration", "date", "time"} = the world clock (Utilities/WorldClock). Older clients keep /client/weather.
        /// </summary>
        [HTTP("POST", "/client/weather2")]
        public static bool ClientWeather2(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            var root = Newtonsoft.Json.Linq.JToken.Parse(Modding.GameFiles.Text("static/weather.json") ?? "{}");
            var weather = root is Newtonsoft.Json.Linq.JObject o && o["data"] != null ? o["data"] : root;
            WorldClock.Strings(out string date, out string time);
            var data = new Newtonsoft.Json.Linq.JObject
            {
                ["weather"] = weather,
                ["acceleration"] = WorldClock.Acceleration,
                ["date"] = date,
                ["time"] = time,
                // winter season (2026-11-29): the client reads it beside the world clock (EFT.Reconstruction.SeasonRecon)
                ["season"] = WorldClock.Season()
            };
            Utils.SendUnityResponse(session, ResponseControl.GetBody(data.ToString(Newtonsoft.Json.Formatting.None)));
            return true;
        }

        [HTTP("POST", "/client/items/characteristics")]
        public static bool ClientItemsCharacteristics(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            var rsp = Modding.GameFiles.Text("static/characteristics.json") ?? "";
            Utils.SendUnityResponse(session, rsp);
            return true;
        }

        [HTTP("POST", "/client/locations")]
        public static bool ClientLocations(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            var rsp = Modding.GameFiles.Text("static/locations.json") ?? "";
            Utils.SendUnityResponse(session, rsp);
            return true;
        }
     

        [HTTP("POST", "/client/getMetricsConfig")]
        public static bool ClientGetMetricsConfig(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string SessionId = Utils.GetSessionId(session.Headers);
            string resp = Modding.GameFiles.Text("static/metrics.json") ?? "";
            Utils.SendUnityResponse(session, resp);
            return true;
        }

        [HTTP("POST", "/client/putMetrics")]
        public static bool ClientPutMetrics(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string SessionId = Utils.GetSessionId(session.Headers);
            File.WriteAllText("PutMetrics.json", ResponseControl.DeCompressReq(request.BodyBytes));
            string resp = ResponseControl.NullResponse();
            Utils.SendUnityResponse(session, resp);
            return true;
        }
        [HTTP("POST", "/client/languages")]
        public static bool ClientLanguages(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string resp = Modding.GameFiles.Text("locales/languages.json") ?? "";
            Utils.SendUnityResponse(session, resp);
            return true;
        }

        [HTTP("POST", "/client/locale/{locale}")]
        public static bool ClientLocale(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string locale = session.HttpParam["locale"].ToLower();
            // quest texts follow the language of the locale the client loaded
            Controllers.QuestController.SetLanguage(Utils.GetSessionId(session.Headers), locale);
            string resp = Modding.GameFiles.Text($"locales/{locale}/global.json") ?? Modding.GameFiles.Text("locales/en/global.json") ?? "";
            Utils.SendUnityResponse(session, resp);
            return true;
        }

        [HTTP("POST", "/client/menu/locale/{locale}")]
        public static bool ClientLocaleMenu(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string locale = session.HttpParam["locale"].ToLower();
            string resp = Modding.GameFiles.Text($"locales/{locale}/menu.json") ?? Modding.GameFiles.Text("locales/en/menu.json") ?? "";
            Utils.SendUnityResponse(session, resp);
            return true;
        }

        [HTTP("POST", "/push/notifier/get/{userId}")]
        public static bool PushNotifier(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            // 0.5.0 (2026-12-01): the channel in the URL is the login token (client 0.5.0 with a backend that hands out the
            // token as channel_id) or the account id (older backends/clients). An account id is accepted only from a
            // client that sends its token in X-WSSE for the same account, from an address that account's session uses,
            // or with security.allowLegacyAidSessions; anything else could read another player's notifications.
            string userId = ResolveNotifierChannel(session.HttpParam["userId"], session);
            if (userId.Length == 0)
            {
                session.SendResponse(Utils.BuildResponse(session.Response, 403, "text/plain; charset=utf-8", ""));
                return true;
            }
            // Reconstruction fix: the game reads this as plain text, one notification per line, held until something
            // is queued (NotifierController); the wrapped {"err":0,...,"data":[]} made it reset the channel every poll
            // 2026-11-29: clients 0.4.2+ announce that they read server notices (!notify, !softshutdown)
            bool notices = session.Headers != null && session.Headers.Any(h => string.Equals(h.Key, "X-Recon-Notices", StringComparison.OrdinalIgnoreCase) && h.Value == "1");
            string body = Controllers.NotifierController.Poll(userId, notices);
            session.SendResponse(Utils.BuildResponse(session.Response, 200, "text/plain; charset=utf-8", body));
            return true;
        }

        /// <summary>Notifier channel (token or account id) -> the account id whose notifications it may read, or "".</summary>
        static string ResolveNotifierChannel(string? channel, HttpsBackendSession session)
        {
            channel = (channel ?? "").Trim();
            // 0.5.3 (2026-12-08): the game polls ".../get/<channel>?last_id=<id>" and the route parameter kept the query, so
            // a 64-character token never resolved: every poll got 403 (no chat events, server notices or online state
            // since the channel became the login token on 2026-12-02)
            int query = channel.IndexOf('?');
            if (query >= 0) channel = channel.Substring(0, query);
            if (channel.Length == 0) return "";
            string? aid = Controllers.SessionController.Resolve(channel);
            if (aid != null)
                return Controllers.BanController.Blocking(aid, session.RemoteIp) == null ? aid.ToLowerInvariant() : "";
            var account = Controllers.AccountController.FindAccount(channel)
                ?? Controllers.AccountController.AllAccounts().FirstOrDefault(a => string.Equals(a.Aid, channel, StringComparison.OrdinalIgnoreCase));
            if (account == null) return "";
            string headerAid = Utils.GetSessionId(session.Headers);
            bool ok = headerAid == account.Aid
                || Controllers.SessionController.HasSessionFrom(account.Aid, session.RemoteIp)
                || Controllers.ConfigController.Configs.Server?.Security?.AllowLegacyAidSessions == true;
            if (!ok || Controllers.BanController.Blocking(account.Aid, session.RemoteIp) != null) return "";
            return account.Aid.ToLowerInvariant();
        }
    }
}
