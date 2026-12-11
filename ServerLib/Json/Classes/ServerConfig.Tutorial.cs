using Newtonsoft.Json;

namespace ServerLib.Json
{
    // 0.5.0 (2026-12-02): the tutorial raid new characters play first (Controllers/TutorialController.cs). Optional in
    // server.json.
    public partial class ServerConfig
    {
        public partial class Base
        {
            [JsonProperty("tutorial")]
            public TutorialConfig Tutorial { get; set; } = new();

            public class TutorialConfig
            {
                /// <summary>Off: new characters do not get the tutorial (characters already pending still play it).</summary>
                [JsonProperty("enabled")]
                public bool Enabled { get; set; } = true;
            }
        }
    }
}
