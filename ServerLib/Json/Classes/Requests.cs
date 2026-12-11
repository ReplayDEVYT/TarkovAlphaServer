using EFT;
using Newtonsoft.Json;

namespace ServerLib.Json.Classes
{
    public class Requests
    {
        public class Register
        {
            public string email;
            public string pass;
            // 0.5.0 (2026-12-01): sent by client 0.5.0 (AccountScreen) for ban checks; null from older clients
            public string? device_id;
            public List<string>? macs;
        }

        public class OnlyMail
        {
            public string email;
        }
        public class Uid
        {
            public string uid;
        }

        public class QuestList
        {
            public bool completed;
        }

        public class ProfileSave
        {
            public Character.Base Profile;
            public ExitStatus exitStatus;
        }

        public class MatchJoin
        {
            public string location;
            public string mode;
            public bool develop;
        }

        public class Create
        {
            public string side;
            public string nickname;
            /// <summary>(2026-12-03, optional) head bundle path and voice chosen on the creation screen (1.0's names).</summary>
            public string? headId;
            // 0.5.0 (2026-12-03): skill preset chosen at creation (SkillsController.ApplyPreset)
            public string? skillPreset;
            public string? voiceId;
        }

        public class Nickname
        {
            public string nickname;
        }

        public class HardwareCode
        {
            public string email;
            public string device_id;
            public string activateCode;
        }

        public class Validate
        {
            public Version version;
            public bool develop;
        }

        public class Version
        {
            public string major;
            public string minor;
            public string game;
            public string backend;
            public string taxonomy;

            public override string ToString()
            {
                return $"{major}.{minor}.{game}.{backend}.{taxonomy}";
            }
        }

        public class Login
        {
            public string email;
            public string pass;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public Version version; 
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public string device_id;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public bool develop;
            /// <summary>0.5.0 (2026-12-01): SHA-256 hex hashes of the PC's physical MAC addresses (client Class1024 "macs"),
            /// for bans (BanController). Null from older clients.</summary>
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public List<string>? macs;
            /// <summary>2026-12-01: "guid@version" of the mods the game runs in this session (client 0.5.0 Class1024 "mods",
            /// ModLoaderRecon.RunningMods). Null from older clients. ModController.MissingAtLogin checks it.</summary>
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public List<string>? mods;
        }
    }
}
