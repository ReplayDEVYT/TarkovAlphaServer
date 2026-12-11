using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Handlers;
using ServerLib.Json.Classes;
using ServerLib.Utilities;

namespace ServerLib.Controllers
{
    /// <summary>
    /// 0.5.0 (2026-12-03, user: skill points from levels and quests, presets at character creation; Notes/skills-plan.md
    /// in the Unity project): the skill point balance belongs to the backend.
    /// - Points: 2 per 10 player levels (GrantLevelPoints; Skills.levelPoints remembers what was given), quest rewards
    ///   {"type": "Skill", "target": "Points", "value": N} (QuestController), spent one at a time for one level
    ///   (/client/skills/spend: +100 progress, not past elite).
    /// - Presets (Files/configs/skill_presets.json): chosen at character creation (skillPreset in
    ///   /client/game/profile/create): starting skill levels and / or free points.
    /// - A raid result cannot set the balance, levelPoints or the preset (MergeOnSave); skill progress comes from the
    ///   client (experience by use).
    /// </summary>
    public static class SkillsController
    {
        public const int PointsPerTenLevels = 2;

        /// <summary>Progress of the elite level (51 x 100): no point is spent past it.</summary>
        public const int EliteProgress = 5100;

        const string PresetFile = "Files/configs/skill_presets.json";

        public class Preset
        {
            public string id = "";
            public string name = "";
            public string nameRu = "";
            public string description = "";
            public string descriptionRu = "";
            /// <summary>Skill whose icon the card shows (ESkillId name).</summary>
            public string icon = "";
            /// <summary>Card picture: a file in the client's Resources/Reconstruction/Perks (EFT 1.0 seasonal perk icons).</summary>
            public string image = "";
            /// <summary>Starting levels per skill (ESkillId name -> levels).</summary>
            public Dictionary<string, int> skills = new();
            /// <summary>Free points to spend.</summary>
            public int points;
        }

        public static List<Preset> Presets()
        {
            try
            {
                string? text = Modding.GameFiles.Text("configs/skill_presets.json"); // 2026-12-06: + mods' presets
                if (text != null)
                    return JsonConvert.DeserializeObject<List<Preset>>(text) ?? new List<Preset>();
            }
            catch (Exception e)
            {
                Debug.PrintError("skill presets: " + e.Message, "SKILLS");
            }
            return new List<Preset>();
        }

        static Character.Skills Ensure(Character.Base ch)
        {
            ch.Skills ??= new Character.Skills { Mastering = Array.Empty<object>() };
            ch.Skills.Common ??= Array.Empty<Character.Common>();
            return ch.Skills;
        }

        static Character.Common Skill(Character.Base ch, string id)
        {
            var skills = Ensure(ch);
            var entry = skills.Common.FirstOrDefault(s => s != null && s.Id == id);
            if (entry == null)
            {
                entry = new Character.Common { Id = id };
                skills.Common = skills.Common.Concat(new[] { entry }).ToArray();
            }
            return entry;
        }

        /// <summary>Points for player levels not given yet (2 per 10 levels). True when something changed.</summary>
        public static bool GrantLevelPoints(Character.Base? ch)
        {
            if (ch?.Info == null)
                return false;
            var skills = Ensure(ch);
            int level = Math.Max(ch.Info.Level, QuestController.LevelFor(ch.Info.Experience));
            int target = PointsPerTenLevels * (level / 10);
            int given = skills.LevelPoints ?? 0;
            if (target <= given)
                return false;
            skills.Points += target - given;
            skills.LevelPoints = target;
            Debug.PrintInfo($"{ch.Info.Nickname}: +{target - given} skill points for level {level}", "SKILLS");
            return true;
        }

        /// <summary>A raid result keeps the backend's balance, level grants and preset.</summary>
        public static void MergeOnSave(Character.Base? stored, Character.Base incoming)
        {
            if (stored?.Skills == null)
                return;
            var skills = Ensure(incoming);
            skills.Points = stored.Skills.Points;
            skills.LevelPoints = stored.Skills.LevelPoints;
            skills.Preset = stored.Skills.Preset;
            // 2026-12-04 (skill tool): progress the backend gave since the raid began (trading experience, points spent)
            // is not lost to the client's older copy: the higher progress per skill wins
            foreach (var old in stored.Skills.Common ?? Array.Empty<Character.Common>())
            {
                if (old == null) continue;
                var now = Skill(incoming, old.Id);
                if (old.Progress > now.Progress) now.Progress = old.Progress;
                now.MaxAchieved = Math.Max(now.MaxAchieved, Math.Max(old.MaxAchieved, now.Progress));
            }
        }

        // ---- 2026-12-04 (skill tool): bonuses the backend applies and trading experience. Files/configs/skill_trading.json
        // is written by the client project's Reconstruction > Skill Editor (Export): {"bonuses": [{skill, buff, perLevel,
        // elite, eliteOnly}], "xp": [{skill, perDeal}]}. Values are percents, as in the client.
        const string TradingFile = "Files/configs/skill_trading.json";

        public class TradingBonus
        {
            public string skill = "";
            public string buff = "";
            public double perLevel;
            public double elite;
            public bool eliteOnly;
        }

        public class TradingXp
        {
            public string skill = "";
            public double perDeal;
            // 2026-12-04 (second skill pass): Task Performance (per completed task), Clean Operations (per raid survived
            // with every equipped item), Weapon Modding (per part attached to a weapon in the menu, once per part)
            public double perQuest;
            public double perCleanExtract;
            public double perModInstall;
        }

        public class TradingConfig
        {
            public List<TradingBonus> bonuses = new();
            public List<TradingXp> xp = new();
            // 2026-12-04 (custom skills): the skills made in the client's Skill Editor (ESkillId names it added)
            public List<string> custom = new();
        }

        /// <summary>A skill id the client knows: the game's (SkillId) or a custom one of skill_trading.json.</summary>
        public static bool Known(string? skillId)
        {
            if (string.IsNullOrEmpty(skillId)) return false;
            return Enum.GetNames(typeof(SkillId)).Contains(skillId) || Trading().custom.Contains(skillId) || DefinitionIds().Contains(skillId);
        }

        /// <summary>2026-12-06 (modding API v2): skills defined on the server (mods' configs/skill_definitions.json,
        /// {"Skills": [client SkillConfigRecon.Skill objects, Id 2000 and up]}). The client's profile stores their
        /// ids as numbers ("2000").</summary>
        public static JObject Definitions()
        {
            try
            {
                string? text = Modding.GameFiles.Text("configs/skill_definitions.json");
                if (text != null && JToken.Parse(text) is JObject root) return root;
            }
            catch (Exception e)
            {
                Debug.PrintError("skill definitions: " + e.Message, "SKILLS");
            }
            return new JObject { ["Skills"] = new JArray() };
        }

        static HashSet<string> DefinitionIds()
        {
            var ids = new HashSet<string>();
            foreach (var skill in Definitions()["Skills"] as JArray ?? new JArray())
            {
                string? id = skill["Id"]?.ToString();
                if (!string.IsNullOrEmpty(id)) ids.Add(id);
            }
            return ids;
        }

        static TradingConfig? tradingConfig;
        static string tradingStamp = "";

        static TradingConfig Trading()
        {
            try
            {
                // 2026-12-06: Files/ + mods' bonuses / xp / custom skills (GameFiles)
                const string relative = "configs/skill_trading.json";
                if (!Modding.GameFiles.Exists(relative)) return tradingConfig = new TradingConfig();
                var stamp = Modding.GameFiles.Stamp(relative);
                if (tradingConfig == null || stamp != tradingStamp)
                {
                    tradingConfig = JsonConvert.DeserializeObject<TradingConfig>(Modding.GameFiles.Text(relative)!) ?? new TradingConfig();
                    tradingStamp = stamp;
                }
            }
            catch (Exception e)
            {
                Debug.PrintError("skill trading config: " + e.Message, "SKILLS");
                tradingConfig ??= new TradingConfig();
            }
            return tradingConfig;
        }

        /// <summary>A skill's level (0..50, 51 = elite) from its progress.</summary>
        public static int Level(Character.Base ch, string skillId)
        {
            var entry = ch.Skills?.Common?.FirstOrDefault(s => s != null && s.Id == skillId);
            long progress = entry?.Progress ?? 0;
            return progress >= EliteProgress ? 51 : (int)Math.Min(50, progress / 100);
        }

        /// <summary>The summed value (percent) of a backend-applied bonus over the player's skills.</summary>
        public static double Bonus(Character.Base? ch, string buff)
        {
            if (ch == null) return 0;
            double sum = 0;
            foreach (var b in Trading().bonuses)
            {
                if (b == null || b.buff != buff) continue;
                int level = Level(ch, b.skill);
                sum += b.eliteOnly ? (level > 50 ? b.elite : 0) : b.perLevel * Math.Min(50, level) + (level > 50 ? b.elite : 0);
            }
            return sum;
        }

        /// <summary>Multiplier for money a trader asks (CharismaBuff1: "decreases trader cash prices"), at most -50%.</summary>
        public static double BuyFactor(Character.Base? ch) => 1.0 - Math.Clamp(Bonus(ch, "CharismaBuff1"), 0, 50) / 100.0;

        /// <summary>Multiplier for what traders pay (TradingSellPriceInc), at most +50%.</summary>
        public static double SellFactor(Character.Base? ch) => 1.0 + Math.Clamp(Bonus(ch, "TradingSellPriceInc"), 0, 50) / 100.0;

        /// <summary>Experience for one deal with a trader (buy or sell).</summary>
        public static void TradeXp(Character.Base ch)
        {
            foreach (var x in Trading().xp)
                if (x != null && x.perDeal > 0 && Level(ch, x.skill) <= 50)
                    AddProgress(ch, x.skill, x.perDeal);
        }

        /// <summary>2026-12-04: multiplier for trader repair prices (Clean Operations' RepairPriceRed), at most -50%.</summary>
        public static double RepairFactor(Character.Base? ch) => 1.0 - Math.Clamp(Bonus(ch, "RepairPriceRed"), 0, 50) / 100.0;

        /// <summary>2026-12-04: multiplier for task rewards: money, experience, standing (Task Performance's TaskRewardInc).</summary>
        public static double TaskRewardFactor(Character.Base? ch) => 1.0 + Math.Clamp(Bonus(ch, "TaskRewardInc"), 0, 100) / 100.0;

        static void GiveXp(Character.Base ch, Func<TradingXp, double> amount)
        {
            foreach (var x in Trading().xp)
            {
                if (x == null) continue;
                double v = amount(x);
                if (v > 0 && Level(ch, x.skill) <= 50) AddProgress(ch, x.skill, v);
            }
        }

        /// <summary>2026-12-04: experience for a completed task.</summary>
        public static void QuestXp(Character.Base ch) => GiveXp(ch, x => x.perQuest);

        static readonly Dictionary<string, HashSet<string>> modded = new();

        /// <summary>2026-12-04: experience for attaching a part to a weapon in the menu (once per part and character
        /// while the backend runs, so taking a part off and on again gives nothing).</summary>
        public static void ModXp(Character.Base ch, string partId)
        {
            string key = ch.Id ?? "";
            lock (modded)
            {
                if (!modded.TryGetValue(key, out var seen)) modded[key] = seen = new HashSet<string>();
                if (!seen.Add(partId)) return;
            }
            GiveXp(ch, x => x.perModInstall);
        }

        static readonly string[] gearSlots = { "FirstPrimaryWeapon", "SecondPrimaryWeapon", "Holster", "Headwear", "Earpiece", "FaceCover", "Eyewear", "ArmorVest", "TacticalVest", "Backpack" };

        /// <summary>2026-12-04 (Clean Operations: "experience from extracting with all your gear"): a survived raid where every
        /// item that was in a gear slot when the raid started is still in a gear slot of the result.</summary>
        public static void CleanExtract(Character.Base? before, Character.Base after, string? exitStatus)
        {
            if (before?.Inventory?.Items == null || after?.Inventory?.Items == null) return;
            if (exitStatus != "Survived" && exitStatus != "Runner") return;
            string eq = before.Inventory.Equipment;
            var gear = before.Inventory.Items.Where(i => i != null && i.ParentId == eq && Array.IndexOf(gearSlots, i.SlotId) >= 0).Select(i => i.Id).ToList();
            if (gear.Count == 0) return;
            string eq2 = after.Inventory.Equipment;
            var kept = new HashSet<string>(after.Inventory.Items.Where(i => i != null && i.ParentId == eq2).Select(i => i.Id));
            if (gear.All(kept.Contains))
            {
                GiveXp(after, x => x.perCleanExtract);
                Debug.PrintInfo($"clean extraction ({gear.Count} items kept): Clean Operations experience", "SKILLS");
            }
        }

        public static void AddPoints(Character.Base ch, int points)
        {
            var skills = Ensure(ch);
            skills.Points = Math.Max(0, skills.Points + points);
        }

        public static void AddProgress(Character.Base ch, string skillId, double progress)
        {
            var s = Skill(ch, skillId);
            s.Progress = Math.Min(EliteProgress, s.Progress + (long)Math.Round(progress));
            s.MaxAchieved = Math.Max(s.MaxAchieved, s.Progress);
        }

        public class StatusAnswer
        {
            public long points;
            public string preset = "";
            /// <summary>0.6.0: skills no point can be spent on (the client hides their LEVEL UP button).</summary>
            public List<string> noPoints = new();
        }

        // ---- 0.6.0 (2026-12-07, user: "certain skills (mainly faction related ones) should not be upgradable with
        // points"). Files/configs/skill_points.json {"noPoints": [ESkillId names]} (+ mods' copies, arrays appended);
        // without the file the ten faction skills.
        static readonly string[] factionSkills =
        {
            "BearAssaultoperations", "BearAuthority", "BearAksystems", "BearHeavycaliber", "BearRawpower",
            "UsecArsystems", "UsecDeepweaponmodding", "UsecLongrangeoptics", "UsecNegotiations", "UsecTactics"
        };

        class PointsConfig
        {
            public List<string>? noPoints;
        }

        public static HashSet<string> NoPoints()
        {
            try
            {
                string? text = Modding.GameFiles.Text("configs/skill_points.json");
                if (text != null)
                {
                    var config = JsonConvert.DeserializeObject<PointsConfig>(text);
                    if (config?.noPoints != null)
                        return new HashSet<string>(config.noPoints.Where(s => !string.IsNullOrEmpty(s)), StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception e)
            {
                Debug.PrintError("skill points config: " + e.Message, "SKILLS");
            }
            return new HashSet<string>(factionSkills, StringComparer.OrdinalIgnoreCase);
        }

        public static StatusAnswer Status(string aid)
        {
            var ch = CharacterController.GetCharacter(aid);
            if (ch != null && GrantLevelPoints(ch))
                SaveHandler.SaveCharacter(aid, ch);
            return new StatusAnswer { points = ch?.Skills?.Points ?? 0, preset = ch?.Skills?.Preset ?? "", noPoints = NoPoints().ToList() };
        }

        /// <summary>One point for one level of a skill. Null = done, else the error.</summary>
        public static string? Spend(string aid, string skillId)
        {
            var ch = CharacterController.GetCharacter(aid);
            if (ch == null) return "No character.";
            if (!Known(skillId)) return "Unknown skill.";
            if (NoPoints().Contains(skillId)) return "This skill can't be raised with skill points.";
            var skills = Ensure(ch);
            if (skills.Points <= 0) return "No skill points left.";
            var s = Skill(ch, skillId);
            if (s.Progress >= EliteProgress) return "This skill is at elite level.";
            s.Progress = Math.Min(EliteProgress, s.Progress + 100);
            s.MaxAchieved = Math.Max(s.MaxAchieved, s.Progress);
            skills.Points--;
            SaveHandler.SaveCharacter(aid, ch);
            Debug.PrintInfo($"{ch.Info?.Nickname}: spent a point on {skillId} (progress {s.Progress}, {skills.Points} left)", "SKILLS");
            return null;
        }

        /// <summary>Character creation: the chosen preset's starting levels and free points.</summary>
        public static void ApplyPreset(Character.Base ch, string? presetId)
        {
            if (string.IsNullOrEmpty(presetId))
                return;
            var preset = Presets().FirstOrDefault(p => p.id == presetId);
            if (preset == null)
            {
                Debug.PrintWarn($"Unknown skill preset {presetId}", "SKILLS");
                return;
            }
            var skills = Ensure(ch);
            foreach (var pair in preset.skills)
            {
                if (Known(pair.Key) && pair.Value > 0)
                    AddProgress(ch, pair.Key, pair.Value * 100);
            }
            skills.Points += Math.Max(0, preset.points);
            skills.Preset = preset.id;
            Debug.PrintInfo($"skill preset {preset.id} applied", "SKILLS");
        }

        /// <summary>The client's ESkillId names (the ids the profile stores).</summary>
        public enum SkillId
        {
            Endurance, Strength, Vitality, Health, StressResistance, Metabolism, Immunity, Perception, Intellect,
            Attention, Charisma, Memory, Pistol, Revolver, SMG, Assault, Shotgun, Sniper, LMG, HMG, Launcher,
            AttachedLauncher, Throwing, Misc, Melee, DMR, DrawMaster, AimMaster, RecoilControl, TroubleShooting, Sniping,
            CovertMovement, ProneMovement, FirstAid, FieldMedicine, LightVests, HeavyVests, WeaponModding,
            AdvancedModding, NightOps, SilentOps, Lockpicking, Search, WeaponTreatment, Freetrading, Auctions,
            Cleanoperations, Barter, Shadowconnections, Taskperformance, BearAssaultoperations, BearAuthority,
            BearAksystems, BearHeavycaliber, BearRawpower, UsecArsystems, UsecDeepweaponmodding, UsecLongrangeoptics,
            UsecNegotiations, UsecTactics
        }
    }
}
