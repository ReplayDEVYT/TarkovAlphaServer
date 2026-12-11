using Newtonsoft.Json;
using ServerLib.Handlers;
using ServerLib.Json.Classes;
using ServerLib.Utilities;
using ServerLib.Utilities.Helpers;

namespace ServerLib.Controllers
{
    /// <summary>
    /// 0.5.0 (2026-12-02): the tutorial raid new characters play first (client EFT.Reconstruction.Tutorial.TutorialRecon;
    /// location "tutorial", Id factory4_tutorial, in Files/static/locations.json; it is not in the map list).
    ///
    /// State per account in profiles/&lt;aid&gt;/tutorial.json: "pending" (set when a character is created), "done" (the
    /// player extracted from the tutorial). No file = done (characters made before the tutorial existed).
    /// Start gives the tutorial kit once per character (equipment slots TacticalVest, ArmorVest, Holster and Backpack
    /// emptied into the stash first): BlackRock rig with a spare loaded MP-443 magazine and 36 rounds of 9x19, SVS
    /// armour, MP-443 (loaded, a round chambered) and the MBSS backpack. A second start (the game closed during the
    /// tutorial) gives nothing again. Unfinished tutorials start again at the next login (the client asks the status).
    /// </summary>
    public static class TutorialController
    {
        public const string LocationId = "factory4_tutorial";

        const string Rig = "5648a69d4bdc2ded0b8b457b";      // BlackRock chest rig
        const string Armor = "5648a7494bdc2d9d488b4583";    // SVS personal armour
        const string Pistol = "576a581d2459771e7b1bc4f1";   // MP-443 "Grach" 9x19
        const string PistolGrip = "576a63cd2459771e796e0e11";
        const string Magazine = "576a5ed62459771e9c2096cb"; // MP-443 18-round magazine
        const string Ammo = "56d59d3ad2720bdb418b4577";     // 9x19 Pst gzh
        const string Backpack = "544a5cde4bdc2d39388b456b"; // Flyye MBSS

        static readonly string[] KitSlots = { "TacticalVest", "ArmorVest", "Holster", "Backpack" };

        static readonly object Gate = new();

        public class State
        {
            public string state = "pending";

            /// <summary>The character the kit was given to (a new character after a wipe gets it again).</summary>
            public string? kitCharacter;

            public long created;

            public long finished;

            /// <summary>(2026-12-03) Marked done without playing (Skip).</summary>
            public bool skipped;
        }

        public class StatusDto
        {
            public bool pending;

            public bool done;

            public string location = LocationId;

            /// <summary>(2026-12-03, user: "an option to skip the tutorial, but ONLY on accounts that have already gone
            /// through it") the tutorial is pending and another character of this account finished it.</summary>
            public bool canSkip;
        }

        /// <summary>A character of this account (deleted ones included: their state files stay) finished the tutorial by
        /// extracting from it (skips do not count).</summary>
        /// <summary>(2026-12-03) A new character of this account may skip the tutorial (shown on the creation screen).</summary>
        public static bool CanSkipNew(string aid)
        {
            if (ConfigController.Configs.Server?.Tutorial != null && !ConfigController.Configs.Server.Tutorial.Enabled) return false;
            lock (Gate) return AccountFinished(aid);
        }

        static bool AccountFinished(string aid)
        {
            string dir = System.IO.Path.Combine("profiles", aid);
            if (!System.IO.Directory.Exists(dir)) return false;
            foreach (var file in System.IO.Directory.GetFiles(dir, "tutorial*.json"))
            {
                try
                {
                    var s = JsonConvert.DeserializeObject<State>(System.IO.File.ReadAllText(file));
                    if (s != null && s.state == "done" && s.finished > 0 && !s.skipped) return true;
                }
                catch (Exception) { }
            }
            return false;
        }

        /// <summary>Marks the active character's pending tutorial done without playing it; refused unless the account
        /// already went through it. The character keeps the gear it has (no tutorial kit).</summary>
        public static string? Skip(string aid)
        {
            lock (Gate)
            {
                var state = Load(aid);
                if (state == null || state.state == "done") return null;
                if (!AccountFinished(aid)) return "Finish the tutorial once on this account before skipping it.";
                state.state = "done";
                state.skipped = true;
                Save(aid, state);
                Debug.PrintInfo($"{aid}: tutorial skipped", "TUTORIAL");
                return null;
            }
        }

        // 0.5.0 (profiles, 2026-12-02): one state per character (profiles/<aid>/tutorial_<profileId>.json); the account's
        // old tutorial.json belonged to its one character and moves to it (MigrateLegacy)
        static string LegacyPath(string aid) => System.IO.Path.Combine("profiles", aid, "tutorial.json");

        static string PathOf(string aid, string profileId) => System.IO.Path.Combine("profiles", aid, "tutorial_" + profileId + ".json");

        static string? ActiveId(string aid) => CharacterController.GetCharacter(aid)?.Id;

        /// <summary>The account's pre-profiles tutorial.json given to its active character (ProfilesController calls this
        /// before storing the active character, so the state cannot pass to the next one).</summary>
        public static void MigrateLegacy(string aid)
        {
            lock (Gate)
            {
                string legacy = LegacyPath(aid);
                string? id = ActiveId(aid);
                if (id == null || !System.IO.File.Exists(legacy)) return;
                string path = PathOf(aid, id);
                if (System.IO.File.Exists(path)) System.IO.File.Delete(legacy);
                else System.IO.File.Move(legacy, path);
            }
        }

        static State? Load(string aid)
        {
            MigrateLegacy(aid);
            string? id = ActiveId(aid);
            return id == null ? null : LoadFor(aid, id);
        }

        static State? LoadFor(string aid, string profileId)
        {
            string path = PathOf(aid, profileId);
            if (!System.IO.File.Exists(path)) return null;
            try { return JsonConvert.DeserializeObject<State>(System.IO.File.ReadAllText(path)); }
            catch (Exception e) { Debug.PrintError($"tutorial state of {aid}/{profileId}: {e.Message}", "TUTORIAL"); return null; }
        }

        static void Save(string aid, State state)
        {
            string? id = ActiveId(aid);
            if (id == null) return;
            System.IO.File.WriteAllText(PathOf(aid, id), JsonConvert.SerializeObject(state, Formatting.Indented));
        }

        /// <summary>The character's tutorial is still to be played (character list).</summary>
        public static bool IsPending(string aid, string? profileId)
        {
            if (string.IsNullOrEmpty(profileId)) return false;
            lock (Gate)
            {
                if (profileId == ActiveId(aid)) MigrateLegacy(aid);
                var state = LoadFor(aid, profileId);
                return state != null && state.state != "done";
            }
        }

        /// <summary>CharacterController.CreateCharacter: a new character plays the tutorial.</summary>
        public static void OnCharacterCreated(string aid)
        {
            lock (Gate)
            {
                if (ConfigController.Configs.Server?.Tutorial != null && !ConfigController.Configs.Server.Tutorial.Enabled) return;
                Save(aid, new State { state = "pending", created = TimeHelper.UnixTimeNow_Int() });
                Debug.PrintInfo($"{aid}: tutorial pending", "TUTORIAL");
            }
        }

        public static StatusDto Status(string aid)
        {
            lock (Gate)
            {
                var state = Load(aid);
                bool pending = state != null && state.state != "done";
                return new StatusDto { pending = pending, done = !pending, canSkip = pending && AccountFinished(aid) };
            }
        }

        /// <summary>The kit, once per character; nothing for finished tutorials (replays use the player's own gear).</summary>
        public static string? Start(string aid)
        {
            lock (Gate)
            {
                var state = Load(aid);
                if (state == null || state.state == "done") return null;
                var ch = CharacterController.GetCharacter(aid);
                if (ch?.Inventory?.Items == null) return "No character.";
                if (state.kitCharacter == ch.Id) return null;
                string equipment = ch.Inventory.Equipment;
                int moved = 0;
                foreach (string slot in KitSlots)
                {
                    foreach (var it in ch.Inventory.Items.Where(i => i != null && i.ParentId == equipment && i.SlotId == slot).ToList())
                    {
                        it.Location = null;
                        var (w, h) = InventoryHelper.BaseSize(it.Tpl);
                        var spot = InventoryHelper.FindFreeStashSpot(ch, w, h);
                        if (spot == null)
                        {
                            Debug.PrintWarn($"{aid}: no stash room for {it.Tpl} from {slot}; tutorial kit not given", "TUTORIAL");
                            return "Your stash has no room for the gear you wear.";
                        }
                        it.ParentId = ch.Inventory.Stash;
                        it.SlotId = "hideout";
                        it.Location = spot;
                        moved++;
                    }
                }
                var kit = new List<Character.Item>();
                // rig: a spare loaded magazine (grid "3", 1x1) and 36 rounds (grid "4", 1x1)
                string rig = Add(kit, Rig, equipment, "TacticalVest", null, null);
                string spare = Add(kit, Magazine, rig, "3", Grid(0, 0), null);
                Add(kit, Ammo, spare, "cartridges", 0, 18);
                Add(kit, Ammo, rig, "4", Grid(0, 0), 36);
                Add(kit, Armor, equipment, "ArmorVest", null, null);
                // pistol: grip, loaded magazine, a round in the chamber
                string pistol = Add(kit, Pistol, equipment, "Holster", null, null);
                Add(kit, PistolGrip, pistol, "mod_pistol_grip", null, null);
                string mag = Add(kit, Magazine, pistol, "mod_magazine", null, null);
                Add(kit, Ammo, mag, "cartridges", 0, 18);
                Add(kit, Ammo, pistol, "patron_in_weapon", null, null);
                Add(kit, Backpack, equipment, "Backpack", null, null);
                ch.Inventory.Items.AddRange(kit);
                SaveHandler.SaveCharacter(aid, ch);
                state.kitCharacter = ch.Id;
                Save(aid, state);
                Debug.PrintInfo($"{aid}: tutorial kit given ({kit.Count} items; {moved} worn item(s) moved to the stash)", "TUTORIAL");
                return null;
            }
        }

        public static void Done(string aid)
        {
            lock (Gate)
            {
                var state = Load(aid);
                if (state == null || state.state == "done") return;
                state.state = "done";
                state.finished = TimeHelper.UnixTimeNow_Int();
                Save(aid, state);
                Debug.PrintInfo($"{aid}: tutorial done", "TUTORIAL");
            }
        }

        /// <summary>
        /// End of a (first, not replayed) tutorial raid: only the items are kept. Experience, level, kills and other
        /// statistics, skills, health, quest counters stay as stored. Nothing at all is saved unless the player
        /// extracted ("Survived"): an unfinished tutorial starts again with the kit as it was given.
        /// </summary>
        public static void SaveItems(string aid, string body)
        {
            try
            {
                var root = Newtonsoft.Json.Linq.JObject.Parse(body);
                string? status = (root["status"] ?? root["exitStatus"])?.ToString();
                var profileToken = root["profile"] ?? root["Profile"];
                if (status != "Survived" || profileToken == null || profileToken.Type != Newtonsoft.Json.Linq.JTokenType.Object)
                {
                    Debug.PrintInfo($"{aid}: tutorial raid ended ({status}); nothing saved", "TUTORIAL");
                    return;
                }
                var current = CharacterController.GetCharacter(aid);
                var incoming = Character.Base.FromJson(profileToken.ToString());
                if (current == null || incoming?.Inventory?.Items == null)
                {
                    Debug.PrintError($"{aid}: tutorial save without a character or inventory", "TUTORIAL");
                    return;
                }
                // a copy of the stored character with the raid's inventory (ReplaceCharacter keeps ids, sorting table...)
                var saved = Character.Base.FromJson(current.ToJson());
                saved.Inventory = incoming.Inventory;
                InventoryHelper.RepairItemIds(saved, "tutorial result");
                InventoryHelper.RepairGridOverlaps(saved, "tutorial result");
                if (!CharacterController.ReplaceCharacter(aid, saved))
                    Debug.PrintError($"{aid}: tutorial result could not be saved", "TUTORIAL");
                else
                    Debug.PrintInfo($"{aid}: tutorial result saved (items only, {saved.Inventory.Items.Count} items)", "TUTORIAL");
            }
            catch (Exception e)
            {
                Debug.PrintError($"{aid}: tutorial save: {e}", "TUTORIAL");
            }
        }

        static Character.LocationClass Grid(long x, long y) => new Character.LocationClass { X = x, Y = y, R = Character.REnum.Horizontal };

        static string Add(List<Character.Item> list, string tpl, string parent, string slot, Character.LocationUnion? location, int? count)
        {
            var item = new Character.Item
            {
                Id = InventoryHelper.NewId(),
                Tpl = tpl,
                ParentId = parent,
                SlotId = slot,
                Location = location,
                Upd = count.HasValue ? new Character.Upd { StackObjectsCount = count.Value } : null
            };
            list.Add(item);
            return item.Id;
        }
    }
}
