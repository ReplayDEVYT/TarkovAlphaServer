using Newtonsoft.Json;

namespace ServerLib.Json
{
    // 0.5.0 (2026-12-02): several characters per account (Controllers/ProfilesController.cs). Optional in server.json.
    public partial class ServerConfig
    {
        public partial class Base
        {
            [JsonProperty("profiles")]
            public ProfilesConfig Profiles { get; set; } = new();

            public class ProfilesConfig
            {
                /// <summary>Hard cap of characters per account (the active one included), whatever is unlocked.</summary>
                [JsonProperty("maxCharacters")]
                public int MaxCharacters { get; set; } = 4;

                /// <summary>(2026-12-03) Slots every account has: the first character plus extra ones (user: "1 extra
                /// profile by default").</summary>
                [JsonProperty("baseSlots")]
                public int BaseSlots { get; set; } = 2;

                /// <summary>(2026-12-03) Extra slots unlocked when any of the account's characters reaches the level; the
                /// character made in such a slot is a special character with the slot's perks (user: "every profile will
                /// be unlocked by reaching certain levels ... special perks").</summary>
                [JsonProperty("unlocks")]
                public List<SlotUnlock>? Unlocks { get; set; }

                public static List<SlotUnlock> DefaultUnlocks() => new()
                {
                    new SlotUnlock { Level = 15, StashRows = 10, EnergyPercent = 5, HydrationPercent = 5, StaminaPercent = 5 },
                    // 2026-12-03 (user): the second unlock is a golden level-50 slot with more rewards, a starting kit,
                    // the Emissary name icon and exclusive heads / voices
                    new SlotUnlock
                    {
                        Level = 50, StashRows = 20, EnergyPercent = 10, HydrationPercent = 10, StaminaPercent = 10,
                        QuestRewardPercent = 15, ExperiencePercent = 15, Golden = true, MemberCategory = 0x100,
                        Kit = new()
                        {
                            new KitItem { Tpl = "5447a9cd4bdc2dbd208b4567" },                 // M4A1 (PresetTrader build)
                            new KitItem { Tpl = "5644bd2b4bdc2d3b4c8b4572" },                 // AK-74N
                            new KitItem { Tpl = "5926bb2186f7744b1c6c6e60" },                 // MP5
                            new KitItem { Tpl = "55d4887d4bdc2d962f8b4570", Count = 2 },      // STANAG 30
                            new KitItem { Tpl = "55d480c04bdc2d1d4e8b456a", Count = 2 },      // AK-74 6L23 30
                            new KitItem { Tpl = "5926c3b286f774640d189b6b", Count = 2 },      // MP5 30
                            new KitItem { Tpl = "54527a984bdc2d4e668b4567", Count = 120 },    // 5.56x45 M193
                            new KitItem { Tpl = "56dff3afd2720bba668b4567", Count = 120 },    // 5.45x39 PS
                            new KitItem { Tpl = "56d59d3ad2720bdb418b4577", Count = 120 },    // 9x19 Pst gzh
                            new KitItem { Tpl = "5c0e51be86f774598e797894" },                 // 6B13 armor
                            new KitItem { Tpl = "5a7c4850e899ef00150be885" },                 // 6B47 helmet
                            new KitItem { Tpl = "5449016a4bdc2d6f028b456f", Count = 750000 }, // roubles
                        }
                    },
                };
            }

            public class SlotUnlock
            {
                [JsonProperty("level")]
                public int Level { get; set; }

                /// <summary>Extra stash rows (the stash template with that many more rows must exist in items.json:
                /// id 6c1a5100000000000000b + total rows, e.g. b110 for 100 + 10).</summary>
                [JsonProperty("stashRows")]
                public int StashRows { get; set; }

                /// <summary>More maximum energy, in percent.</summary>
                [JsonProperty("energyPercent")]
                public int EnergyPercent { get; set; }

                /// <summary>More maximum hydration, in percent.</summary>
                [JsonProperty("hydrationPercent")]
                public int HydrationPercent { get; set; }

                /// <summary>More stamina capacity and recovery, in percent (applied by the client).</summary>
                [JsonProperty("staminaPercent")]
                public int StaminaPercent { get; set; }

                /// <summary>(2026-12-03) More money, experience and trader standing from completed quests, in percent.</summary>
                [JsonProperty("questRewardPercent")]
                public int QuestRewardPercent { get; set; }

                /// <summary>More raid experience, in percent.</summary>
                [JsonProperty("experiencePercent")]
                public int ExperiencePercent { get; set; }

                /// <summary>The golden slot's look on the CHARACTERS screen and its exclusive heads / voices.</summary>
                [JsonProperty("golden")]
                public bool Golden { get; set; }

                /// <summary>Name icon flag (EMemberCategory, 0x100 = Emissary) while this character is the account's
                /// public one (its main, else the active one), unless the account has its own icon.</summary>
                [JsonProperty("memberCategory")]
                public int MemberCategory { get; set; }

                /// <summary>Items put in the character's stash once, when it is made in this slot (weapons as complete
                /// builds from the preset trader).</summary>
                [JsonProperty("kit")]
                public List<KitItem>? Kit { get; set; }
            }

            public class KitItem
            {
                [JsonProperty("tpl")]
                public string Tpl { get; set; } = "";

                [JsonProperty("count")]
                public int Count { get; set; } = 1;
            }
        }
    }
}
