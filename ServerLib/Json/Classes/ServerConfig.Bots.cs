using Newtonsoft.Json;

namespace ServerLib.Json
{
    // 0.5.0 (2026-12-01): bot limits of online raids, read by the game server from /server/match/info ("botLimits").
    public partial class ServerConfig
    {
        public partial class Base
        {
            /// <summary>
            /// "bots": { "maxAlive": 8, "maxPerRaid": 15, "perMap": { "bigmap": { "maxAlive": 10, "maxPerRaid": 20 } } }
            /// maxAlive = bots alive at the same time, maxPerRaid = bots created in the whole raid. perMap keys are the
            /// location ids of Files/static/locations.json ("bigmap" = Customs, "factory4" = Factory, "Woods", "hvh"),
            /// compared without case; a missing value in a perMap entry (0) takes the global one.
            /// </summary>
            [JsonProperty("bots")]
            public BotsConfig Bots { get; set; } = new();
        }

        public class BotsConfig
        {
            [JsonProperty("maxAlive")]
            public int MaxAlive { get; set; } = 8;

            [JsonProperty("maxPerRaid")]
            public int MaxPerRaid { get; set; } = 15;

            [JsonProperty("perMap")]
            public Dictionary<string, BotLimits> PerMap { get; set; } = new();

            /// <summary>The limits for one location id.</summary>
            public BotLimits For(string? locationId)
            {
                var result = new BotLimits { MaxAlive = MaxAlive, MaxPerRaid = MaxPerRaid };
                if (!string.IsNullOrEmpty(locationId) && PerMap != null)
                    foreach (var pair in PerMap)
                        if (pair.Value != null && string.Equals(pair.Key, locationId, StringComparison.OrdinalIgnoreCase))
                        {
                            if (pair.Value.MaxAlive > 0) result.MaxAlive = pair.Value.MaxAlive;
                            if (pair.Value.MaxPerRaid > 0) result.MaxPerRaid = pair.Value.MaxPerRaid;
                        }
                result.MaxAlive = Math.Max(0, result.MaxAlive);
                result.MaxPerRaid = Math.Max(0, result.MaxPerRaid);
                return result;
            }
        }

        public class BotLimits
        {
            [JsonProperty("maxAlive")]
            public int MaxAlive { get; set; }

            [JsonProperty("maxPerRaid")]
            public int MaxPerRaid { get; set; }
        }
    }
}

namespace ServerLib.Json
{
    // 0.5.0 (2026-12-01): game-server and test options of matchmaking (server.json "matchmaking").
    public partial class MatchmakingConfig
    {
        /// <summary>
        /// The game server refuses inventory commands its own item copy cannot apply (and resyncs the player) instead of
        /// accepting and relaying them. Sent to the game server in /server/match/info "strictItemCopy". Default off until tested.
        /// </summary>
        [JsonProperty("strictItemCopy")]
        public bool StrictItemCopy { get; set; } = false;

        /// <summary>
        /// Test only (Tools/LagProxy): players are told the match port + this offset (a relay in front of the game server);
        /// the game server and the backend's own port checks keep the real port. 0 = off.
        /// </summary>
        [JsonProperty("testPortOffset")]
        public int TestPortOffset { get; set; } = 0;
    }
}
