using Newtonsoft.Json;

namespace ServerLib.Json
{
    // 0.5.0 (2026-12-01): account security, sessions, HTTPS, join tickets, member icons. All optional in server.json;
    // the defaults below apply when a setting (or the whole "security" block) is missing.
    public partial class ServerConfig
    {
        public partial class Base
        {
            /// <summary>
            /// "security": {
            ///   "allowLegacyAidSessions": false,  // also accept the account id as session (clients before 0.5.0). Unsafe:
            ///                                     // account ids are visible to other players. Only for a short transition.
            ///   "sessionIdleDays": 7,             // a login token not used for this many days expires
            ///   "requireJoinTicket": true,        // game servers refuse UNET joins without the ticket from the backend
            ///   "allowMatchIpAuth": true,         // /server/... calls from the match's own address are allowed without the
            ///                                     // match secret (game servers started by hand on another PC, older builds)
            ///   "maxLoginFailures": 10,           // wrong passwords per address + username before a pause
            ///   "loginLockMinutes": 5,
            ///   "https": {
            ///     "enabled": false,               // serve the public port over HTTPS (clients 0.5.0+: https:// server entry)
            ///     "pfxPath": "certs/server.pfx",  // certificate (e.g. Let's Encrypt via win-acme, exported as .pfx);
            ///                                     // missing = a self-signed one is made on first start and saved there
            ///     "pfxPassword": "",
            ///     "certHosts": [],                // extra names/addresses for the self-signed certificate (server ip,
            ///                                     // localhost, this PC's name and addresses are always in it)
            ///     "allowLegacyTls": false,        // also TLS 1.0/1.1 on the public port. Needed only by game servers on
            ///                                     // ANOTHER PC (Mono in Unity 5.3 speaks TLS 1.0 only); game servers the
            ///                                     // backend starts use the plain loopback listener below
            ///     "localHttpPort": 0              // plain-HTTP listener on 127.0.0.1 for game servers on this PC
            ///                                     // (0 = port + 1); always on while https is enabled
            ///   }
            /// }
            /// </summary>
            [JsonProperty("security")]
            public SecurityConfig Security { get; set; } = new();

            /// <summary>
            /// Member icon (0.8 EMemberCategory flags) per rank, shown next to player names: Owner/Admin = Developer (1),
            /// Moderator = ChatModerator (32); 0x100 (256) = Emissary (the newer client's icon, when the client has it).
            /// An account's own "memberCategory" (setcategory, e.g. UniqueId 2 = EOD style) overrides this.
            /// </summary>
            [JsonProperty("rankIcons")]
            public Dictionary<string, int> RankIcons { get; set; } = new(StringComparer.OrdinalIgnoreCase)
            {
                { "Owner", 1 },
                { "Admin", 1 },
                { "Moderator", 32 },
                { "User", 0 }
            };
        }

        public class SecurityConfig
        {
            [JsonProperty("allowLegacyAidSessions")]
            public bool AllowLegacyAidSessions { get; set; } = false;

            [JsonProperty("sessionIdleDays")]
            public int SessionIdleDays { get; set; } = 7;

            [JsonProperty("requireJoinTicket")]
            public bool RequireJoinTicket { get; set; } = true;

            [JsonProperty("allowMatchIpAuth")]
            public bool AllowMatchIpAuth { get; set; } = true;

            [JsonProperty("maxLoginFailures")]
            public int MaxLoginFailures { get; set; } = 10;

            [JsonProperty("loginLockMinutes")]
            public int LoginLockMinutes { get; set; } = 5;

            [JsonProperty("https")]
            public HttpsConfig Https { get; set; } = new();
        }

        public class HttpsConfig
        {
            [JsonProperty("enabled")]
            public bool Enabled { get; set; } = false;

            [JsonProperty("pfxPath")]
            public string PfxPath { get; set; } = "certs/server.pfx";

            [JsonProperty("pfxPassword")]
            public string PfxPassword { get; set; } = "";

            [JsonProperty("certHosts")]
            public List<string> CertHosts { get; set; } = new();

            [JsonProperty("allowLegacyTls")]
            public bool AllowLegacyTls { get; set; } = false;

            [JsonProperty("localHttpPort")]
            public int LocalHttpPort { get; set; } = 0;
        }
    }
}
