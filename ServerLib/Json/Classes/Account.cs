using Newtonsoft.Json;
using ServerLib.Json.Enums;

namespace ServerLib.Json.Classes
{
    public class Account
    {
        [JsonProperty("id")]
        public int Id { get; set; }

        [JsonProperty("aid")]
        public string Aid { get; set; }

        /// <summary>The username (the game's login field still calls the JSON field "email").</summary>
        [JsonProperty("email")]
        public string Email { get; set; }

        /// <summary>
        /// Before 0.5.0: the client's MD5 hex of the typed password as is (or its MD5 again with custom.json useSha1).
        /// Converted to <see cref="PasswordHash"/> at the next successful login and then removed (null is not written).
        /// </summary>
        [JsonProperty("password", NullValueHandling = NullValueHandling.Ignore)]
        public string? Password { get; set; }

        /// <summary>0.5.0 (2026-12-01): "pbkdf2-sha256$&lt;iterations&gt;$&lt;salt base64&gt;$&lt;hash base64&gt;" of the
        /// client's MD5 hex (Utilities/PasswordHash).</summary>
        [JsonProperty("passwordHash", NullValueHandling = NullValueHandling.Ignore)]
        public string? PasswordHash { get; set; }

        public EPerms Permission { get; set; }

        /// <summary>0.5.0: EMemberCategory flags set by the setcategory command (null = from the rank, server.json rankIcons).</summary>
        [JsonProperty("memberCategory", NullValueHandling = NullValueHandling.Ignore)]
        public int? MemberCategory { get; set; }

        /// <summary>0.5.0: an admin asked this player to change the password (resetpassword); cleared by /client/account/password.</summary>
        [JsonProperty("passwordResetRequested", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool PasswordResetRequested { get; set; }

        /// <summary>0.5.0: the character nickname before a wipe (/client/account/wipe): pre-filled and reserved for this account.</summary>
        [JsonProperty("lastNickname", NullValueHandling = NullValueHandling.Ignore)]
        public string? LastNickname { get; set; }

        /// <summary>0.5.0: addresses, device ids and MAC hashes this account logged in with (bans spread to them, BanController).</summary>
        [JsonProperty("seen", NullValueHandling = NullValueHandling.Ignore)]
        public SeenInfo? Seen { get; set; }

        [JsonProperty("created", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public long Created { get; set; }

        [JsonProperty("lastLogin", DefaultValueHandling = DefaultValueHandling.Ignore)]
        public long LastLogin { get; set; }

        public class SeenInfo
        {
            [JsonProperty("ips")]
            public List<string> Ips { get; set; } = new();

            [JsonProperty("hwids")]
            public List<string> Hwids { get; set; } = new();

            [JsonProperty("macs")]
            public List<string> Macs { get; set; } = new();
        }
    }
}
