using Newtonsoft.Json;

namespace ServerLib.Json
{
    // 0.5.0 (2026-12-01, user: "A new option next to mail, CLANS ... similarly to Contract Wars"): clan settings
    // (Controllers/ClanController.cs). All optional in server.json.
    public partial class ServerConfig
    {
        public partial class Base
        {
            [JsonProperty("clans")]
            public ClansConfig Clans { get; set; } = new();

            public class ClansConfig
            {
                /// <summary>Off: no clan routes answer (existing clans are kept on disk).</summary>
                [JsonProperty("enabled")]
                public bool Enabled { get; set; } = true;

                /// <summary>Player level needed to create a clan.</summary>
                [JsonProperty("createLevel")]
                public int CreateLevel { get; set; } = 10;

                /// <summary>One-time fee in roubles, taken from the creator's stash (0 = free).</summary>
                [JsonProperty("createCost")]
                public int CreateCost { get; set; } = 500000;

                /// <summary>Clan stashes on this server (off: nobody can open one; the items stay stored).</summary>
                [JsonProperty("stash")]
                public bool Stash { get; set; } = true;

                [JsonProperty("tagMinLength")]
                public int TagMinLength { get; set; } = 2;

                [JsonProperty("tagMaxLength")]
                public int TagMaxLength { get; set; } = 5;

                /// <summary>Unanswered invitations expire after this many hours.</summary>
                [JsonProperty("inviteHours")]
                public int InviteHours { get; set; } = 72;

                /// <summary>Entries kept in each clan's log.</summary>
                [JsonProperty("logSize")]
                public int LogSize { get; set; } = 300;

                /// <summary>Minutes a member may keep the clan stash open without any action before it is closed for them.</summary>
                [JsonProperty("stashIdleMinutes")]
                public int StashIdleMinutes { get; set; } = 10;

                /// <summary>Clan levels: total clan XP needed, member limit, stash rows (10 wide; 8..30, one stash
                /// template per row count in items.json, see ClanController.StashTemplates) and the share of a member's raid
                /// experience every other member gets. Members' raid experience is the clan's XP.</summary>
                [JsonProperty("levels")]
                public List<ClanLevel> Levels { get; set; } = new()
                {
                    new ClanLevel { Xp = 0, MaxMembers = 10, StashRows = 8, XpShare = 0.10 },
                    new ClanLevel { Xp = 50000, MaxMembers = 15, StashRows = 12, XpShare = 0.11 },
                    new ClanLevel { Xp = 150000, MaxMembers = 20, StashRows = 16, XpShare = 0.12 },
                    new ClanLevel { Xp = 400000, MaxMembers = 25, StashRows = 22, XpShare = 0.13 },
                    new ClanLevel { Xp = 1000000, MaxMembers = 30, StashRows = 30, XpShare = 0.15 },
                };
            }

            public class ClanLevel
            {
                [JsonProperty("xp")] public long Xp { get; set; }
                [JsonProperty("maxMembers")] public int MaxMembers { get; set; } = 10;
                [JsonProperty("stashRows")] public int StashRows { get; set; } = 8;
                [JsonProperty("xpShare")] public double XpShare { get; set; } = 0.10;
            }
        }
    }
}
