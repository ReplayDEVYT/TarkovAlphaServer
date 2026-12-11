using Newtonsoft.Json;

namespace ServerLib.Json
{
    // 0.5.0 (2026-12-01): mod system settings (Controllers/ModController.cs, Web/ClientMods.cs).
    public partial class ServerConfig
    {
        public partial class Base
        {
            /// <summary>Mods (SPT-like layout: Mods/&lt;guid&gt;/mod.json + client/, server/, gameserver/). Optional.</summary>
            [JsonProperty("mods")]
            public ModsConfig Mods { get; set; } = new();
        }
    }

    public class ModsConfig
    {
        /// <summary>Off: /client/mods/* list nothing, no mod plugins are loaded or copied to game servers.</summary>
        [JsonProperty("enabled")]
        public bool Enabled { get; set; } = true;

        /// <summary>The mods folder, relative to the server's working folder (where Files/ is) or absolute.</summary>
        [JsonProperty("folder")]
        public string Folder { get; set; } = "Mods";

        /// <summary>Copy enabled mods' gameserver/ folders into the game server's BepInEx before each launch.</summary>
        [JsonProperty("gameServerMods")]
        public bool GameServerMods { get; set; } = true;

        /// <summary>
        /// A folder with BepInEx for game servers (winhttp.dll, doorstop_config.ini, BepInEx/core/...). Copied into the
        /// game server's folder (files that are not there yet) when game-server mods are enabled and it has no BepInEx.
        /// Relative paths are taken from the mods folder's parent (the server's working folder).
        /// </summary>
        [JsonProperty("gameServerBepInEx")]
        public string GameServerBepInEx { get; set; } = "Mods/_bepinex";

        /// <summary>Largest client file a mod may offer for download, in MB (bigger files are left out of the list).</summary>
        [JsonProperty("maxClientFileMb")]
        public int MaxClientFileMb { get; set; } = 200;

        /// <summary>2026-12-01: refuse a login whose game does not run every required client mod (the login body's "mods").
        /// Older clients send no list and are refused while a required client mod exists.</summary>
        [JsonProperty("enforceAtLogin")]
        public bool EnforceAtLogin { get; set; } = true;
    }
}
