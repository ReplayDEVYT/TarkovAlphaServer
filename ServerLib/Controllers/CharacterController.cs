using Newtonsoft.Json;
using ServerLib.Handlers;
using ServerLib.Json.Classes;
using ServerLib.Utilities;
using ServerLib.Utilities.Helpers;
using System.Collections.Concurrent;

namespace ServerLib.Controllers
{
    public class CharacterController
    {
        static CharacterController()
        {
            Characters = new();
        }

        /// <summary>
        /// Loaded characters by account id. 0.5.0 (2026-12-01): thread-safe, and characters of accounts idle for more than
        /// 30 minutes are saved and unloaded (UnloadIdle; GetCharacter loads them again). To find a character by profile
        /// id or nickname use FindByProfileId / AidOfProfile / SearchNickname / AidOfNickname, which also know unloaded
        /// ones; to go over every character (leaderboards) use SnapshotAll.
        /// </summary>
        public static ConcurrentDictionary<string, Character.Base> Characters;

        sealed class Summary
        {
            public string ProfileId = "";
            public string Nickname = "";
            public string Side = "";
            public int Level;
        }

        /// <summary>Every character on disk (loaded or not): account id -> profile id + nickname.</summary>
        static readonly ConcurrentDictionary<string, Summary> Index = new();
        static readonly ConcurrentDictionary<string, long> LastAccess = new();

        public static void Init()
        {
            ReloadCharacters();
            Debug.PrintInfo($"Initialization Done! {Characters.Count} character(s)", "CHARACTER");
        }

        /// <summary>Loads every character file that is not loaded yet (the in-memory copy is newer or equal).</summary>
        public static void ReloadCharacters()
        {
            foreach (var dir in Directory.GetDirectories("profiles"))
            {
                string aid = Path.GetFileName(dir);
                if (!Characters.ContainsKey(aid))
                    LoadFromDisk(aid);
            }
        }

        static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        static void Touch(string aid) => LastAccess[aid] = Now;

        static void IndexOf(Character.Base? c)
        {
            if (c?.Aid == null) return;
            Index[c.Aid] = new Summary { ProfileId = c.Id ?? "", Nickname = c.Info?.Nickname ?? "", Side = c.Info?.Side ?? "", Level = c.Info?.Level ?? 0 };
            // 2026-12-03: a stored main character is what other players see (name search, friends, chat)
            if (ProfilesController.TryPublic(c.Aid, out var nick, out var side, out var level))
                Index[c.Aid] = new Summary { ProfileId = c.Id ?? "", Nickname = nick, Side = side, Level = level };
        }

        /// <summary>(2026-12-03) Refreshes the account's public summary (main character changed or switched).</summary>
        public static void Reindex(string aid) => IndexOf(GetCharacter(aid));

        /// <summary>0.5.0 fix (2026-12-01): true when the account has a character (loaded or not). The chat used the
        /// loaded set, so after an idle unload names showed as account ids and dialogues could not be answered.</summary>
        public static bool IsKnown(string? aid) => !string.IsNullOrEmpty(aid) && Index.ContainsKey(aid);

        /// <summary>Nickname, side and level of a character without loading it (the loaded copy when there is one).</summary>
        public static bool TryInfo(string aid, out string nickname, out string side, out int level)
        {
            nickname = ""; side = ""; level = 0;
            if (string.IsNullOrEmpty(aid)) return false;
            // 2026-12-03: other players see the account's main character when it is not the one being played
            if (ProfilesController.TryPublic(aid, out nickname, out side, out level)) return true;
            if (Characters.TryGetValue(aid, out var c) && c?.Info != null)
            {
                nickname = c.Info.Nickname ?? ""; side = c.Info.Side ?? ""; level = c.Info.Level;
                return true;
            }
            if (!Index.TryGetValue(aid, out var s)) return false;
            nickname = s.Nickname; side = s.Side; level = s.Level;
            return true;
        }

        /// <summary>Account ids whose nickname starts with the text (no case), loaded or not, at most <paramref name="max"/>.</summary>
        public static List<string> AidsWithNicknamePrefix(string text, int max)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(text)) return list;
            foreach (var pair in Index)
            {
                string nick = pair.Value.Nickname;
                if (!string.IsNullOrEmpty(nick) && nick.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(pair.Key);
                    if (list.Count >= max) break;
                }
            }
            return list;
        }

        static Character.Base? LoadFromDisk(string aid)
        {
            if (string.IsNullOrEmpty(aid) || aid.IndexOfAny(new[] { '/', '\\', '.', ':' }) >= 0) return null;
            string file = SaveHandler.GetCharacterPath(aid);
            if (!File.Exists(file)) return null;
            try
            {
                var character = Character.Base.FromJson(File.ReadAllText(file));
                if (character == null) return null;
                if (string.IsNullOrEmpty(character.Aid)) character.Aid = aid;
                // 0.5.5: a backpack saved inside itself would crash every game that loads the profile
                if (InventoryHelper.RepairNesting(character) > 0) SaveHandler.SaveCharacter(aid, character);
                var kept = Characters.GetOrAdd(character.Aid, character);
                IndexOf(kept);
                Touch(kept.Aid);
                return kept;
            }
            catch (Exception ex)
            {
                Debug.PrintWarn($"{file} unreadable: {ex.Message}", "CHARACTER");
                return null;
            }
        }

        public static void CreateCharacter(string SessionId, string JSON)
        {
            var createReq = JsonConvert.DeserializeObject<Requests.Create>(JSON);
            if (createReq == null)
            {
                Debug.PrintError($"createReq not found", "CreateCharacter");
                return;
            }

            var account = AccountController.FindAccount(SessionId);
            if (account == null)
            {
                Debug.PrintError($"Account not found", "CreateCharacter");
                return;
            }

            // only the two playable sides; the templates are the server's own files (the client sends side + nickname)
            string side = (createReq.side ?? "").ToLowerInvariant();
            if (side != "usec" && side != "bear")
            {
                Debug.PrintError($"Refused character side '{createReq.side}'", "CreateCharacter");
                return;
            }
            // 0.5.0: the nickname check the client did before (another player's character, or reserved after a wipe)
            if (AccountController.ValidateNickname(new Requests.Nickname { nickname = createReq.nickname }, SessionId) != "OK")
            {
                Debug.PrintError($"Refused character nickname '{createReq.nickname}' (taken or too short)", "CreateCharacter");
                return;
            }
            createReq.side = side == "usec" ? "Usec" : "Bear";
            // copy the template; the database object is shared by every new character of this side
            var template = DatabaseController.DataBase.Characters.CharacterBase[side];
            var character = Character.Base.FromJson(template.ToJson());
            var ID = Utils.CreateNewID();
            var time = TimeHelper.UnixTimeNow_Int();

            character.Id = ID;
            character.Aid = SessionId;
            character.Info.Side = createReq.side;
            character.Info.Nickname = createReq.nickname.Trim();
            character.Info.RegistrationDate = time;
            // 2026-12-03: head and voice chosen on the creation screen (golden parts only for the golden slot being filled);
            // a refused look keeps the template's
            if (!string.IsNullOrEmpty(createReq.headId) || !string.IsNullOrEmpty(createReq.voiceId))
            {
                var look = new Newtonsoft.Json.Linq.JObject();
                if (!string.IsNullOrEmpty(createReq.headId)) look["Head"] = createReq.headId;
                if (!string.IsNullOrEmpty(createReq.voiceId)) look["Voice"] = createReq.voiceId;
                string? lookError = ServerLib.Web.ClientCustomization.ApplyLook(character, look, ProfilesController.PendingGolden(SessionId));
                if (lookError != null) Debug.PrintWarn($"New character look refused: {lookError}", "CreateCharacter");
            }
            // 0.5.0 (2026-12-03): the skill preset chosen on the creation screen
            SkillsController.ApplyPreset(character, createReq.skillPreset);
            // own item ids: the template's are shared by every character made from it (items are found by id in raids)
            InventoryHelper.ReIdItems(character);
            InventoryHelper.RepairGridOverlaps(character, "new character " + ID);

            SaveHandler.Save(SessionId, "Character", SaveHandler.GetCharacterPath(SessionId), Converters.ToJson(character));
            Characters[SessionId] = character;
            IndexOf(character);
            Touch(SessionId);
            if (!string.IsNullOrEmpty(account.LastNickname))
            {
                account.LastNickname = null;
                AccountController.Save(account);
            }
            Debug.PrintInfo($"Character Created with Id {ID}!", "CHARACTER");
            // 0.5.0 (2026-12-02): a new character plays the tutorial raid first
            TutorialController.OnCharacterCreated(SessionId);
            Utilities.ServerEvents.RaiseProfileCreated(SessionId); // 2026-12-06: modding API v2
        }

        public static Character.Base? GetCharacter(string SessionId)
        {
            if (string.IsNullOrEmpty(SessionId)) return null;
            if (Characters.TryGetValue(SessionId, out var character) || (character = LoadFromDisk(SessionId)) != null)
            {
                Touch(SessionId);
                return character;
            }
            Debug.PrintDebug($"Character isnt made for {SessionId}!", "GetCharacter");
            return null;
        }

        /// <summary>The account id of the character with this profile id (loaded or not), or null.</summary>
        public static string? AidOfProfile(string? profileId)
        {
            if (string.IsNullOrEmpty(profileId)) return null;
            foreach (var pair in Index)
                if (pair.Value.ProfileId == profileId) return pair.Key;
            return null;
        }

        /// <summary>The character with this profile id (loaded on demand), or null.</summary>
        public static Character.Base? FindByProfileId(string? profileId)
        {
            string? aid = AidOfProfile(profileId);
            return aid != null ? GetCharacter(aid) : null;
        }

        /// <summary>The account id whose character has this nickname (no case), or null.</summary>
        public static string? AidOfNickname(string? nickname)
        {
            if (string.IsNullOrWhiteSpace(nickname)) return null;
            nickname = nickname.Trim();
            foreach (var pair in Index)
                if (string.Equals(pair.Value.Nickname, nickname, StringComparison.OrdinalIgnoreCase)) return pair.Key;
            return null;
        }

        /// <summary>The nickname of this account's character without loading it, or null.</summary>
        public static string? NicknameOf(string aid) => Index.TryGetValue(aid, out var s) ? s.Nickname : null;

        /// <summary>Every character, loaded ones as they are and unloaded ones read from disk for this call only (not
        /// cached). For leaderboards and other rare walks over all players.</summary>
        public static List<Character.Base> SnapshotAll()
        {
            var list = new List<Character.Base>();
            foreach (var aid in Index.Keys.ToList())
            {
                if (Characters.TryGetValue(aid, out var c)) { list.Add(c); continue; }
                try
                {
                    string file = SaveHandler.GetCharacterPath(aid);
                    if (File.Exists(file))
                    {
                        var read = Character.Base.FromJson(File.ReadAllText(file));
                        if (read != null) list.Add(read);
                    }
                }
                catch (Exception) { }
            }
            return list;
        }

        public static int IndexedCount => Index.Count;

        /// <summary>0.5.0 (profiles, 2026-12-02): the account's character.json read again (another character became the
        /// active one, ProfilesController.Switch).</summary>
        public static Character.Base? Reload(string aid)
        {
            Forget(aid);
            return LoadFromDisk(aid);
        }

        /// <summary>Drops the character from memory and the index (account deleted or wiped; the file is gone already).</summary>
        public static void Forget(string aid)
        {
            Characters.TryRemove(aid, out _);
            Index.TryRemove(aid, out _);
            LastAccess.TryRemove(aid, out _);
        }

        /// <summary>
        /// 0.5.0: saves and unloads characters not used for <paramref name="idleMinutes"/> minutes whose account has no
        /// session used in that time and is not in a match. Returns how many were unloaded.
        /// </summary>
        public static int UnloadIdle(int idleMinutes)
        {
            long limit = Now - idleMinutes * 60L;
            var active = SessionController.ActiveAccounts(idleMinutes * 60L);
            int unloaded = 0;
            foreach (var pair in Characters.ToArray())
            {
                string aid = pair.Key;
                if (active.Contains(aid)) continue;
                if (LastAccess.TryGetValue(aid, out long last) && last >= limit) continue;
                if (!MatchController.GetMatch(aid).IsNew) continue;
                try
                {
                    SaveHandler.SaveCharacter(aid, pair.Value);
                }
                catch (Exception ex)
                {
                    Debug.PrintWarn($"Could not save {aid} before unloading: {ex.Message}", "CHARACTER");
                    continue;
                }
                // removed only if nobody replaced it meanwhile
                if (((ICollection<KeyValuePair<string, Character.Base>>)Characters).Remove(pair))
                {
                    LastAccess.TryRemove(aid, out _);
                    unloaded++;
                }
            }
            return unloaded;
        }

        public static string GetCompleteCharacter(string SessionId)
        {
            List<Character.Base> ouptut = new();
            var character = GetCharacter(SessionId);
            if (character != null)
            {
                Utilities.ServerEvents.RaiseProfileRequested(SessionId); // 2026-12-06: modding API v2
                // quest conditions/rewards on trader standing need an entry per trader (QuestController)
                bool changed = QuestController.EnsureTraderStandings(character);
                // Reconstruction (sorting table): every character has one
                if (InventoryHelper.EnsureSortingTable(character))
                    changed = true;
                // 0.5.0: the transfer stash; items left there (game closed with the window open) go back to their messages
                if (InventoryHelper.EnsureMailTransfer(character))
                    changed = true;
                if (DialogueController.ReturnTransfer(SessionId, character, null) > 0)
                    changed = true;
                // 0.5.0 (2026-12-01): clans: the clan stash root for members (sized by clan level); this load shows
                // the client the stored experience, clan XP shares included
                try
                {
                    if (ClanController.EnsureStash(SessionId, character))
                        changed = true;
                    ClanController.ClearPending(SessionId);
                }
                catch (Exception e) { Debug.PrintError("clan stash: " + e.Message, "CLANS"); }
                // 0.5.0 (2026-12-03): skill points for player levels (2 per 10 levels) not given yet
                if (SkillsController.GrantLevelPoints(character))
                    changed = true;
                if (changed)
                    SaveHandler.SaveCharacter(SessionId, character);
                ouptut.Add(character);
            }
            return JsonConvert.SerializeObject(ouptut, Character.Converter.Settings);
        }

        /// <summary>
        /// Replaces the stored character with the one the client sent (end of raid) and writes it to disk.
        /// Ids are kept from the stored character so a profile cannot be moved to another account.
        /// </summary>
        public static bool ReplaceCharacter(string SessionId, Character.Base incoming)
        {
            var current = GetCharacter(SessionId);
            if (current == null || incoming == null) return false;
            incoming.Id = current.Id;
            incoming.Aid = current.Aid;
            if (incoming.Info != null && current.Info != null)
            {
                incoming.Info.Nickname = current.Info.Nickname;
                incoming.Info.Side = current.Info.Side;
                incoming.Info.RegistrationDate = current.Info.RegistrationDate;
                // clients without the Voice field (shipped game) send none: keep the stored one
                if (string.IsNullOrEmpty(incoming.Info.Voice))
                    incoming.Info.Voice = current.Info.Voice;
            }
            if (incoming.Inventory?.Items != null)
                incoming.Inventory.Items.RemoveAll(i => i == null);
            // Reconstruction (sorting table): the raid copy never changes it; the stored one is kept
            if (!ReferenceEquals(current, incoming))
                InventoryHelper.KeepSortingTable(current, incoming);
            if (!ReferenceEquals(current, incoming))
                InventoryHelper.KeepMailTransfer(current, incoming);
            if (!ReferenceEquals(current, incoming))
                ClanController.KeepStash(current, incoming);
            Characters[SessionId] = incoming;
            IndexOf(incoming);
            Touch(SessionId);
            SaveHandler.SaveCharacter(SessionId, incoming);
            return true;
        }

        /// <summary>Characters with this nickname (no case), loaded on demand.</summary>
        public static List<Character.Base> SearchNickname(string Nickname)
        {
            List<Character.Base> ret = new();
            if (string.IsNullOrWhiteSpace(Nickname)) return ret;
            foreach (var pair in Index.ToArray())
            {
                if (string.Equals(pair.Value.Nickname, Nickname.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    var profile = GetCharacter(pair.Key);
                    if (profile != null) ret.Add(profile);
                }
            }
            return ret;
        }

        public static string ChangeNickname(string json, string SessionId)
        {
            var nick = JsonConvert.DeserializeObject<Requests.Nickname>(json);
            if (nick == null) { return "taken"; }
            string output = AccountController.ValidateNickname(nick, SessionId);

            if (output == "OK")
            {
                var character = GetCharacter(SessionId);
                if (character == null)
                {
                    Debug.PrintWarn($"Character not found, check if {SessionId} is correct", "ChangeNickname");
                    return "taken";
                }

                character.Info.Nickname = nick.nickname.Trim();
                IndexOf(character);
                SaveHandler.SaveCharacter(SessionId, character);
            }
            return output;
        }
    }
}
