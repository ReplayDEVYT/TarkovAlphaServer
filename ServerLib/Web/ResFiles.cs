using NetCoreServer;
using ServerLib.Utilities;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Web
{
    public class ResFiles
    {

        /// <summary>2026-12-06 (modding API v2): an image of Files/res or a mod's data/res (GameFiles), else the
        /// fallback picture, else 404 (there was an exception when the fallback was missing).</summary>
        static void SendImage(HttpsBackendSession session, string relative, string fallback)
        {
            string? path = Modding.GameFiles.PathOf(relative) ?? Modding.GameFiles.PathOf(fallback);
            if (path == null)
            {
                session.SendResponse(Utils.BuildResponse(session.Response, 404, "text/plain", "no image"));
                return;
            }
            string type = path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ? "image/jpeg" : "image/png";
            session.SendResponse(Utils.BuildResponse(session.Response, 200, type, File.ReadAllBytes(path)));
        }

        /// <summary>2026-12-06 (modding API v2): a server skill's icon (res/skills/&lt;id&gt;.png of Files/ or a mod's data/).</summary>
        [HTTP("GET", "/files/skill/icon/{icon}")]
        public static bool GetFilesSkillIcon(HttpRequest request, HttpsBackendSession session)
        {
            string icon = session.HttpParam["icon"] ?? "";
            if (icon.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 || icon.Contains(".."))
            {
                session.SendResponse(Utils.BuildResponse(session.Response, 404, "text/plain", "no image"));
                return true;
            }
            SendImage(session, "res/skills/" + icon, "res/noimage/quest.png");
            return true;
        }

        [HTTP("GET", "/files/trader/avatar/{avatar}")]
        public static bool GetFilesAvatar(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string avatar = session.HttpParam["avatar"].Replace("jpg", "png");
            SendImage(session, "res/trader/" + avatar, "res/noimage/avatar.png");
            return true;
        }

        /// <summary>0.5.0 (2026-12-01): banner images (Files/res/banners), used by handbook entries ("image":
        /// "files/banners/usec.jpg"). File names only.</summary>
        [HTTP("GET", "/files/banners/{banner}")]
        public static bool GetFilesBanner(HttpRequest request, HttpsBackendSession session)
        {
            string name = session.HttpParam["banner"] ?? "";
            bool safe = name.Length > 0 && name.IndexOfAny(new[] { '/', '\\', ':' }) < 0 && !name.Contains("..");
            string? path = safe ? Modding.GameFiles.PathOf("res/banners/" + name) : null; // 2026-12-06: or a mod's
            if (path == null)
            {
                SendImage(session, "res/noimage/handbook.png", "res/noimage/handbook.png");
                return true;
            }
            string type = name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            session.SendResponse(Utils.BuildResponse(session.Response, 200, type, File.ReadAllBytes(path)));
            return true;
        }

        // 0.5.0 (2026-12-02): handbook media (Files/res/media) that the game's files lack: pictures in entry texts
        // ("[img=name|caption]") and videos/sound tracks behind WATCH VIDEO. The client looks in its own
        // StreamingAssets/Handbook first and caches what it downloads. Big files come in parts, so the server never
        // holds a whole video in memory: mediainfo = {size, part, version}, mediapart/{index} = that part's bytes.
        const int MediaPart = 4 * 1024 * 1024;
        const long MediaWholeMax = 16L * 1024 * 1024;

        static string? MediaPath(string? name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 120 || name.IndexOfAny(new[] { '/', '\\', ':', '"' }) >= 0 || name.Contains("..")) return null;
            return Modding.GameFiles.PathOf("res/media/" + name); // 2026-12-06: or a mod's
        }

        static string MediaType(string name)
        {
            switch (Path.GetExtension(name).ToLowerInvariant())
            {
                case ".png": return "image/png";
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                case ".ogv": return "video/ogg";
                case ".ogg": return "audio/ogg";
                default: return "application/octet-stream";
            }
        }

        [HTTP("GET", "/files/media/{name}")]
        public static bool GetFilesMedia(HttpRequest request, HttpsBackendSession session)
        {
            string name = session.HttpParam["name"] ?? "";
            string? path = MediaPath(name);
            if (path == null || new FileInfo(path).Length > MediaWholeMax)
            {
                session.SendResponse(Utils.BuildResponse(session.Response, 404, "text/plain", "not found"));
                return true;
            }
            session.SendResponse(Utils.BuildResponse(session.Response, 200, MediaType(name), File.ReadAllBytes(path)));
            return true;
        }

        [HTTP("GET", "/files/mediainfo/{name}")]
        public static bool GetFilesMediaInfo(HttpRequest request, HttpsBackendSession session)
        {
            string? path = MediaPath(session.HttpParam["name"]);
            if (path == null)
            {
                session.SendResponse(Utils.BuildResponse(session.Response, 404, "application/json", "{\"size\":0,\"part\":0,\"version\":\"\"}"));
                return true;
            }
            var info = new FileInfo(path);
            string body = "{\"size\":" + info.Length + ",\"part\":" + MediaPart + ",\"version\":\"" + info.LastWriteTimeUtc.Ticks + "\"}";
            session.SendResponse(Utils.BuildResponse(session.Response, 200, "application/json", body));
            return true;
        }

        [HTTP("GET", "/files/mediapart/{index}/{name}")]
        public static bool GetFilesMediaPart(HttpRequest request, HttpsBackendSession session)
        {
            string? path = MediaPath(session.HttpParam["name"]);
            if (path == null || !int.TryParse(session.HttpParam["index"], out int index) || index < 0)
            {
                session.SendResponse(Utils.BuildResponse(session.Response, 404, "text/plain", "not found"));
                return true;
            }
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long start = (long)index * MediaPart;
            if (start >= stream.Length)
            {
                session.SendResponse(Utils.BuildResponse(session.Response, 404, "text/plain", "no such part"));
                return true;
            }
            stream.Position = start;
            byte[] part = new byte[(int)Math.Min(MediaPart, stream.Length - start)];
            int read = 0;
            while (read < part.Length)
            {
                int n = stream.Read(part, read, part.Length - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < part.Length) Array.Resize(ref part, read);
            session.SendResponse(Utils.BuildResponse(session.Response, 200, "application/octet-stream", part));
            return true;
        }

        [HTTP("GET", "/files/handbook/{handbook}")]
        public static bool GetFilesHandbook(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string handbook = session.HttpParam["handbook"].Replace("jpg", "png");
            SendImage(session, "res/handbook/" + handbook, "res/noimage/handbook.png");
            return true;
        }

        [HTTP("GET", "/files/Hideout/{Hideout}")]
        public static bool GetFilesHideout(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string Hideout = session.HttpParam["Hideout"].Replace("jpg", "png");
            SendImage(session, "res/hideout/" + Hideout, "res/noimage/hideout.png");
            return true;
        }

        [HTTP("GET", "/files/quest/icon/{quest}")]
        public static bool GetFilesQuestIcon(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string quest = session.HttpParam["quest"].Replace("jpg", "png");
            SendImage(session, "res/quest/" + quest, "res/noimage/quest.png");
            return true;
        }

    }
}
