using Newtonsoft.Json;
using ServerLib.Controllers;
using ServerLib.Handlers;
using ServerLib.Json.Classes;
using ServerLib.Utilities;
using static ServerLib.Web.ResponseControl;

namespace ServerLib.Responders
{
    public static class GameProfile
    {
        public static string Template(string SessionId)
        {
            return GetBody(JsonConvert.SerializeObject(""));
        }

        public static string Save(string SessionId, string JsonBody)
        {
            var character = CharacterController.GetCharacter(SessionId);
            if (character == null)
            {
                Debug.PrintError("Character not found!", "ProfileStatus");
            }
            try
            {
                // the profile has to go through the Character converters (location/rotation unions)
                var root = Newtonsoft.Json.Linq.JObject.Parse(JsonBody);
                // the game sends {"profile": ..., "status": "Survived"} (Class1030: profile, status)
                var exitStatus = (root["status"] ?? root["exitStatus"])?.ToString();
                var profileToken = root["profile"] ?? root["Profile"];
                var cfg = ConfigController.Configs.Server?.Matchmaking ?? new ServerLib.Json.MatchmakingConfig();
                // a save while the session is in a started match comes from an online raid (the game sends it at the end)
                var (match, notInMatch) = MatchController.GetMatch(SessionId);
                bool online = !notInMatch && match.IsStarted;
                // 2026-12-10: the game server already reported this player dead in this match (Died): stays a death
                if (TakeDied(SessionId, online ? match.MatchId : null) && exitStatus != "Killed")
                {
                    Debug.PrintWarn($"Raid result {exitStatus} after a reported death; saved as Killed", "GameProfile.SAVE");
                    exitStatus = "Killed";
                }
                Utilities.Debug.PrintDebug("User exitStatus: " + exitStatus + (online ? " (online raid)" : ""));
                Utilities.ServerEvents.RaiseRaidEnding(SessionId, exitStatus ?? "", online); // 2026-12-06: modding API v2
                if (online && !cfg.SaveOnlineRaids)
                {
                    Utilities.Debug.PrintInfo("Online raid result not saved (matchmaking.saveOnlineRaids is off)", "GameProfile.SAVE");
                }
                else if (profileToken != null && profileToken.Type == Newtonsoft.Json.Linq.JTokenType.Object)
                {
                    if ((exitStatus == "Killed" || exitStatus == "MissingInAction" || exitStatus == "Left") && cfg.LoseGearOnDeath)
                        LoseGear((Newtonsoft.Json.Linq.JObject)profileToken);
                    var profile = Character.Base.FromJson(profileToken.ToString());
                    // a death comes back alive for the next raid (online and local raids)
                    if (exitStatus == "Killed" || exitStatus == "MissingInAction" || (profile.Health != null && !profile.Health.IsAlive))
                        Revive(profile, "raid result " + exitStatus);
                    // Started / Success / Fail stay the backend's; quests the client reports failed get their penalties
                    QuestController.MergeOnSave(character, profile);
                    // 0.5.0 (2026-12-03): the skill point balance, level grants and preset stay the backend's
                    SkillsController.MergeOnSave(character, profile);
                    // 2026-12-04: Clean Operations experience for coming back with every piece of gear
                    SkillsController.CleanExtract(character, profile, exitStatus);
                    // the client adds the raid's experience (GClass658.imethod_1); the stored level follows it, and
                    // loyalty levels follow the new player level
                    if (profile.Info != null)
                    {
                        int before = character?.Info?.Experience ?? profile.Info.Experience;
                        // 0.5.0 (2026-12-01) clans: XP shares added on the server since the client last loaded the
                        // profile are not in what the client sends; they are added back here
                        int pending = ClanController.PendingXp(SessionId);
                        int clientBase = before - pending;
                        if (pending > 0 && profile.Info.Experience >= clientBase)
                            profile.Info.Experience += pending;
                        // a raid never takes experience; a NaN multiplier on the client arrives as int.MinValue
                        if (profile.Info.Experience < before || profile.Info.Experience < 0)
                        {
                            Debug.PrintWarn($"Raid result sent experience {profile.Info.Experience}; kept {Math.Max(0, before)}", "GameProfile.SAVE");
                            profile.Info.Experience = Math.Max(0, before);
                        }
                        // 2026-12-03: a special character's experience perk (golden slot) on what the raid gave
                        double expFactor = ProfilesController.ExperienceFactor(character);
                        if (expFactor > 1 && profile.Info.Experience > before)
                        {
                            int bonus = (int)Math.Round((profile.Info.Experience - before) * (expFactor - 1));
                            profile.Info.Experience += bonus;
                            Debug.PrintInfo($"experience perk +{bonus}", "GameProfile.SAVE");
                        }
                        profile.Info.Level = QuestController.LevelFor(profile.Info.Experience);
                        SkillsController.GrantLevelPoints(profile); // 0.5.0: 2 skill points per 10 levels
                        Debug.PrintInfo($"Raid result ({exitStatus}): experience {before} -> {profile.Info.Experience}, level {profile.Info.Level}" + (pending > 0 ? $" (clan share {pending} kept)" : ""), "GameProfile.SAVE");
                        int gained = profile.Info.Experience - before;
                        if (gained > 0)
                        {
                            try { ClanController.OnRaidExperience(SessionId, gained); }
                            catch (Exception e) { Debug.PrintError("clan XP: " + e.Message, "CLANS"); }
                        }
                    }
                    QuestController.EnsureTraderStandings(profile);
                    TraderProgress.UpdateAll(profile);
                    InventoryHelper.RepairItemIds(profile, "raid result " + exitStatus);
                    InventoryHelper.RepairGridOverlaps(profile, "raid result " + exitStatus);
                    if (!CharacterController.ReplaceCharacter(SessionId, profile))
                        Debug.PrintError("Profile could not be saved", "GameProfile.SAVE");
                    else
                        Utilities.ServerEvents.RaiseRaidEnded(SessionId, exitStatus ?? "", online); // 2026-12-06: modding API v2
                }
            }
            catch (Exception ex)
            {
                Debug.PrintError(ex.ToString(), "GameProfile.SAVE");
            }
            // the raid is over for this player even when the save failed (a failed save used to leave the player in
            // the match, so the menu offered to rejoin the raid he had died in)
            try { MatchController.Exit(SessionId); }
            catch (Exception ex) { Debug.PrintError(ex.ToString(), "GameProfile.SAVE"); }

            return GetBody("null");
        }
        /// <summary>session id -> the match the game server reported the death in</summary>
        static readonly Dictionary<string, string> diedInRaid = new Dictionary<string, string>();

        /// <summary>Clears the mark; true when it was for this match (a mark from an older match never counts).</summary>
        static bool TakeDied(string sessionId, string? matchId)
        {
            lock (diedInRaid)
            {
                if (!diedInRaid.TryGetValue(sessionId, out var died)) return false;
                diedInRaid.Remove(sessionId);
                return matchId != null && died == matchId;
            }
        }

        /// <summary>
        /// 2026-12-10: a game server reports a player's death the moment it happens (/server/match/died). The stored
        /// profile loses its gear right away, so quitting the game on the death screen (before the client's own raid
        /// result arrives) keeps nothing. The client's later save still brings the raid's experience and statistics;
        /// it is forced to a death. Returns false when nothing was changed.
        /// </summary>
        public static bool Died(string sessionId, string matchId)
        {
            var cfg = ConfigController.Configs.Server?.Matchmaking ?? new ServerLib.Json.MatchmakingConfig();
            if (!cfg.SaveOnlineRaids || !cfg.LoseGearOnDeath) return false;
            var character = CharacterController.GetCharacter(sessionId);
            if (character == null) return false;
            try
            {
                var token = Newtonsoft.Json.Linq.JObject.Parse(JsonConvert.SerializeObject(character, Character.Converter.Settings));
                LoseGear(token);
                var profile = Character.Base.FromJson(token.ToString());
                Revive(profile, "died in an online raid");
                if (!CharacterController.ReplaceCharacter(sessionId, profile))
                {
                    Debug.PrintError("Death could not be saved", "GameProfile.DIED");
                    return false;
                }
                lock (diedInRaid) diedInRaid[sessionId] = matchId;
                Debug.PrintInfo($"Profile {character.Id} died in raid: gear removed", "GameProfile.DIED");
                return true;
            }
            catch (Exception ex)
            {
                Debug.PrintError(ex.ToString(), "GameProfile.DIED");
                return false;
            }
        }

        /// <summary>
        /// Death: everything under the equipment is lost except the secure container (with its contents), the
        /// pockets item itself (its contents are lost) and the scabbard; body-part health is restored to its maximum.
        /// </summary>
        static void LoseGear(Newtonsoft.Json.Linq.JObject profile)
        {
            var inventory = profile["Inventory"] as Newtonsoft.Json.Linq.JObject;
            var items = inventory?["items"] as Newtonsoft.Json.Linq.JArray;
            string? equipment = inventory?["equipment"]?.ToString();
            if (items == null || string.IsNullOrEmpty(equipment)) return;
            var keepSlots = new HashSet<string> { "SecuredContainer", "Scabbard" };
            var byId = new Dictionary<string, Newtonsoft.Json.Linq.JToken>();
            foreach (var item in items) { var id = item["_id"]?.ToString(); if (id != null) byId[id] = item; }
            var remove = new HashSet<string>();
            foreach (var item in items)
            {
                // walk up to the equipment; the slot the chain enters the equipment through decides
                string? id = item["_id"]?.ToString();
                var node = item;
                string? lastSlot = null;
                bool underEquipment = false, isPocketsItem = false;
                for (int depth = 0; node != null && depth < 64; depth++)
                {
                    string? parent = node["parentId"]?.ToString();
                    if (parent == equipment)
                    {
                        underEquipment = true;
                        lastSlot = node["slotId"]?.ToString();
                        isPocketsItem = node == item && lastSlot == "Pockets";
                        break;
                    }
                    node = parent != null && byId.TryGetValue(parent, out var p) ? p : null;
                }
                if (id == null || !underEquipment || isPocketsItem || (lastSlot != null && keepSlots.Contains(lastSlot))) continue;
                remove.Add(id);
            }
            for (int i = items.Count - 1; i >= 0; i--)
                if (remove.Contains(items[i]["_id"]?.ToString() ?? "")) items.RemoveAt(i);
            if (profile["Health"]?["BodyPartsHealth"] is Newtonsoft.Json.Linq.JObject parts)
                foreach (var part in parts.Properties())
                    if (part.Value["CurrAndMaxValue"] is Newtonsoft.Json.Linq.JObject h && h["MaxValue"] != null) h["CurrentValue"] = h["MaxValue"];
            Utilities.Debug.PrintInfo($"Raid lost: {remove.Count} items lost, health restored", "GameProfile.SAVE");
        }

        public static string ProfileStatus(string SessionId, MatchController.ClientEndpoint? endpoint = null)
        {
            var character = CharacterController.GetCharacter(SessionId);
            if (character == null)
            {
                Debug.PrintError("Character not found!", "ProfileStatus");
                return GetBody("[]");
            }

            Other.ProfileStatus[] response = { MatchController.StatusFor(SessionId, character.Id, endpoint) };
            return GetBody(JsonConvert.SerializeObject(response));
        }

        public static string ProfileNicknameValidate(string Uncompressed)
        {
            var nickname = AccountController.ValidateNickname(JsonConvert.DeserializeObject<Json.Classes.Requests.Nickname>(Uncompressed));
            var resp = GetBody("{status: \"ok\"}");
            if (nickname == "taken")
            {
                resp = GetBody("null", 255, "The nickname is already in use");
            }

            if (nickname == "tooshort")
            {
                resp = GetBody("null", 256, "The nickname is too short");
            }
            return resp;
        }

        public static string ProfileList(string SessionId)
        {
            // profiles stored dead are healed here (the client spawns a dead profile as a dead player: no movement,
            // empty hands, no frames to the game server)
            var stored = CharacterController.GetCharacter(SessionId);
            bool repaired = false;
            if (stored?.Health != null && !stored.Health.IsAlive)
            {
                Revive(stored, "stored profile was dead");
                repaired = true;
            }
            // duplicated or template-shared item ids (raid desync, "same key already exists" on load), then overlapping
            // items (the usec/bear templates have two; the game refuses them on every load)
            if (stored != null && InventoryHelper.RepairItemIds(stored, "profile " + stored.Id))
                repaired = true;
            if (stored != null && InventoryHelper.RepairGridOverlaps(stored, "profile " + stored.Id) > 0)
                repaired = true;
            // a NaN experience from the client was stored as int.MinValue (see Save)
            if (stored?.Info != null && stored.Info.Experience < 0)
            {
                Debug.PrintWarn($"profile {stored.Id}: experience {stored.Info.Experience} reset to 0", "GameProfile.LIST");
                stored.Info.Experience = 0;
                stored.Info.Level = QuestController.LevelFor(0);
                repaired = true;
            }
            // 2026-12-03: special characters' perks (stash rows, energy / hydration maximum; ProfilesController)
            if (stored != null && ProfilesController.Sync(SessionId, stored))
                repaired = true;
            if (repaired && !CharacterController.ReplaceCharacter(SessionId, stored!))
                Debug.PrintError("Repaired profile could not be saved", "GameProfile.LIST");
            return GetBody(CharacterController.GetCompleteCharacter(SessionId));
        }

        /// <summary>
        /// Back alive after a death: IsAlive, no destroyed parts, no effects (bleeding, fractures, ...), every body part at
        /// its maximum. The game sends the dead state in the raid result (Health.IsAlive false, DestroyedParts) and
        /// nothing ever cleared it, so the next raid started with a dead player.
        /// </summary>
        public static void Revive(Character.Base profile, string reason)
        {
            var health = profile.Health;
            if (health == null) return;
            health.IsAlive = true;
            health.DestroyedParts = new object[0];
            health.EffectInfoList = new object[0];
            var parts = health.BodyPartsHealth;
            if (parts != null)
            {
                foreach (var part in new[] { parts.Head, parts.Chest, parts.Stomach, parts.LeftArm, parts.RightArm, parts.LeftLeg, parts.RightLeg })
                {
                    if (part?.CurrAndMaxValue != null)
                        part.CurrAndMaxValue.CurrentValue = part.CurrAndMaxValue.MaxValue;
                }
            }
            Debug.PrintInfo($"Profile {profile.Id} revived ({reason})", "GameProfile");
        }

        public static string ProfileSelect(string SessionId, string? hostHeader = null, string? token = null)
        {
            // 2026-12-02: the channel is the login token when the client has one (the poll resolves it without the
            // account-id checks, which refused polls -> the client asked for new links every frame)
            string channel = string.IsNullOrEmpty(token) || SessionController.Resolve(token) != SessionId ? SessionId : token!;
            // Reconstruction fix: the game long-polls http://<server>/push/notifier/get/..., and "server" was server.json's
            // ip:port (127.0.0.1 or 0.0.0.0 for anyone on another PC). The address the game used to reach us works for it.
            string notifierServer = !string.IsNullOrWhiteSpace(hostHeader) && !hostHeader.Contains('/') ? hostHeader.Trim() : ServerLibClass.ip_port;
            SelectProfileResponse response = new()
            {
                status = "ok",
                notifier = new()
                {
                    { "server", notifierServer },
                    { "channel_id", channel }
                }
            };
            return GetBody(JsonConvert.SerializeObject(response));
        }

        public static string ProfileCreate(string SessionId, string Uncompressed)
        {
            CharacterController.CreateCharacter(SessionId, Uncompressed);
            return GetBody(CharacterController.GetCharacter(SessionId).ToJson());
        }
    }
}
