namespace ServerLib.Utilities
{
    /// <summary>
    /// 0.5.0 (2026-12-01): the HTTP request the current thread is answering (set by HTTPServer around each handler).
    /// Utils.GetSessionId uses the remote address for ban checks and caches the token lookup for the request, and
    /// AccountController.ValidateNickname knows whose nickname check it is without a session parameter.
    /// </summary>
    public static class RequestContext
    {
        [ThreadStatic] static string? remoteIp;
        [ThreadStatic] static string? cachedHeader;
        [ThreadStatic] static string? cachedAid;
        [ThreadStatic] static bool active;

        public static string? RemoteIp => active ? remoteIp : null;

        public static void Begin(string? ip)
        {
            active = true;
            remoteIp = NetAddress.Normalize(ip ?? "");
            cachedHeader = null;
            cachedAid = null;
        }

        public static void End()
        {
            active = false;
            remoteIp = null;
            cachedHeader = null;
            cachedAid = null;
        }

        /// <summary>The account id resolved for this X-WSSE value earlier in the same request.</summary>
        internal static bool TryCached(string header, out string aid)
        {
            if (active && cachedHeader != null && cachedHeader == header)
            {
                aid = cachedAid ?? "";
                return true;
            }
            aid = "";
            return false;
        }

        internal static void Cache(string header, string aid)
        {
            if (!active) return;
            cachedHeader = header;
            cachedAid = aid;
        }

        /// <summary>The account id of the current request's session ("" when none).</summary>
        public static string CurrentAid => active && cachedAid != null ? cachedAid : "";
    }
}
