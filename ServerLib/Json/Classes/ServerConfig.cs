using Newtonsoft.Json;

namespace ServerLib.Json
{
    // 0.5.0 (2026-12-01): partial so each feature keeps its settings in its own file (ServerConfig.<Feature>.cs).
    public partial class ServerConfig
    {
        public partial class Base
        {
            [JsonProperty("ip")]
            public string Ip { get; set; }

            [JsonProperty("port")]
            public int Port { get; set; }

            [JsonProperty("name")]
            public string Name { get; set; }

            [JsonProperty("version")]
            public string Version { get; set; }

            /// <summary>0.5.0 (2026-12-03): a short text about the server (message of the day) for the game's server
            /// browser info page. Optional.</summary>
            [JsonProperty("description")]
            public string? Description { get; set; }

            [JsonProperty("debug")]     //  Can be used same as argument
            public bool Debug { get; set; }

            [JsonProperty("servers")]   //   Multiplayer server IPS
            public List<IPPort> Servers { get; set; }

            /// <summary>Usernames (or account ids) of server admins, besides accounts made Admin with !op.</summary>
            [JsonProperty("admins")]
            public List<string> Admins { get; set; } = new();

            [JsonProperty("matchmaking")]   //   Optional; defaults apply when missing
            public MatchmakingConfig Matchmaking { get; set; } = new();

            [JsonProperty("quests")]        //   Optional; defaults apply when missing
            public QuestsConfig Quests { get; set; } = new();

            public class QuestsConfig
            {
                /// <summary>QuestAccept / QuestComplete check the conditions the backend can evaluate (level, standing,
                /// other quests, counters, items, sales). Off: the client's word is taken.</summary>
                [JsonProperty("verifyConditions")]
                public bool VerifyConditions { get; set; } = true;
            }

            [JsonProperty("trading")]
            public TradingConfig Trading { get; set; } = new();

            public class TradingConfig
            {
                /// <summary>Minutes between trader restocks (limited stock refills to the assort file's counts). 0 = never.</summary>
                [JsonProperty("restockMinutes")]
                public int RestockMinutes { get; set; } = 60;

                /// <summary>Offers with at least this many in the assort file never run out.</summary>
                [JsonProperty("unlimitedStock")]
                public int UnlimitedStock { get; set; } = 99999;

                /// <summary>Hide offers above the player's loyalty level (loyal_level_items) and refuse buying them.</summary>
                [JsonProperty("loyaltyLevels")]
                public bool LoyaltyLevels { get; set; } = true;

                /// <summary>Occasional sales: at each restock a trader starts one with this chance, lasting until the next restock.</summary>
                [JsonProperty("sales")]
                public bool Sales { get; set; } = true;

                /// <summary>Chance (0..1) per trader and restock that a sale starts.</summary>
                [JsonProperty("saleChance")]
                public double SaleChance { get; set; } = 0.2;

                /// <summary>Sale size in percent off money prices, picked between these two.</summary>
                [JsonProperty("saleMinPercent")]
                public int SaleMinPercent { get; set; } = 10;

                [JsonProperty("saleMaxPercent")]
                public int SaleMaxPercent { get; set; } = 30;

                // Reconstruction (2026-11-28): traders that never have a sale (the everything traders sell for 1 rouble,
                // a sale changes no price; user report of a hang with the everything trader's discount)
                [JsonProperty("noSaleTraders")]
                public List<string> NoSaleTraders { get; set; } = new List<string> { "5e7e7e7e7e7e7e7e7e7e7e7e", "5e7e7e7e7e7e7e7e7e7e7e7f" };
            }

            /// <summary>Discord status message (Controllers/DiscordStatus.cs). Optional; off without a webhook URL.</summary>
            [JsonProperty("discord")]
            public DiscordConfig Discord { get; set; } = new();

            public class DiscordConfig
            {
                /// <summary>Channel webhook (Server Settings, Integrations, Webhooks, Copy Webhook URL). Empty = off.</summary>
                [JsonProperty("webhookUrl")]
                public string WebhookUrl { get; set; } = "";

                /// <summary>Seconds between updates of the status message (at least 15).</summary>
                [JsonProperty("updateSeconds")]
                public int UpdateSeconds { get; set; } = 60;

                /// <summary>Show the leaderboard (highest level, most kills) under the status.</summary>
                [JsonProperty("leaderboard")]
                public bool Leaderboard { get; set; } = true;

                /// <summary>Players per leaderboard list (1 to 25).</summary>
                [JsonProperty("leaderboardSize")]
                public int LeaderboardSize { get; set; } = 10;

                /// <summary>Nicknames left out of the leaderboard (test or admin characters).</summary>
                [JsonProperty("leaderboardExclude")]
                public List<string> LeaderboardExclude { get; set; } = new();

                /// <summary>Address players connect to, shown in the message ("" = not shown).</summary>
                [JsonProperty("address")]
                public string Address { get; set; } = "";
            }

            public class IPPort
            {
                [JsonProperty("ip")]
                public string Ip { get; set; }
                [JsonProperty("port")]
                public int Port { get; set; }
            
            }
        }
    }
}

namespace ServerLib.Json
{
    /// <summary>
    /// How matches get a game server address. See MatchController.
    /// </summary>
    public partial class MatchmakingConfig
    {
        /// <summary>
        /// "dedicated": every match gets its own port from [portStart, portEnd] on matchIp.
        /// "host": the player who creates the match hosts it on their own address and port.
        /// "auto": players who registered a host port host their matches, everyone else gets a dedicated port.
        /// </summary>
        [JsonProperty("mode")]
        public string Mode { get; set; } = "auto";

        /// <summary>Address handed to clients for dedicated matches. Empty = servers[0].ip.</summary>
        [JsonProperty("matchIp")]
        public string MatchIp { get; set; } = "";

        /// <summary>Address handed out for a player-hosted match when the host reached the backend over loopback. Empty = matchIp.</summary>
        [JsonProperty("hostPublicIp")]
        public string HostPublicIp { get; set; } = "";

        [JsonProperty("portStart")]
        public int PortStart { get; set; } = 7777;

        [JsonProperty("portEnd")]
        public int PortEnd { get; set; } = 7796;

        [JsonProperty("hostDefaultPort")]
        public int HostDefaultPort { get; set; } = 7777;

        [JsonProperty("minPlayers")]
        public int MinPlayers { get; set; } = 1;

        [JsonProperty("maxPlayers")]
        public int MaxPlayers { get; set; } = 10;

        /// <summary>Seconds a match stays open for more players before it starts.</summary>
        [JsonProperty("startDelaySeconds")]
        public int StartDelaySeconds { get; set; } = 10;

        /// <summary>
        /// Upper limit for the wait a player picks in the game (POST /client/match/wait/{seconds}); their
        /// choice replaces startDelaySeconds for the matches they create.
        /// </summary>
        [JsonProperty("maxStartDelaySeconds")]
        public int MaxStartDelaySeconds { get; set; } = 300;

        /// <summary>When true a match only starts after its game server called /server/match/ready/{matchId}.</summary>
        [JsonProperty("requireServerReady")]
        public bool RequireServerReady { get; set; } = false;

        /// <summary>Matches older than this are removed (raid crashed, nobody exited).</summary>
        /// <summary>
        /// Path of the game exe with the reconstructed Assembly-CSharp; the backend starts a headless game server for
        /// every dedicated match on that match's port. A relative path is taken from the server's folder. Empty = the
        /// stripped copy next to the server exe (GameServer\Escape from Tarkov Alpha.exe, Tools\make_game_server.ps1)
        /// when it exists, otherwise none (you start game servers yourself).
        /// </summary>
        [JsonProperty("gameServerPath")]
        public string GameServerPath { get; set; } = "";

        /// <summary>Extra command-line arguments for launched game servers.</summary>
        [JsonProperty("gameServerArgs")]
        public string GameServerArgs { get; set; } = "";

        /// <summary>A launched game server that has not reported ready by then cancels its match.</summary>
        [JsonProperty("gameServerStartTimeoutSeconds")]
        public int GameServerStartTimeoutSeconds { get; set; } = 90;

        [JsonProperty("matchTimeoutMinutes")]
        public int MatchTimeoutMinutes { get; set; } = 90;

        /// <summary>Raid length in minutes (the offline game uses 50). At the end everyone still in the raid leaves it.</summary>
        [JsonProperty("raidMinutes")]
        public int RaidMinutes { get; set; } = 50;

        /// <summary>
        /// No longer used (since 1.3.3, 2026-11-30): late joining does not look at the player count any more, only at
        /// maxPlayers and lateJoinMinutes. Kept so existing server.json files still load.
        /// </summary>
        [JsonProperty("lateJoinPlayerFraction")]
        public double LateJoinPlayerFraction { get; set; } = 0.5;

        /// <summary>
        /// A started match still takes new players (up to maxPlayers) while it started less than this many minutes ago
        /// (0 = never join a started match).
        /// </summary>
        [JsonProperty("lateJoinMinutes")]
        public int LateJoinMinutes { get; set; } = 10;

        /// <summary>
        /// Seconds a player who lost the connection (or closed the game) can rejoin their raid: the game server keeps
        /// their character, and the game offers "Reconnect" after the next login. 0 = leaving is final.
        /// </summary>
        [JsonProperty("reconnectSeconds")]
        public int ReconnectSeconds { get; set; } = 180;

        /// <summary>Save the character after an online raid (items found, used, lost, statistics). false = raids change nothing.</summary>
        [JsonProperty("saveOnlineRaids")]
        public bool SaveOnlineRaids { get; set; } = true;

        /// <summary>
        /// On death, missing in action (raid time ran out) or leaving the raid, the character loses everything it wore and carried except the secure container
        /// with its contents, the pockets item itself and the scabbard; health is restored. Online and offline raids.
        /// </summary>
        [JsonProperty("loseGearOnDeath")]
        public bool LoseGearOnDeath { get; set; } = true;

        /// <summary>How far apart (m) players of one group spawn (players who queue in the same group join one match).</summary>
        [JsonProperty("groupSpawnRadius")]
        public float GroupSpawnRadius { get; set; } = 3f;

        /// <summary>
        /// World clock (ported from 0.1.0.1191's /client/weather2 "acceleration"; patch 1036: "server time runs 4x
        /// faster"): the time of day runs this many times faster than real time, the same for everyone. Online raids
        /// start at the world clock's time and keep running at this speed. 1 = real time.
        /// </summary>
        [JsonProperty("timeAcceleration")]
        public float TimeAcceleration { get; set; } = 4f;

        /// <summary>
        /// Season of every raid (2026-11-29, winter season): "winter" (snow instead of rain, winter fog, visible breath),
        /// "summer", or "auto" = winter from 15 November to 15 March (real date). Sent with /client/weather2, so every
        /// player and the game server get the same.
        /// 0.5.0 (2026-12-01): default "summer" (winter turned off; client 0.5.0 also ignores "winter", SeasonRecon).
        /// </summary>
        [JsonProperty("season")]
        public string Season { get; set; } = "summer";
    }
}
