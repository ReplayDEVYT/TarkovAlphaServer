using ServerLib.Controllers;

namespace ServerLib.Utilities
{
    /// <summary>
    /// The server's world clock (ported from 0.1.0.1191: /client/weather2 carries date, time and acceleration; the
    /// client's session keeps them as LocationTime / Acceleration). The time of day is real UTC time sped up by
    /// matchmaking.timeAcceleration, counted from the Unix epoch, so every request and every server restart agrees.
    /// </summary>
    public static class WorldClock
    {
        public static float Acceleration
        {
            get
            {
                float a = (ConfigController.Configs.Server?.Matchmaking ?? new Json.MatchmakingConfig()).TimeAcceleration;
                return a > 0f ? a : 1f;
            }
        }

        /// <summary>The world's date and time of day now.</summary>
        public static DateTime Now()
        {
            DateTime utc = DateTime.UtcNow;
            double seconds = (utc - DateTime.UnixEpoch).TotalSeconds * Acceleration;
            double ofDay = seconds % 86400.0;
            return utc.Date + TimeSpan.FromSeconds(ofDay);
        }

        /// <summary>
        /// "winter" or "summer" for /client/weather2 (matchmaking.season; "auto": winter from 15 November to 15 March).
        /// </summary>
        public static string Season()
        {
            string s = ((ConfigController.Configs.Server?.Matchmaking ?? new Json.MatchmakingConfig()).Season ?? "auto").Trim().ToLowerInvariant();
            if (s == "winter" || s == "summer")
            {
                return s;
            }
            DateTime d = DateTime.UtcNow;
            bool winter = d.Month == 12 || d.Month == 1 || d.Month == 2 || (d.Month == 11 && d.Day >= 15) || (d.Month == 3 && d.Day < 15);
            return winter ? "winter" : "summer";
        }

        /// <summary>"yyyy-MM-dd" and "HH:mm:ss" (the strings 1191's client parses with DateTime.Parse).</summary>
        public static void Strings(out string date, out string time)
        {
            DateTime now = Now();
            date = now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            time = now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
