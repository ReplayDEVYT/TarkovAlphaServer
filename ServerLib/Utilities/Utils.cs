using EFT;
using NetCoreServer;
using ServerLib.Web;
using System.Security.Cryptography;
using System.Text;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Utilities
{
    public class Utils
    {
        #region Session Stuff
        internal static int ReqId = 0;
        public static bool SendUnityResponse(HttpsBackendSession session, string resp)
        {
            // 2026-12-06 (modding API v2): mods' response filters for this URL
            if (Modding.ServerRoutes.HasFilters(session.CurrentUrl))
                resp = Modding.ServerRoutes.ApplyFilters(session.CurrentUrl, GetSessionId(session.Headers), resp);
            var url = (session.LastRequest()?.Url ?? session.CurrentUrl ?? "").Replace("/","_");
            if (url.Contains("?"))
                url = url.Replace("?","_");

            if (url.Contains("="))
                url = url.Replace("=", "_");

            // 0.5.0 (2026-12-01): every answer used to be written to ServerResponses\ (disk and RAM churn on a busy
            // server); now only with debug on (-debug / !debug)
            if (Handlers.ArgumentHandler.Debug)
            {
                try
                {
                    Directory.CreateDirectory("ServerResponses");
                    string SessionId = GetSessionId(session.Headers);
                    File.WriteAllText("ServerResponses/" + Interlocked.Increment(ref ReqId) + "_" + SessionId + url + ".json", resp);
                }
                catch (Exception) { }
            }
            return SendCompressed(session, ResponseControl.CompressRsp(resp));
        }

        /// <summary>An answer already compressed (zlib). Mods' response filters for this URL see it decompressed.</summary>
        public static bool SendUnityResponse(HttpsBackendSession session, byte[] resp)
        {
            if (Modding.ServerRoutes.HasFilters(session.CurrentUrl))
            {
                try
                {
                    string json = ResponseControl.DeCompressReq(resp);
                    string changed = Modding.ServerRoutes.ApplyFilters(session.CurrentUrl, GetSessionId(session.Headers), json);
                    if (!ReferenceEquals(changed, json) && changed != json) resp = ResponseControl.CompressRsp(changed);
                }
                catch (Exception ex)
                {
                    Debug.PrintWarn($"Response filters on {session.CurrentUrl} skipped: {ex.Message}", "MODS");
                }
            }
            return SendCompressed(session, resp);
        }

        static bool SendCompressed(HttpsBackendSession session, byte[] resp)
        {
            session.SendResponse(BuildResponse(session.Response, 200, "application/json", resp, "deflate"));
            return true;
        }

        /// <summary>
        /// Reconstruction fix: headers must come before the body. NetCoreServer's MakeGetResponse writes the body, and a
        /// SetHeader/SetBegin after it appended "Content-Type: ...\r\nContent-Encoding: deflate\r\n" behind the body,
        /// which a client reusing the connection read as the start of its next answer.
        /// </summary>
        public static HttpResponse BuildResponse(HttpResponse response, int status, string? contentType, byte[] body, string? encoding = null)
        {
            response.Clear();
            response.SetBegin(status);
            if (!string.IsNullOrEmpty(contentType)) response.SetHeader("Content-Type", contentType);
            if (!string.IsNullOrEmpty(encoding)) response.SetHeader("Content-Encoding", encoding);
            response.SetBody(body);
            return response;
        }

        public static HttpResponse BuildResponse(HttpResponse response, int status, string? contentType, string body) =>
            BuildResponse(response, status, contentType, Encoding.UTF8.GetBytes(body));

        public static void PrintRequest(HttpRequest req, HttpsBackendSession session)
        {
            Dictionary<string, string> Headers = new();
            for (int i = 0; i < req.Headers; i++)
            {
                var headerpart = req.Header(i);
                Headers.Add(headerpart.Item1, headerpart.Item2);
            }
            string time = DateTime.UtcNow.ToString();
            string fullurl = req.Url;
            string from_ip = session.RemoteEndPointText;
            string SessionId = GetSessionId(Headers);
            Console.WriteLine("[" + time + "] " + from_ip + " | " + SessionId + " = " + fullurl);
        }

        /// <summary>The "Username=..." value of the X-WSSE header (the login token since 0.5.0), or "".</summary>
        public static string GetSessionToken(Dictionary<string, string>? HttpHeaders)
        {
            if (HttpHeaders == null) return "";
            string? header = null;
            foreach (var pair in HttpHeaders)
                if (string.Equals(pair.Key, "X-WSSE", StringComparison.OrdinalIgnoreCase)) { header = pair.Value; break; }
            if (string.IsNullOrEmpty(header)) return "";
            int at = header.IndexOf("Username=", StringComparison.Ordinal);
            string rest = at >= 0 ? header.Substring(at + 9) : (header.Contains('=') ? header.Split('=')[1] : header);
            int end = rest.IndexOf(' ');
            return (end >= 0 ? rest.Substring(0, end) : rest).Trim();
        }

        /// <summary>
        /// The account id (aid) of the caller. 0.5.0 (2026-12-01): the header carries the login token
        /// (SessionController); it is resolved to the account id here, so every route keeps working with account ids.
        /// A raw account id is accepted only with server.json security.allowLegacyAidSessions. A banned account or
        /// address gets "" (and its token is ended). "" = no valid session.
        /// </summary>
        public static string GetSessionId(Dictionary<string, string>? HttpHeaders)
        {
            string value = GetSessionToken(HttpHeaders);
            if (value.Length == 0) return "";
            if (RequestContext.TryCached(value, out var cached)) return cached;
            string aid = ResolveSession(value, RequestContext.RemoteIp);
            RequestContext.Cache(value, aid);
            return aid;
        }

        /// <summary>Token (or legacy account id) -> account id, with the ban check; "" when not valid.</summary>
        public static string ResolveSession(string value, string? ip)
        {
            if (string.IsNullOrEmpty(value)) return "";
            string? aid = Controllers.SessionController.Resolve(value);
            bool legacy = false;
            if (aid == null)
            {
                if (Controllers.ConfigController.Configs.Server?.Security?.AllowLegacyAidSessions == true && Controllers.AccountController.FindAccount(value) != null)
                {
                    aid = value;
                    legacy = true;
                }
                else
                    return "";
            }
            var ban = Controllers.BanController.Blocking(aid, ip);
            if (ban != null)
            {
                if (!legacy) Controllers.SessionController.Remove(value);
                Debug.PrintWarn($"Session of {aid} refused from {ip}: banned ({ban.Id}, {ban.ExpiryText()})", "SESSION");
                return "";
            }
            return aid;
        }
        #endregion
        private static int _id = 100;
        public static string CreateNewID(string prefix = "")
        {
            Random rand = new();
            int stringlen = 24;
            int randValue;
            string str = "";
            char letter;
            for (int i = 0; i < stringlen; i++)
            {
                randValue = rand.Next(0, 26);
                letter = Convert.ToChar(randValue + 65);
                str = str + letter;
            }
            string md5_str = ConvertStringtoMD5(str);
            if (prefix == "AID")
            {
                md5_str = prefix + md5_str;
            }
            string idhex = _id.ToString("X2");
            _id++;
            return md5_str + "00" + idhex;
        }

        public static string ConvertStringtoMD5(string strword)
        {
            MD5 md5 = MD5.Create();
            byte[] inputBytes = Encoding.ASCII.GetBytes(strword);
            byte[] hash = md5.ComputeHash(inputBytes);
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < hash.Length; i++)
                sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }

        public static string ByteArrayToString(byte[] bytearray)
        {
            return BitConverter.ToString(bytearray).Replace("-", " ");
        }

        public static string ToBase64(byte[] bytearray)
        {
            return Convert.ToBase64String(bytearray);
        }

        public static string ClearString(string data)
        {
            return data.Replace("\b", "").Replace("\f", "").Replace("\n", "").Replace("\r", "").Replace("\t", "").Replace("\\", "");
        }
    }
}
