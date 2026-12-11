using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Json.Classes;
using ServerLib.Json.Enums;
using ServerLib.Utilities;

namespace ServerLib.Controllers
{
    /// <summary>
    /// 0.5.0 (2026-12-01): chat (ported from EFT 0.8's dialogues, client EFT.UI.Chat + EFT.Reconstruction.ChatClient).
    ///
    /// Dialogues (ids):
    ///   - private with a player: the other player's account id (each side keeps its own copy, same message ids);
    ///   - from a trader: the trader id (quest reward mail); from the SYSTEM bot: "system";
    ///   - group chats: "g" + ObjectId (shared, chat/groups.json; owner invites/kicks/renames, members leave);
    ///   - rooms: "global" (every player of this backend) and "staff" (rank Moderator and up), chat/rooms.json.
    /// Storage: profiles/&lt;aid&gt;/dialogues.json per account (private dialogues, read marks, pins, friends, requests,
    /// ignore list); chat/groups.json, chat/rooms.json (last N messages), chat/mutes.json. One lock for everything;
    /// files are written when changed (rooms at most every few seconds).
    ///
    /// Messages: type = 0.8 EMessageType (1 user, 2 trader, 6 group, 7 system, 9 global, 12 quest success,
    /// 13 with items); "image" = an icon spec (/icon): "trader:&lt;id&gt;", "item:&lt;tpl&gt;", "quest:&lt;id&gt;", "rank:&lt;n&gt;";
    /// replyTo = quoted preview of another message; items = attachments (item trees, root parentId = message id),
    /// collected with the items/moving action "MailReceive". Unread = messages after the read mark not sent by the reader.
    /// Commands ("/help"...) are answered by the SYSTEM bot (member category 16) with results rolled here.
    /// Moderation (rank Moderator+, logs/chat-moderation.log): delete messages in rooms/groups, /clear, /mute, /unmute,
    /// /slowmode, reports (posted to the staff room with the reported text, private ones included).
    /// Push: NotifierController.SendChat (chat_message, chat_mention, chat_friend, chat_attachment, chat_notice) to
    /// clients that said hello (/client/chat/hello with their notifier channel); older clients never get them.
    /// </summary>
    public static class DialogueController
    {
        public const string SystemId = "system";
        public const string GlobalId = "global";
        public const string StaffId = "staff";

        // 0.8 EMessageType
        public const int TypeUser = 1, TypeTrader = 2, TypeGroup = 6, TypeSystem = 7, TypeGlobal = 9, TypeQuestSuccess = 12, TypeWithItems = 13;

        // 0.8 EMemberCategory
        public const int CategoryTrader = 4, CategoryGroup = 8, CategorySystem = 16;

        // ------------------------------------------------------------------------------------------ stored data

        public class ChatReply
        {
            public string _id = "";
            public string uid = "";
            public string name = "";
            public string text = "";
        }

        public class ChatItemInfo
        {
            public string tpl = "";
            public int count = 1;
        }

        /// <summary>2026-12-01: a shared map code ("map", data "EFTMAP1:...") or note ("note", data = its text) in a message;
        /// readers save it with the message's SAVE button (client ChatClient.smethod_SaveShare).</summary>
        public class ChatShare
        {
            public string kind = "";
            public string title = "";
            public string data = "";
        }

        const int ShareMapMax = 16000, ShareNoteMax = 1024, ShareTitleMax = 80;

        /// <summary>Null when the share is fine (title / data trimmed), else why it is refused.</summary>
        static string? CheckShare(ChatShare share)
        {
            share.kind = (share.kind ?? "").Trim().ToLowerInvariant();
            share.title = (share.title ?? "").Replace("\r", "").Replace("\n", " ").Trim();
            if (share.title.Length > ShareTitleMax) share.title = share.title.Substring(0, ShareTitleMax);
            share.data ??= "";
            if (share.kind == "map")
            {
                if (!share.data.StartsWith("EFTMAP1:")) return "This is not a map code.";
                if (share.data.Length > ShareMapMax) return "This map has too many markers to share.";
                if (share.data.Any(c => char.IsWhiteSpace(c))) return "This is not a map code.";
                if (share.title.Length == 0) share.title = "Map";
                return null;
            }
            if (share.kind == "note")
            {
                if (share.data.Trim().Length == 0) return "The note is empty.";
                if (share.data.Length > ShareNoteMax) return $"Notes are at most {ShareNoteMax} characters.";
                if (share.title.Length == 0) share.title = "Note";
                return null;
            }
            return "Unknown attachment.";
        }

        public class ChatMessage
        {
            public string _id = "";
            public long seq;
            public string uid = "";
            public int type = TypeUser;
            public long dt;
            public string text = "";
            public ChatReply? replyTo;
            /// <summary>Attachment item trees (receiver's copy only).</summary>
            public List<Character.Item>? items;
            /// <summary>What the attachments are (roots), for display; the sender's copy has only this.</summary>
            public List<ChatItemInfo>? itemsInfo;
            public bool collected;
            /// <summary>2026-12-01: group chats: who took the attachments (the first member to receive them).</summary>
            public string? collectedBy;
            /// <summary>2026-12-01: a shared map code or note.</summary>
            public ChatShare? share;
            public string? image;
            public bool removed;
            public string? removedBy;
            public List<string>? mentions;
            public bool me;
            /// <summary>Shown to this account only (command answers like /help).</summary>
            public string? onlyFor;
            public string? questId;
        }

        public class DialogueState
        {
            public string _id = "";
            public int type = TypeUser;
            public bool pinned;
            public long readSeq;
            public long seq;
            public long rev;
            public bool hidden;
            public List<ChatMessage> messages = new();
        }

        public class FriendRequest
        {
            public string uid = "";
            public long dt;
        }

        public class UserChat
        {
            public Dictionary<string, DialogueState> dialogues = new();
            public List<string> friends = new();
            public List<FriendRequest> requestsIn = new();
            public List<FriendRequest> requestsOut = new();
            public List<string> ignore = new();
            /// <summary>Unread mentions: dialogue id -> message ids.</summary>
            public Dictionary<string, List<string>> mentions = new();
            public long lastItemSend;
            /// <summary>0.5.0: received items waiting in the transfer stash: root item id -> where they came from.</summary>
            public Dictionary<string, TransferRef> transfer = new();
        }

        public class TransferRef
        {
            public string dialogId = "";
            public string msgId = "";
        }

        public class GroupChat
        {
            public string _id = "";
            public string name = "";
            public string owner = "";
            public List<string> members = new();
            public long seq;
            public long rev;
            public List<ChatMessage> messages = new();
            /// <summary>2026-12-01: a clan's chat (ClanController): members follow the clan; the chat's own member
            /// commands (add, remove, rename, leave) are refused.</summary>
            public bool clan;
        }

        /// <summary>2026-12-01: creates or updates a clan's chat (a managed group chat). Returns its id. Called by
        /// ClanController (which holds its own lock; this takes the chat's).</summary>
        public static string ClanChat(string? chatId, string name, string owner, List<string> members)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (string.IsNullOrEmpty(chatId) || !shared.groups.TryGetValue(chatId!, out var g))
                {
                    g = new GroupChat { _id = "g" + NewId(), clan = true };
                    shared.groups[g._id] = g;
                }
                g.clan = true;
                g.name = name.Length > 40 ? name.Substring(0, 40) : name;
                g.owner = owner;
                var added = members.Where(m => !g.members.Contains(m)).ToList();
                var gone = g.members.Where(m => !members.Contains(m)).ToList();
                g.members = members.ToList();
                g.rev++;
                SaveShared("groups");
                foreach (var m in gone)
                {
                    if (User(m).dialogues.Remove(g._id)) SaveUser(m);
                }
                foreach (var m in added)
                {
                    State(m, g._id, TypeGroup);
                    SaveUser(m);
                }
                return g._id;
            }
        }

        /// <summary>2026-12-01: a disbanded clan's chat is removed.</summary>
        public static void ClanChatRemove(string? chatId)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (string.IsNullOrEmpty(chatId) || !shared.groups.TryGetValue(chatId!, out var g)) return;
                shared.groups.Remove(chatId!);
                SaveShared("groups");
                foreach (var m in g.members)
                    if (User(m).dialogues.Remove(chatId!)) SaveUser(m);
            }
        }

        static bool IsClanChat(string groupId) => shared.groups.TryGetValue(groupId, out var g) && g.clan;

        public class Room
        {
            public long seq;
            public long rev;
            public List<ChatMessage> messages = new();
        }

        public class Mute
        {
            public long until;
            public string reason = "";
            public string by = "";
        }

        class Shared
        {
            public Dictionary<string, GroupChat> groups = new();
            public Dictionary<string, Room> rooms = new();
            public Dictionary<string, Mute> mutes = new();
            public int slowmode = -1;
        }

        // ------------------------------------------------------------------------------------------ state

        static readonly object Gate = new();
        static readonly Dictionary<string, UserChat> Users = new();
        static Shared shared = new();
        static bool loaded;
        static bool roomsDirty;
        static Timer? flushTimer;
        static readonly Dictionary<string, DateTime> LastSend = new();
        static readonly Dictionary<string, DateTime> LastRoomSend = new();
        static readonly Random Rng = new();

        static ServerLib.Json.ServerConfig.Base.ChatConfig Cfg => ConfigController.Configs.Server?.Chat ?? new();

        static JsonSerializerSettings FileSettings => Character.Converter.Settings;

        /// <summary>Subscribes to staff notices when the assembly loads (no file access here).</summary>
        [ModuleInitializer]
        internal static void Subscribe()
        {
            ServerEvents.StaffNotice += text =>
            {
                try { PostSystem(StaffId, text); }
                catch (Exception e) { Debug.PrintWarn("staff notice not posted: " + e.Message, "CHAT"); }
            };
        }

        /// <summary>Loads the shared chat files (called on first use; may also be called at start).</summary>
        public static void Init()
        {
            lock (Gate) EnsureLoaded();
        }

        static void EnsureLoaded()
        {
            if (loaded) return;
            loaded = true;
            try
            {
                Directory.CreateDirectory("chat");
                if (File.Exists("chat/groups.json"))
                    shared.groups = JsonConvert.DeserializeObject<Dictionary<string, GroupChat>>(File.ReadAllText("chat/groups.json"), FileSettings) ?? new();
                if (File.Exists("chat/rooms.json"))
                    shared.rooms = JsonConvert.DeserializeObject<Dictionary<string, Room>>(File.ReadAllText("chat/rooms.json"), FileSettings) ?? new();
                if (File.Exists("chat/mutes.json"))
                    shared.mutes = JsonConvert.DeserializeObject<Dictionary<string, Mute>>(File.ReadAllText("chat/mutes.json"), FileSettings) ?? new();
            }
            catch (Exception e)
            {
                Debug.PrintError("chat files: " + e.Message, "CHAT");
            }
            shared.slowmode = Cfg.SlowmodeSeconds;
            flushTimer = new Timer(_ => Flush(), null, 5000, 5000);
        }

        static void WriteAtomic(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text);
            File.Move(tmp, path, true);
        }

        static void Flush()
        {
            lock (Gate)
            {
                if (!roomsDirty) return;
                roomsDirty = false;
                try { WriteAtomic("chat/rooms.json", JsonConvert.SerializeObject(shared.rooms, FileSettings)); }
                catch (Exception e) { Debug.PrintWarn("chat rooms not saved: " + e.Message, "CHAT"); }
            }
        }

        /// <summary>Writes everything still pending (server stop).</summary>
        public static void SaveAll()
        {
            Flush();
        }

        static void SaveShared(string what)
        {
            try
            {
                if (what == "groups") WriteAtomic("chat/groups.json", JsonConvert.SerializeObject(shared.groups, FileSettings));
                else if (what == "mutes") WriteAtomic("chat/mutes.json", JsonConvert.SerializeObject(shared.mutes, FileSettings));
            }
            catch (Exception e) { Debug.PrintWarn($"chat {what} not saved: " + e.Message, "CHAT"); }
        }

        static string UserPath(string aid) => Path.Combine("profiles", aid, "dialogues.json");

        static bool ValidId(string? id) => !string.IsNullOrEmpty(id) && id.Length <= 64 && id.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '-');

        static UserChat User(string aid)
        {
            if (Users.TryGetValue(aid, out var u)) return u;
            u = new UserChat();
            try
            {
                string path = UserPath(aid);
                if (ValidId(aid) && File.Exists(path))
                    u = JsonConvert.DeserializeObject<UserChat>(File.ReadAllText(path), FileSettings) ?? new UserChat();
            }
            catch (Exception e) { Debug.PrintError($"dialogues of {aid}: {e.Message}", "CHAT"); }
            Users[aid] = u;
            return u;
        }

        static void SaveUser(string aid)
        {
            if (!ValidId(aid) || !Directory.Exists(Path.Combine("profiles", aid))) return;
            try { WriteAtomic(UserPath(aid), JsonConvert.SerializeObject(User(aid), FileSettings)); }
            catch (Exception e) { Debug.PrintWarn($"dialogues of {aid} not saved: " + e.Message, "CHAT"); }
        }

        static Room RoomOf(string id)
        {
            if (!shared.rooms.TryGetValue(id, out var r)) shared.rooms[id] = r = new Room();
            return r;
        }

        static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        static string NewId() => InventoryHelper.NewId();

        // ------------------------------------------------------------------------------------------ members

        public class MemberDto
        {
            public string _id = "";
            public string name = "";
            public string side = "";
            public int level;
            public int category;
            public bool online;
            public bool muted;
            /// <summary>2026-12-01: clan tag ("" = none; ClanController).</summary>
            public string tag = "";
        }

        // 0.5.0 fix (2026-12-01): accounts are looked up in the character index (loaded or not); the loaded set lost
        // characters unloaded after 30 idle minutes, so names became account ids and such dialogues could not be answered
        static bool IsAccount(string id) => CharacterController.IsKnown(id);

        static string NameOf(string id)
        {
            if (id == SystemId) return "SYSTEM";
            if (CharacterController.TryInfo(id, out var nick, out _, out _) && nick.Length > 0) return nick;
            var trader = TraderRegistry.Get(id);
            if (trader != null) return trader["nickname"]?.ToString() ?? id;
            return id;
        }

        static int CategoryOf(string id)
        {
            if (id == SystemId) return CategorySystem;
            if (IsAccount(id))
            {
                try { return AdminController.MemberCategoryOf(id); } catch { return 0; }
            }
            if (TraderRegistry.Get(id) != null) return CategoryTrader;
            return 0;
        }

        static MemberDto Member(string id)
        {
            var dto = new MemberDto { _id = id, name = NameOf(id), category = CategoryOf(id), tag = ClanController.TagOf(id) };
            if (CharacterController.TryInfo(id, out _, out var side, out var level))
            {
                dto.side = side;
                dto.level = level;
            }
            dto.online = NotifierController.ChatOnline(id);
            dto.muted = shared.mutes.TryGetValue(id, out var mute) && mute.until > Now;
            return dto;
        }

        static EPerms Rank(string aid)
        {
            try { return AdminController.RankOf(aid); } catch { return EPerms.User; }
        }

        static bool IsStaff(string aid) => Rank(aid) >= EPerms.Mod;

        /// <summary>Account id of a nickname (exact, case-insensitive), or null.</summary>
        public static string? FindByName(string name)
        {
            name = (name ?? "").Trim().TrimStart('@');
            if (name.Length == 0) return null;
            string? found = CharacterController.AidOfNickname(name);
            if (found != null) return found;
            if (IsAccount(name)) return name;
            return null;
        }

        static bool InRaid(string aid)
        {
            try
            {
                foreach (var m in MatchController.Snapshot())
                    if (m.IsStarted && m.Users.Any(u => u.sessionId == aid)) return true;
            }
            catch { }
            return false;
        }

        // ------------------------------------------------------------------------------------------ logging

        static void ModLog(string line)
        {
            try
            {
                Directory.CreateDirectory("logs");
                lock (LogGate) File.AppendAllText(Path.Combine("logs", "chat-moderation.log"), $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z] {line}{Environment.NewLine}");
            }
            catch { }
            Debug.PrintInfo(line, "CHAT");
        }

        static readonly object LogGate = new();

        // ------------------------------------------------------------------------------------------ dialogue access

        enum Kind { Private, Group, Room }

        static Kind KindOf(string dialogId) =>
            dialogId == GlobalId || dialogId == StaffId ? Kind.Room : dialogId.StartsWith("g") && shared.groups.ContainsKey(dialogId) ? Kind.Group : Kind.Private;

        /// <summary>The messages a reader sees in a dialogue (null when they may not).</summary>
        static List<ChatMessage>? MessagesFor(string aid, string dialogId, out string? error)
        {
            error = null;
            switch (KindOf(dialogId))
            {
                case Kind.Room:
                    if (dialogId == GlobalId && !Cfg.GlobalChat) { error = "The global chat is off on this server."; return null; }
                    if (dialogId == StaffId && !IsStaff(aid)) { error = "Staff only."; return null; }
                    return RoomOf(dialogId).messages;
                case Kind.Group:
                    var g = shared.groups[dialogId];
                    if (!g.members.Contains(aid) && !IsStaff(aid)) { error = "You are not in this group chat."; return null; }
                    return g.messages;
                default:
                    var u = User(aid);
                    return u.dialogues.TryGetValue(dialogId, out var d) ? d.messages : new List<ChatMessage>();
            }
        }

        static long SeqOf(string aid, string dialogId)
        {
            switch (KindOf(dialogId))
            {
                case Kind.Room: return RoomOf(dialogId).seq;
                case Kind.Group: return shared.groups[dialogId].seq;
                default: return User(aid).dialogues.TryGetValue(dialogId, out var d) ? d.seq : 0;
            }
        }

        static long RevOf(string aid, string dialogId)
        {
            switch (KindOf(dialogId))
            {
                case Kind.Room: return RoomOf(dialogId).rev;
                case Kind.Group: return shared.groups[dialogId].rev;
                default: return User(aid).dialogues.TryGetValue(dialogId, out var d) ? d.rev : 0;
            }
        }

        static void BumpRev(string dialogId, string? owner = null)
        {
            switch (KindOf(dialogId))
            {
                case Kind.Room: RoomOf(dialogId).rev++; roomsDirty = true; break;
                case Kind.Group: shared.groups[dialogId].rev++; SaveShared("groups"); break;
                default:
                    if (owner != null && User(owner).dialogues.TryGetValue(dialogId, out var d)) { d.rev++; SaveUser(owner); }
                    break;
            }
        }

        static DialogueState State(string aid, string dialogId, int type)
        {
            var u = User(aid);
            if (!u.dialogues.TryGetValue(dialogId, out var d))
                u.dialogues[dialogId] = d = new DialogueState { _id = dialogId, type = type };
            d.hidden = false;
            return d;
        }

        static void Trim(List<ChatMessage> list, int max)
        {
            while (list.Count > max)
            {
                int i = list.FindIndex(m => m.items == null || m.items.Count == 0 || m.collected || Expired(m));
                if (i < 0) break;
                list.RemoveAt(i);
            }
        }

        static int Unread(string aid, string dialogId)
        {
            var u = User(aid);
            long read = u.dialogues.TryGetValue(dialogId, out var d) ? d.readSeq : 0;
            var list = MessagesFor(aid, dialogId, out _);
            if (list == null) return 0;
            int n = 0;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var m = list[i];
                if (m.seq <= read) break;
                if (m.uid != aid && !m.removed && (m.onlyFor == null || m.onlyFor == aid) && !u.ignore.Contains(m.uid)) n++;
            }
            return n;
        }

        // ------------------------------------------------------------------------------------------ client DTOs

        public class MessageDto
        {
            public string _id = "";
            public long seq;
            public string uid = "";
            public int type;
            public long dt;
            public string text = "";
            public string name = "";
            public string side = "";
            public int level;
            public int category;
            public ChatReply? replyTo;
            public List<ChatItemInfo>? items;
            public bool hasItems;
            public bool collected;
            /// <summary>0.5.0: unix time the attachments expire (0: none / collected); expired: they are gone.</summary>
            public long expires;
            public bool expired;
            /// <summary>2026-12-01: group chats: the name of the member who took the attachments ("" = nobody yet).</summary>
            public string takenBy = "";
            /// <summary>2026-12-01: a shared map code or note (null: none).</summary>
            public ChatShare? share;
            /// <summary>2026-12-01: the sender's clan tag ("" = none).</summary>
            public string tag = "";
            public string image = "";
            public bool removed;
            public bool mentionsMe;
            public bool me;
            public bool mine;
        }

        /// <summary>0.5.0: uncollected attachments older than chat.attachmentHours are gone.</summary>
        static bool Expired(ChatMessage m) =>
            m.items != null && m.items.Count > 0 && !m.collected && Cfg.AttachmentHours > 0 && Now > m.dt + Cfg.AttachmentHours * 3600L;

        /// <summary>Attachments that can still be collected.</summary>
        static bool HasItems(ChatMessage m) => m.items != null && m.items.Count > 0 && !m.collected && !Expired(m);

        static MessageDto Dto(ChatMessage m, string reader, Dictionary<string, MemberDto> cache)
        {
            if (!cache.TryGetValue(m.uid, out var member)) cache[m.uid] = member = Member(m.uid);
            var dto = new MessageDto
            {
                _id = m._id, seq = m.seq, uid = m.uid, type = m.type, dt = m.dt, text = m.text, name = member.name,
                side = member.side, level = member.level, category = member.category, replyTo = m.replyTo,
                items = m.itemsInfo, hasItems = HasItems(m), collected = m.collected,
                expires = HasItems(m) && Cfg.AttachmentHours > 0 ? m.dt + Cfg.AttachmentHours * 3600L : 0, expired = Expired(m),
                image = m.image ?? "", removed = m.removed, me = m.me, mine = m.uid == reader,
                takenBy = m.collected && !string.IsNullOrEmpty(m.collectedBy) ? NameOf(m.collectedBy!) : "",
                share = m.share, tag = member.tag,
                mentionsMe = m.mentions != null && m.mentions.Contains(reader)
            };
            if (m.removed)
            {
                dto.text = "message removed by a moderator";
                dto.image = "";
                dto.replyTo = null;
                dto.share = null;
            }
            return dto;
        }

        public class DialogueDto
        {
            public string _id = "";
            public int type;
            public string name = "";
            public int category;
            public int @new;
            public int attachments;
            public int mentions;
            public bool pinned;
            public string lastText = "";
            public long lastDt;
            public int members;
            public bool online;
            public bool owner;
        }

        public class ListDto
        {
            public string self = "";
            public int rank;
            public int category;
            public long mutedUntil;
            public string mutedReason = "";
            public int slowmode;
            public int unread;
            public int attachments;
            public int friendRequests;
            public int mentions;
            public bool sendItems;
            public int sendItemsMax;
            public int maxLength;
            public List<DialogueDto> dialogs = new();
        }

        static string Json(object o) => JsonConvert.SerializeObject(o, Formatting.None);

        static int Attachments(UserChat u) =>
            u.dialogues.Values.Where(d => !d.hidden).Sum(d => d.messages.Count(HasItems));

        static int MentionCount(UserChat u) => u.mentions.Values.Sum(l => l.Count);

        /// <summary>/client/mail/dialog/list: every dialogue of the account (rooms first), counters for the markers.</summary>
        public static string List(string aid)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var u = User(aid);
                var dto = new ListDto
                {
                    self = aid, rank = (int)Rank(aid), category = CategoryOf(aid), slowmode = Math.Max(0, shared.slowmode),
                    friendRequests = u.requestsIn.Count, attachments = Attachments(u), mentions = MentionCount(u),
                    sendItems = Cfg.SendItems, sendItemsMax = Cfg.SendItemsMax, maxLength = Cfg.MaxLength
                };
                if (shared.mutes.TryGetValue(aid, out var mute) && mute.until > Now) { dto.mutedUntil = mute.until; dto.mutedReason = mute.reason; }
                if (!Cfg.Enabled) return Json(dto);
                var ids = new List<string>();
                if (Cfg.GlobalChat) ids.Add(GlobalId);
                if (IsStaff(aid)) ids.Add(StaffId);
                ids.AddRange(shared.groups.Values.Where(g => g.members.Contains(aid)).Select(g => g._id));
                ids.AddRange(u.dialogues.Values.Where(d => !d.hidden && KindOf(d._id) == Kind.Private && d.messages.Count > 0).Select(d => d._id));
                var cache = new Dictionary<string, MemberDto>();
                foreach (var id in ids.Distinct())
                {
                    var list = MessagesFor(aid, id, out _);
                    if (list == null) continue;
                    var last = list.LastOrDefault(m => (m.onlyFor == null || m.onlyFor == aid) && !u.ignore.Contains(m.uid));
                    u.dialogues.TryGetValue(id, out var st);
                    var kind = KindOf(id);
                    var d = new DialogueDto
                    {
                        _id = id,
                        pinned = st?.pinned ?? false,
                        @new = id == GlobalId ? 0 : Unread(aid, id),
                        mentions = u.mentions.TryGetValue(id, out var ml) ? ml.Count : 0,
                        lastText = last == null ? "" : (last.removed ? "message removed by a moderator" : (last.image != null ? "[image]" : last.share != null && last.text.Length == 0 ? "[" + last.share.kind + ": " + last.share.title + "]" : last.text)),
                        lastDt = last?.dt ?? 0
                    };
                    if (d.lastText.Length > 80) d.lastText = d.lastText.Substring(0, 80);
                    if (kind == Kind.Room)
                    {
                        d.type = TypeGlobal;
                        d.name = id == GlobalId ? "Global chat" : "Staff";
                        d.category = id == StaffId ? CategorySystem : 0;
                    }
                    else if (kind == Kind.Group)
                    {
                        var g = shared.groups[id];
                        d.type = TypeGroup;
                        d.name = g.name;
                        d.category = CategoryGroup;
                        d.members = g.members.Count;
                        d.owner = g.owner == aid;
                    }
                    else
                    {
                        d.type = st?.type ?? TypeUser;
                        var m = Member(id);
                        d.name = m.name;
                        d.category = m.category;
                        d.online = m.online;
                        d.attachments = st?.messages.Count(HasItems) ?? 0;
                    }
                    dto.unread += d.@new;
                    dto.dialogs.Add(d);
                }
                return Json(dto);
            }
        }

        public class ViewDto
        {
            public string _id = "";
            public string name = "";
            public int type;
            public long rev;
            public bool full;
            public bool canModerate;
            public bool owner;
            public List<MessageDto> messages = new();
            public List<MemberDto> members = new();
        }

        /// <summary>/client/mail/dialog/view/{id}/{since}/{rev}: new messages after seq "since", or the last 100 when the
        /// client's rev is old (a message was removed or the client has nothing yet). Also marks the dialogue read.</summary>
        public static string View(string aid, string dialogId, long since, long rev, out string? error)
        {
            lock (Gate)
            {
                EnsureLoaded();
                error = null;
                if (!Cfg.Enabled) { error = "Chat is off on this server."; return "null"; }
                if (!ValidId(dialogId)) { error = "Unknown dialogue."; return "null"; }
                var list = MessagesFor(aid, dialogId, out error);
                if (list == null) return "null";
                var u = User(aid);
                long current = RevOf(aid, dialogId);
                var dto = new ViewDto { _id = dialogId, rev = current, canModerate = IsStaff(aid) && KindOf(dialogId) != Kind.Private };
                var kind = KindOf(dialogId);
                if (kind == Kind.Room) { dto.type = TypeGlobal; dto.name = dialogId == GlobalId ? "Global chat" : "Staff"; }
                else if (kind == Kind.Group) { var g = shared.groups[dialogId]; dto.type = TypeGroup; dto.name = g.name; dto.owner = g.owner == aid; }
                else { dto.type = u.dialogues.TryGetValue(dialogId, out var s) ? s.type : TypeUser; dto.name = NameOf(dialogId); }
                dto.full = since <= 0 || rev != current;
                var visible = list.Where(m => (m.onlyFor == null || m.onlyFor == aid) && !u.ignore.Contains(m.uid));
                var chosen = dto.full ? visible.Skip(Math.Max(0, visible.Count() - 100)) : visible.Where(m => m.seq > since);
                var cache = new Dictionary<string, MemberDto>();
                foreach (var m in chosen) dto.messages.Add(Dto(m, aid, cache));
                // members for @mentions and the member panel
                IEnumerable<string> ids;
                if (kind == Kind.Group) ids = shared.groups[dialogId].members;
                else if (kind == Kind.Room) ids = list.Skip(Math.Max(0, list.Count - 100)).Select(m => m.uid).Where(IsAccount).Distinct().Concat(u.friends);
                else ids = IsAccount(dialogId) ? new[] { dialogId, aid } : new[] { aid };
                foreach (var id in ids.Distinct().Take(100))
                    dto.members.Add(cache.TryGetValue(id, out var md) ? md : Member(id));
                // read
                var st = State(aid, dialogId, dto.type);
                long seq = SeqOf(aid, dialogId);
                bool changed = st.readSeq != seq || u.mentions.ContainsKey(dialogId);
                st.readSeq = seq;
                u.mentions.Remove(dialogId);
                if (changed) SaveUser(aid);
                return Json(dto);
            }
        }

        // ------------------------------------------------------------------------------------------ sending

        static readonly Regex MentionPattern = new(@"@([A-Za-z0-9_\-\.]{2,32})", RegexOptions.Compiled);

        static string? CheckCanSend(string aid, string dialogId, bool command)
        {
            if (!Cfg.Enabled) return "Chat is off on this server.";
            if (Rank(aid) == EPerms.Blocked) return "Your account is blocked.";
            if (shared.mutes.TryGetValue(aid, out var mute))
            {
                if (mute.until > Now && !command)
                    return "You are muted until " + DateTimeOffset.FromUnixTimeSeconds(mute.until).UtcDateTime.ToString("yyyy-MM-dd HH:mm") + " UTC" + (string.IsNullOrEmpty(mute.reason) ? "" : " (" + mute.reason + ")");
                if (mute.until <= Now) { shared.mutes.Remove(aid); SaveShared("mutes"); }
            }
            var nowTime = DateTime.UtcNow;
            if (LastSend.TryGetValue(aid, out var last) && (nowTime - last).TotalSeconds < Cfg.MinSecondsBetweenMessages)
                return "You are sending messages too fast.";
            if (dialogId == GlobalId && shared.slowmode > 0 && !IsStaff(aid) && LastRoomSend.TryGetValue(aid, out var lastRoom) && (nowTime - lastRoom).TotalSeconds < shared.slowmode)
                return $"Slow mode: one message every {shared.slowmode} s.";
            return null;
        }

        /// <summary>Appends a message to a dialogue for everyone who sees it, pushes events. Lock held.</summary>
        static void Post(string dialogId, ChatMessage m, string? sender)
        {
            var kind = KindOf(dialogId);
            if (kind == Kind.Room)
            {
                var r = RoomOf(dialogId);
                m.seq = ++r.seq;
                r.messages.Add(m);
                while (r.messages.Count > Math.Max(20, Cfg.RoomHistory)) r.messages.RemoveAt(0);
                roomsDirty = true;
            }
            else if (kind == Kind.Group)
            {
                var g = shared.groups[dialogId];
                m.seq = ++g.seq;
                g.messages.Add(m);
                Trim(g.messages, Math.Max(20, Cfg.DialogueHistory));
                SaveShared("groups");
                if (m.onlyFor == null)
                    foreach (var member in g.members.Where(x => x != sender))
                        Push(member, m.items != null && m.items.Count > 0 ? "chat_attachment" : "chat_message", dialogId, m);
            }
            Mentions(dialogId, m, sender);
        }

        /// <summary>A private message: a copy in the receiver's and the sender's dialogue (each keyed by the other).</summary>
        static void PostPrivate(string from, string to, ChatMessage m, int type, ChatMessage? senderCopy = null)
        {
            if (IsAccount(to))
            {
                var d = State(to, from, type);
                m.seq = ++d.seq;
                d.messages.Add(m);
                Trim(d.messages, Math.Max(20, Cfg.DialogueHistory));
                SaveUser(to);
                Push(to, m.items != null && m.items.Count > 0 ? "chat_attachment" : "chat_message", from, m);
                Mentions(from, m, from, to);
            }
            if (IsAccount(from))
            {
                var copy = senderCopy ?? Clone(m);
                var d = State(from, to, IsAccount(to) ? TypeUser : type);
                copy.seq = ++d.seq;
                d.messages.Add(copy);
                d.readSeq = copy.seq;
                Trim(d.messages, Math.Max(20, Cfg.DialogueHistory));
                SaveUser(from);
            }
        }

        static ChatMessage Clone(ChatMessage m)
        {
            var c = JsonConvert.DeserializeObject<ChatMessage>(JsonConvert.SerializeObject(m, FileSettings), FileSettings)!;
            c.items = null;
            return c;
        }

        /// <summary>@names in the text: the named members of this dialogue get a mention (unread marker + push).</summary>
        static void Mentions(string dialogId, ChatMessage m, string? sender, string? onlyAccount = null)
        {
            if (string.IsNullOrEmpty(m.text) || m.onlyFor != null || !m.text.Contains('@')) return;
            var found = new List<string>();
            foreach (Match match in MentionPattern.Matches(m.text))
            {
                string? id = FindByName(match.Groups[1].Value);
                if (id == null || id == sender || found.Contains(id)) continue;
                if (onlyAccount != null && id != onlyAccount) continue;
                var kind = KindOf(dialogId);
                if (kind == Kind.Group && !shared.groups[dialogId].members.Contains(id)) continue;
                if (dialogId == StaffId && !IsStaff(id)) continue;
                if (User(id).ignore.Contains(sender ?? "")) continue;
                found.Add(id);
                if (found.Count >= 5) break;
            }
            if (found.Count == 0) return;
            m.mentions = found;
            foreach (var id in found)
            {
                var u = User(id);
                // the receiver's dialogue for a private message is keyed by the sender
                string key = KindOf(dialogId) == Kind.Private ? (sender ?? dialogId) : dialogId;
                if (!u.mentions.TryGetValue(key, out var l)) u.mentions[key] = l = new List<string>();
                if (!l.Contains(m._id)) l.Add(m._id);
                SaveUser(id);
                Push(id, "chat_mention", key, m);
            }
        }

        static void Push(string aid, string type, string dialogId, ChatMessage m)
        {
            var msg = new JObject
            {
                ["type"] = type,
                ["dialogId"] = dialogId,
                ["msgId"] = m._id,
                ["from"] = m.uid,
                ["name"] = NameOf(m.uid),
                ["category"] = CategoryOf(m.uid).ToString(),
                ["text"] = m.image != null ? "[image]" : m.share != null && m.text.Length == 0 ? "[" + m.share.kind + ": " + m.share.title + "]" : (m.text.Length > 100 ? m.text.Substring(0, 100) : m.text)
            };
            NotifierController.SendChat(aid, msg);
        }

        static void PushSimple(string aid, string type, string from, string text)
        {
            NotifierController.SendChat(aid, new JObject
            {
                ["type"] = type, ["dialogId"] = from, ["msgId"] = "", ["from"] = from, ["name"] = NameOf(from),
                ["category"] = CategoryOf(from).ToString(), ["text"] = text
            });
        }

        static ChatReply? ReplyFor(string aid, string dialogId, string? replyTo)
        {
            if (string.IsNullOrEmpty(replyTo)) return null;
            var list = MessagesFor(aid, dialogId, out _);
            var orig = list?.FirstOrDefault(x => x._id == replyTo);
            if (orig == null || orig.removed) return null;
            string text = orig.image != null ? "[image]" : orig.text;
            return new ChatReply { _id = orig._id, uid = orig.uid, name = NameOf(orig.uid), text = text.Length > 70 ? text.Substring(0, 70) + "..." : text };
        }

        /// <summary>/client/mail/msg/send {dialogId, text, replyTo}. "/..." = a command. Returns an error or null.</summary>
        public static string? Send(string aid, string dialogId, string? text, string? replyTo, ChatShare? share = null)
        {
            lock (Gate)
            {
                EnsureLoaded();
                text = (text ?? "").Replace("\r", "").Trim();
                if (!ValidId(dialogId)) return "Unknown dialogue.";
                if (share != null)
                {
                    string? bad = CheckShare(share);
                    if (bad != null) return bad;
                }
                if (text.Length == 0 && share == null) return "Empty message.";
                bool command = share == null && text.StartsWith("/");
                string? refuse = CheckCanSend(aid, dialogId, command);
                if (refuse != null) return refuse;
                if (text.Length > Cfg.MaxLength) return $"Messages are at most {Cfg.MaxLength} characters.";
                var kind = KindOf(dialogId);
                if (kind == Kind.Private)
                {
                    if (dialogId == aid) return "You cannot write to yourself.";
                    if (!IsAccount(dialogId)) return "You cannot answer this dialogue.";
                    if (User(dialogId).ignore.Contains(aid)) return "This player does not accept your messages.";
                }
                else if (MessagesFor(aid, dialogId, out string? err) == null) return err;
                else if (kind == Kind.Group && !shared.groups[dialogId].members.Contains(aid)) return "You are not in this group chat.";
                LastSend[aid] = DateTime.UtcNow;
                if (dialogId == GlobalId) LastRoomSend[aid] = DateTime.UtcNow;
                if (command) return Command(aid, dialogId, text);
                var m = new ChatMessage
                {
                    _id = NewId(), uid = aid, dt = Now, text = text,
                    type = kind == Kind.Room ? TypeGlobal : kind == Kind.Group ? TypeGroup : TypeUser,
                    replyTo = ReplyFor(aid, dialogId, replyTo),
                    share = share
                };
                if (share != null)
                    ModLog($"SHARE {NameOf(aid)} ({aid}) -> {dialogId}: {share.kind} \"{share.title}\" ({share.data.Length} chars) [{m._id}]");
                if (kind == Kind.Private) PostPrivate(aid, dialogId, m, TypeUser);
                else Post(dialogId, m, aid);
                return null;
            }
        }

        /// <summary>A message by the SYSTEM bot into a room/group (or a player's "system" dialogue).</summary>
        public static void PostSystem(string dialogId, string text, string? onlyFor = null, string? image = null)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var m = new ChatMessage { _id = NewId(), uid = SystemId, type = TypeSystem, dt = Now, text = text ?? "", onlyFor = onlyFor, image = image };
                if (KindOf(dialogId) == Kind.Private)
                {
                    // dialogId is a player: their "system" dialogue
                    var d = State(dialogId, SystemId, TypeSystem);
                    m.seq = ++d.seq;
                    d.messages.Add(m);
                    Trim(d.messages, Math.Max(20, Cfg.DialogueHistory));
                    SaveUser(dialogId);
                    Push(dialogId, "chat_message", SystemId, m);
                    return;
                }
                Post(dialogId, m, null);
            }
        }

        /// <summary>A command answer by SYSTEM in the dialogue the command was typed in (private: both copies).</summary>
        static void Answer(string aid, string dialogId, string text, bool everyone, string? image = null)
        {
            var m = new ChatMessage { _id = NewId(), uid = SystemId, type = TypeSystem, dt = Now, text = text, image = image, onlyFor = everyone ? null : aid };
            var kind = KindOf(dialogId);
            if (kind != Kind.Private) { Post(dialogId, m, null); return; }
            // private dialogue: the answer goes into the caller's copy, and into the other's when it is for everyone
            var mine = State(aid, dialogId, TypeUser);
            var copy = Clone(m);
            copy.onlyFor = null;
            copy.seq = ++mine.seq;
            mine.messages.Add(copy);
            mine.readSeq = copy.seq;
            SaveUser(aid);
            if (everyone && IsAccount(dialogId))
            {
                var theirs = State(dialogId, aid, TypeUser);
                var other = Clone(m);
                other.onlyFor = null;
                other.seq = ++theirs.seq;
                theirs.messages.Add(other);
                SaveUser(dialogId);
                Push(dialogId, "chat_message", aid, other);
            }
        }

        // ------------------------------------------------------------------------------------------ commands

        static readonly string[] UserHelp =
        {
            "/help - this list", "/coin - heads or tails", "/roll [n] - a number from 1 to n (100)",
            "/icon <name> - post a game icon (/icons lists the names)", "/icons - icon names", "/online - players online and in raids",
            "/me <text> - an action"
        };

        static readonly string[] ModHelp =
        {
            "/mute <name> <time> [reason] - no sending (time: 30s, 10m, 2h, 1d, perm)", "/unmute <name>",
            "/clear <name> [minutes] - remove their recent messages in rooms and group chats (default 60)",
            "/slowmode <seconds> - global chat slow mode (0 = off)", "/mutes - muted players"
        };

        static string? Command(string aid, string dialogId, string text)
        {
            var parts = text.Substring(1).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string cmd = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
            string rest = text.Length > cmd.Length + 1 ? text.Substring(cmd.Length + 1).Trim() : "";
            string me = NameOf(aid);
            bool staff = IsStaff(aid);
            switch (cmd)
            {
                case "help":
                    Answer(aid, dialogId, string.Join("\n", staff ? UserHelp.Concat(ModHelp) : UserHelp), false);
                    return null;
                case "coin":
                    Answer(aid, dialogId, $"{me} flips a coin: {(Rng.Next(2) == 0 ? "heads" : "tails")}", true);
                    return null;
                case "roll":
                {
                    int max = 100;
                    if (parts.Length > 1 && (!int.TryParse(parts[1], out max) || max < 2 || max > 1000000)) return "Use: /roll [2..1000000]";
                    Answer(aid, dialogId, $"{me} rolls {Rng.Next(1, max + 1)} (1-{max})", true);
                    return null;
                }
                case "me":
                {
                    if (shared.mutes.TryGetValue(aid, out var mute) && mute.until > Now) return CheckCanSend(aid, dialogId, false);
                    if (rest.Length == 0) return "Use: /me <text>";
                    var m = new ChatMessage { _id = NewId(), uid = aid, dt = Now, text = rest, me = true, type = KindOf(dialogId) == Kind.Room ? TypeGlobal : KindOf(dialogId) == Kind.Group ? TypeGroup : TypeUser };
                    if (KindOf(dialogId) == Kind.Private) PostPrivate(aid, dialogId, m, TypeUser);
                    else Post(dialogId, m, aid);
                    return null;
                }
                case "icons":
                    Answer(aid, dialogId, "Icons: " + string.Join(", ", IconNames().Take(80)) + " (also any item name or template id)", false);
                    return null;
                case "icon":
                {
                    if (shared.mutes.TryGetValue(aid, out var mute) && mute.until > Now) return CheckCanSend(aid, dialogId, false);
                    string? spec = ResolveIcon(rest);
                    if (spec == null) return "No icon called \"" + rest + "\" (/icons lists them).";
                    var m = new ChatMessage { _id = NewId(), uid = aid, dt = Now, text = rest, image = spec, type = KindOf(dialogId) == Kind.Room ? TypeGlobal : KindOf(dialogId) == Kind.Group ? TypeGroup : TypeUser };
                    if (KindOf(dialogId) == Kind.Private) PostPrivate(aid, dialogId, m, TypeUser);
                    else Post(dialogId, m, aid);
                    return null;
                }
                case "online":
                {
                    int online = Web.ClientServerInfo.ActivePlayers();
                    int inRaid = 0;
                    try { inRaid = MatchController.Snapshot().Where(x => x.IsStarted).Sum(x => x.Users.Count); } catch { }
                    Answer(aid, dialogId, $"Players online: {online}, in raids: {inRaid}", false);
                    return null;
                }
            }
            if (!staff) return "Unknown command \"/" + cmd + "\" (/help lists them).";
            switch (cmd)
            {
                case "mute":
                {
                    if (parts.Length < 3) return "Use: /mute <name> <time> [reason]";
                    string? target = FindByName(parts[1]);
                    if (target == null) return "No player called " + parts[1] + ".";
                    if (Rank(target) >= Rank(aid)) return "You cannot mute this player.";
                    long? seconds = ParseTime(parts[2]);
                    if (seconds == null) return "Time: 30s, 10m, 2h, 1d or perm.";
                    string reason = string.Join(" ", parts.Skip(3));
                    shared.mutes[target] = new Mute { until = Now + seconds.Value, reason = reason, by = aid };
                    SaveShared("mutes");
                    string until = DateTimeOffset.FromUnixTimeSeconds(Now + seconds.Value).UtcDateTime.ToString("yyyy-MM-dd HH:mm") + " UTC";
                    ModLog($"MUTE {NameOf(target)} ({target}) until {until} by {me} ({aid}): {reason}");
                    PostSystem(StaffId, $"{me} muted {NameOf(target)} until {until}" + (reason.Length > 0 ? ": " + reason : ""));
                    PushSimple(target, "chat_notice", SystemId, $"You are muted until {until}" + (reason.Length > 0 ? " (" + reason + ")" : ""));
                    Answer(aid, dialogId, $"{NameOf(target)} is muted until {until}.", false);
                    try { ServerEvents.RaiseStaffNotice($"[chat] mute {NameOf(target)} by {me}"); } catch { }
                    return null;
                }
                case "unmute":
                {
                    if (parts.Length < 2) return "Use: /unmute <name>";
                    string? target = FindByName(parts[1]);
                    if (target == null || !shared.mutes.Remove(target)) return parts[1] + " is not muted.";
                    SaveShared("mutes");
                    ModLog($"UNMUTE {NameOf(target)} ({target}) by {me} ({aid})");
                    PostSystem(StaffId, $"{me} unmuted {NameOf(target)}");
                    PushSimple(target, "chat_notice", SystemId, "You can write in the chat again.");
                    Answer(aid, dialogId, NameOf(target) + " is no longer muted.", false);
                    return null;
                }
                case "mutes":
                {
                    var list = shared.mutes.Where(p => p.Value.until > Now).Select(p => $"{NameOf(p.Key)} until {DateTimeOffset.FromUnixTimeSeconds(p.Value.until).UtcDateTime:yyyy-MM-dd HH:mm} UTC ({p.Value.reason})").ToList();
                    Answer(aid, dialogId, list.Count == 0 ? "Nobody is muted." : string.Join("\n", list), false);
                    return null;
                }
                case "slowmode":
                {
                    if (parts.Length < 2 || !int.TryParse(parts[1], out int s) || s < 0 || s > 3600) return "Use: /slowmode <0..3600>";
                    shared.slowmode = s;
                    ModLog($"SLOWMODE {s}s by {me} ({aid})");
                    PostSystem(GlobalId, s == 0 ? "Slow mode is off." : $"Slow mode: one message every {s} s.");
                    return null;
                }
                case "clear":
                {
                    if (parts.Length < 2) return "Use: /clear <name> [minutes]";
                    string? target = FindByName(parts[1]);
                    if (target == null) return "No player called " + parts[1] + ".";
                    int minutes = 60;
                    if (parts.Length > 2 && (!int.TryParse(parts[2], out minutes) || minutes < 1)) return "Use: /clear <name> [minutes]";
                    int n = ClearUser(target, Now - minutes * 60L, aid);
                    ModLog($"CLEAR {NameOf(target)} ({target}) last {minutes} min: {n} messages by {me} ({aid})");
                    PostSystem(StaffId, $"{me} removed {n} messages of {NameOf(target)} (last {minutes} min)");
                    Answer(aid, dialogId, $"Removed {n} messages of {NameOf(target)}.", false);
                    return null;
                }
            }
            return "Unknown command \"/" + cmd + "\" (/help lists them).";
        }

        static long? ParseTime(string s)
        {
            s = s.Trim().ToLowerInvariant();
            if (s == "perm" || s == "permanent") return 100L * 365 * 86400;
            long mult = 60;
            if (s.EndsWith("s")) { mult = 1; s = s[..^1]; }
            else if (s.EndsWith("m")) { mult = 60; s = s[..^1]; }
            else if (s.EndsWith("h")) { mult = 3600; s = s[..^1]; }
            else if (s.EndsWith("d")) { mult = 86400; s = s[..^1]; }
            return long.TryParse(s, out long n) && n > 0 ? n * mult : null;
        }

        static int ClearUser(string target, long since, string by)
        {
            int n = 0;
            foreach (var pair in shared.rooms)
            {
                bool any = false;
                foreach (var m in pair.Value.messages.Where(m => m.uid == target && m.dt >= since && !m.removed)) { m.removed = true; m.removedBy = by; n++; any = true; }
                if (any) { pair.Value.rev++; roomsDirty = true; }
            }
            bool groups = false;
            foreach (var g in shared.groups.Values)
            {
                bool any = false;
                foreach (var m in g.messages.Where(m => m.uid == target && m.dt >= since && !m.removed)) { m.removed = true; m.removedBy = by; n++; any = true; }
                if (any) { g.rev++; groups = true; }
            }
            if (groups) SaveShared("groups");
            return n;
        }

        // ------------------------------------------------------------------------------------------ icons (/icon)

        static readonly Dictionary<string, string> NamedIcons = new(StringComparer.OrdinalIgnoreCase)
        {
            ["prapor"] = "trader:54cb50c76803fa8b248b4571",
            ["ragman"] = "trader:5ac3b934156ae10c4430e83c",
            ["therapist"] = "trader:54cb57776803fa99248b456e",
            ["fence"] = "trader:579dc571d53a0658a154fbec",
            ["peacekeeper"] = "trader:5935c25fb3acc3127c3d8cd9",
            ["roubles"] = "item:5449016a4bdc2d6f028b456f",
            ["dollars"] = "item:5696686a4bdc2da3298b456a",
            ["euros"] = "item:569668774bdc2da2298b4568",
        };

        static IEnumerable<string> IconNames()
        {
            var names = new List<string>(NamedIcons.Keys);
            foreach (var t in TraderRegistry.ListedTraders())
            {
                string? id = t["_id"]?.ToString();
                if (id != null && !NamedIcons.ContainsValue("trader:" + id)) names.Add(id);
            }
            for (int i = 1; i <= 80; i += 10) names.Add("rank" + i);
            names.Add("quest:<quest id>");
            return names;
        }

        /// <summary>An icon spec the client resolves (EFT.Reconstruction.ChatIcons): "trader:&lt;id&gt;" (trader portrait),
        /// "item:&lt;tpl&gt;" (item icon), "url:&lt;backend path&gt;" (a quest's image, /icon quest:&lt;id&gt;), "rank:&lt;level&gt;"
        /// (rank icon sprite of that level, Resources/Reconstruction/Chat/Ranks).</summary>
        static string? ResolveIcon(string name)
        {
            name = (name ?? "").Trim();
            if (name.Length == 0) return null;
            if (NamedIcons.TryGetValue(name, out var spec)) return spec;
            if (name.StartsWith("quest:", StringComparison.OrdinalIgnoreCase))
            {
                // the client loads the quest's image from the backend like the quest screen (session.method_10)
                string? image = QuestController.Template(name.Substring(6).Trim())?["image"]?.ToString();
                return string.IsNullOrEmpty(image) ? null : "url:" + image;
            }
            if (name.StartsWith("rank", StringComparison.OrdinalIgnoreCase) && int.TryParse(name.Substring(4).Trim(':', ' '), out int level) && level >= 1 && level <= 100)
                return "rank:" + level;
            if (TraderRegistry.Get(name) != null) return "trader:" + name;
            if (InventoryHelper.GetTemplate(name) != null) return "item:" + name;
            // item by name (template _name, then the English short/long name)
            try
            {
                var items = DatabaseController.DataBase.Items;
                if (items != null)
                {
                    var hit = items.FirstOrDefault(p => string.Equals(p.Value?.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (hit.Key != null) return "item:" + hit.Key;
                }
                var locale = JObject.Parse(Modding.GameFiles.Text("locales/en/global.json") ?? "{}");
                var templates = (locale["data"] ?? locale)["templates"] as JObject;
                if (templates != null)
                    foreach (var p in templates.Properties())
                        if (string.Equals(p.Value["Name"]?.ToString(), name, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Value["ShortName"]?.ToString(), name, StringComparison.OrdinalIgnoreCase))
                            return "item:" + p.Name;
            }
            catch { }
            return null;
        }

        // ------------------------------------------------------------------------------------------ dialogue actions

        public static string? Remove(string aid, string dialogId)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var u = User(aid);
                if (!u.dialogues.TryGetValue(dialogId, out var d) || KindOf(dialogId) != Kind.Private) return "You can only remove private dialogues.";
                if (d.messages.Any(HasItems)) return "Collect the attached items first.";
                u.dialogues.Remove(dialogId);
                u.mentions.Remove(dialogId);
                SaveUser(aid);
                return null;
            }
        }

        public static string? Pin(string aid, string dialogId, bool pin)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (!ValidId(dialogId)) return "Unknown dialogue.";
                var st = State(aid, dialogId, TypeUser);
                st.pinned = pin;
                SaveUser(aid);
                return null;
            }
        }

        public static string? Read(string aid, IEnumerable<string> dialogIds)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var u = User(aid);
                foreach (var id in dialogIds.Where(ValidId))
                {
                    if (MessagesFor(aid, id, out _) == null) continue;
                    State(aid, id, TypeUser).readSeq = SeqOf(aid, id);
                    u.mentions.Remove(id);
                }
                SaveUser(aid);
                return null;
            }
        }

        /// <summary>Moderators: remove a message in a room or group chat; anyone: their own message there.</summary>
        public static string? DeleteMessage(string aid, string dialogId, string msgId)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (!ValidId(dialogId)) return "Unknown dialogue.";
                var kind = KindOf(dialogId);
                if (kind == Kind.Private) return "Private messages cannot be removed.";
                var list = MessagesFor(aid, dialogId, out string? err);
                if (list == null) return err;
                var m = list.FirstOrDefault(x => x._id == msgId);
                if (m == null) return "Message not found.";
                bool staff = IsStaff(aid);
                if (!staff && m.uid != aid) return "You can only remove your own messages.";
                if (m.removed) return null;
                m.removed = true;
                m.removedBy = aid;
                BumpRev(dialogId);
                if (staff && m.uid != aid)
                    ModLog($"DELETE in {dialogId} message {msgId} of {NameOf(m.uid)} ({m.uid}) by {NameOf(aid)} ({aid}): {m.text}");
                return null;
            }
        }

        /// <summary>Report a message: posted into the staff room with its text (private messages included).</summary>
        public static string? Report(string aid, string dialogId, string msgId)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (!ValidId(dialogId)) return "Unknown dialogue.";
                var list = MessagesFor(aid, dialogId, out string? err);
                if (list == null) return err;
                var m = list.FirstOrDefault(x => x._id == msgId);
                if (m == null) return "Message not found.";
                if (m.uid == aid) return "You cannot report your own message.";
                string where = KindOf(dialogId) == Kind.Private ? "private message to " + NameOf(aid) : KindOf(dialogId) == Kind.Group ? "group chat " + shared.groups[dialogId].name : dialogId + " chat";
                string line = $"REPORT by {NameOf(aid)} ({aid}): {NameOf(m.uid)} ({m.uid}) in {where} [{dialogId}/{msgId}]: {(m.image != null ? "[image " + m.image + "]" : m.text)}";
                ModLog(line);
                PostSystem(StaffId, line);
                return null;
            }
        }

        // ------------------------------------------------------------------------------------------ groups

        static string? CleanName(string? name)
        {
            name = (name ?? "").Trim();
            if (name.Length == 0) return null;
            return name.Length > 32 ? name.Substring(0, 32) : name;
        }

        public static string? CreateGroup(string aid, string? name, IEnumerable<string> members)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var u = User(aid);
                var list = members.Where(m => m != aid && u.friends.Contains(m)).Distinct().ToList();
                if (list.Count == 0) return "Pick at least one friend.";
                if (list.Count + 1 > Cfg.GroupMaxMembers) return $"A group chat has at most {Cfg.GroupMaxMembers} members.";
                var g = new GroupChat { _id = "g" + NewId(), name = CleanName(name) ?? (NameOf(aid) + "'s group"), owner = aid };
                g.members.Add(aid);
                g.members.AddRange(list);
                shared.groups[g._id] = g;
                Post(g._id, new ChatMessage { _id = NewId(), uid = SystemId, type = TypeSystem, dt = Now, text = $"{NameOf(aid)} created the group chat \"{g.name}\"" }, aid);
                SaveShared("groups");
                State(aid, g._id, TypeGroup).readSeq = g.seq; // the creator has read the creation line
                SaveUser(aid);
                foreach (var m in list) PushSimple(m, "chat_message", g._id, $"{NameOf(aid)} added you to \"{g.name}\"");
                return null;
            }
        }

        public static string? GroupInvite(string aid, string groupId, string uid)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (!shared.groups.TryGetValue(groupId, out var g)) return "Group chat not found."; if (g.clan) return "This is a clan chat: its members follow the clan (CLANS).";
                if (g.owner != aid) return "Only the owner can add members.";
                if (!User(aid).friends.Contains(uid)) return "You can add only your friends.";
                if (g.members.Contains(uid)) return "Already a member.";
                if (g.members.Count >= Cfg.GroupMaxMembers) return $"A group chat has at most {Cfg.GroupMaxMembers} members.";
                g.members.Add(uid);
                Post(groupId, new ChatMessage { _id = NewId(), uid = SystemId, type = TypeSystem, dt = Now, text = $"{NameOf(aid)} added {NameOf(uid)}" }, aid);
                SaveShared("groups");
                PushSimple(uid, "chat_message", groupId, $"{NameOf(aid)} added you to \"{g.name}\"");
                return null;
            }
        }

        public static string? GroupKick(string aid, string groupId, string uid)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (!shared.groups.TryGetValue(groupId, out var g)) return "Group chat not found."; if (g.clan) return "This is a clan chat: its members follow the clan (CLANS).";
                if (g.owner != aid && !IsStaff(aid)) return "Only the owner can remove members.";
                if (uid == g.owner) return "The owner cannot be removed.";
                if (!g.members.Remove(uid)) return "Not a member.";
                Post(groupId, new ChatMessage { _id = NewId(), uid = SystemId, type = TypeSystem, dt = Now, text = $"{NameOf(aid)} removed {NameOf(uid)}" }, aid);
                SaveShared("groups");
                if (g.owner != aid) ModLog($"GROUP KICK {NameOf(uid)} from {g.name} ({groupId}) by {NameOf(aid)} ({aid})");
                return null;
            }
        }

        public static string? GroupRename(string aid, string groupId, string? name)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (!shared.groups.TryGetValue(groupId, out var g)) return "Group chat not found."; if (g.clan) return "This is a clan chat: its members follow the clan (CLANS).";
                if (g.owner != aid && !IsStaff(aid)) return "Only the owner can rename the group chat.";
                string? clean = CleanName(name);
                if (clean == null) return "Enter a name.";
                g.name = clean;
                Post(groupId, new ChatMessage { _id = NewId(), uid = SystemId, type = TypeSystem, dt = Now, text = $"{NameOf(aid)} renamed the chat to \"{clean}\"" }, aid);
                SaveShared("groups");
                return null;
            }
        }

        public static string? GroupLeave(string aid, string groupId)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (!shared.groups.TryGetValue(groupId, out var g)) return "Group chat not found."; if (g.clan) return "This is a clan chat: its members follow the clan (CLANS).";
                if (!g.members.Remove(aid)) return "You are not in this group chat.";
                if (g.members.Count == 0) shared.groups.Remove(groupId);
                else
                {
                    if (g.owner == aid) g.owner = g.members[0];
                    Post(groupId, new ChatMessage { _id = NewId(), uid = SystemId, type = TypeSystem, dt = Now, text = $"{NameOf(aid)} left" }, aid);
                }
                SaveShared("groups");
                User(aid).dialogues.Remove(groupId);
                SaveUser(aid);
                return null;
            }
        }

        // ------------------------------------------------------------------------------------------ friends

        public class FriendsDto
        {
            public List<MemberDto> friends = new();
            public List<MemberDto> requestsIn = new();
            public List<MemberDto> requestsOut = new();
            public List<MemberDto> ignore = new();
        }

        public static string Friends(string aid)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var u = User(aid);
                var dto = new FriendsDto
                {
                    friends = u.friends.Select(Member).OrderByDescending(m => m.online).ThenBy(m => m.name).ToList(),
                    requestsIn = u.requestsIn.Select(r => Member(r.uid)).ToList(),
                    requestsOut = u.requestsOut.Select(r => Member(r.uid)).ToList(),
                    ignore = u.ignore.Select(Member).ToList()
                };
                return Json(dto);
            }
        }

        /// <summary>Players whose nickname starts with the text (friend search), at most 20.</summary>
        public static string Search(string aid, string text)
        {
            lock (Gate)
            {
                text = (text ?? "").Trim();
                var list = new List<MemberDto>();
                if (text.Length >= 2)
                    foreach (var id in CharacterController.AidsWithNicknamePrefix(text, 21))
                    {
                        if (id == aid) continue;
                        list.Add(Member(id));
                        if (list.Count >= 20) break;
                    }
                return Json(list);
            }
        }

        public static string? RequestFriend(string aid, string target)
        {
            lock (Gate)
            {
                EnsureLoaded();
                string? to = IsAccount(target) ? target : FindByName(target);
                if (to == null) return "No player called " + target + ".";
                if (to == aid) return "You cannot add yourself.";
                var me = User(aid);
                var them = User(to);
                if (me.friends.Contains(to)) return "Already friends.";
                if (them.ignore.Contains(aid)) return "This player does not accept requests from you.";
                if (me.friends.Count >= Cfg.MaxFriends) return "Your friend list is full.";
                // they asked first: accept
                if (me.requestsIn.Any(r => r.uid == to)) return FriendAcceptLocked(aid, to);
                if (me.requestsOut.Any(r => r.uid == to)) return "Request already sent.";
                me.requestsOut.Add(new FriendRequest { uid = to, dt = Now });
                them.requestsIn.Add(new FriendRequest { uid = aid, dt = Now });
                SaveUser(aid);
                SaveUser(to);
                PushSimple(to, "chat_friend", aid, NameOf(aid) + " wants to be your friend");
                return null;
            }
        }

        static string? FriendAcceptLocked(string aid, string from)
        {
            var me = User(aid);
            var them = User(from);
            if (!me.requestsIn.Any(r => r.uid == from)) return "No request from this player.";
            me.requestsIn.RemoveAll(r => r.uid == from);
            them.requestsOut.RemoveAll(r => r.uid == aid);
            me.requestsOut.RemoveAll(r => r.uid == from);
            them.requestsIn.RemoveAll(r => r.uid == aid);
            if (!me.friends.Contains(from)) me.friends.Add(from);
            if (!them.friends.Contains(aid)) them.friends.Add(aid);
            SaveUser(aid);
            SaveUser(from);
            PushSimple(from, "chat_friend", aid, NameOf(aid) + " accepted your friend request");
            return null;
        }

        public static string? FriendAccept(string aid, string from)
        {
            lock (Gate) { EnsureLoaded(); return FriendAcceptLocked(aid, from); }
        }

        public static string? FriendDecline(string aid, string from)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var me = User(aid);
                if (me.requestsIn.RemoveAll(r => r.uid == from) == 0) return "No request from this player.";
                User(from).requestsOut.RemoveAll(r => r.uid == aid);
                SaveUser(aid);
                SaveUser(from);
                return null;
            }
        }

        public static string? FriendCancel(string aid, string to)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (User(aid).requestsOut.RemoveAll(r => r.uid == to) == 0) return "No request to this player.";
                User(to).requestsIn.RemoveAll(r => r.uid == aid);
                SaveUser(aid);
                SaveUser(to);
                return null;
            }
        }

        public static string? FriendRemove(string aid, string friend)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (!User(aid).friends.Remove(friend)) return "Not in your friend list.";
                User(friend).friends.Remove(aid);
                SaveUser(aid);
                SaveUser(friend);
                return null;
            }
        }

        public static string? Ignore(string aid, string uid, bool on)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (!IsAccount(uid) || uid == aid) return "No such player.";
                var u = User(aid);
                if (on)
                {
                    if (!u.ignore.Contains(uid)) u.ignore.Add(uid);
                    u.requestsIn.RemoveAll(r => r.uid == uid);
                    User(uid).requestsOut.RemoveAll(r => r.uid == aid);
                    SaveUser(uid);
                }
                else u.ignore.Remove(uid);
                SaveUser(aid);
                return null;
            }
        }

        // ------------------------------------------------------------------------------------------ mail with items

        static List<ChatItemInfo> Info(List<Character.Item> items, string parentId)
        {
            return items.Where(i => i.ParentId == parentId).Select(i => new ChatItemInfo { tpl = i.Tpl, count = Math.Max(1, i.Upd?.StackObjectsCount ?? 1) }).ToList();
        }

        /// <summary>A trader message with items attached (quest rewards). <paramref name="items"/> are root trees with
        /// fresh ids; roots get the message as parent.</summary>
        public static void SendTraderMail(string aid, string traderId, string text, List<Character.Item> items, int type = TypeQuestSuccess, string? questId = null)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var m = new ChatMessage { _id = NewId(), uid = traderId, type = type, dt = Now, text = text ?? "", questId = questId };
                var roots = new HashSet<string>(items.Select(i => i.Id));
                foreach (var it in items)
                    if (it.ParentId == null || !roots.Contains(it.ParentId))
                    {
                        it.ParentId = m._id;
                        it.SlotId = "main";
                        it.Location = null;
                    }
                if (items.Count > 0)
                {
                    m.items = items;
                    m.itemsInfo = Info(items, m._id);
                }
                var d = State(aid, traderId, TypeTrader);
                m.seq = ++d.seq;
                d.messages.Add(m);
                Trim(d.messages, Math.Max(20, Cfg.DialogueHistory));
                SaveUser(aid);
                Push(aid, items.Count > 0 ? "chat_attachment" : "chat_message", traderId, m);
                Debug.PrintInfo($"Mail from {NameOf(traderId)} to {NameOf(aid)}: {items.Count} item(s)", "CHAT");
            }
        }

        /// <summary>items/moving "MailReceive" {dialogId, msgId} (msgId empty = every message of the dialogue with
        /// items). 0.5.0 (2026-12-01, user: "how 0.8 does it, with a separate Stash that you can drag items from"): the
        /// attachments go into the player's transfer stash (Inventory.MailTransfer, 10 x 10), as many item trees as fit;
        /// the client opens it beside the stash. The rest stays in the message (RECEIVE again). Items still in the transfer
        /// stash when it closes go back to their message (CloseTransfer), with its time limit.</summary>
        public static void Receive(string aid, JToken action, ItemController.MoveItems result)
        {
            var ch = CharacterController.GetCharacter(aid);
            string dialogId = action["dialogId"]?.ToString() ?? "";
            string msgId = action["msgId"]?.ToString() ?? "";
            if (ch == null) { ItemController.Fail(228, "No character"); return; }
            lock (Gate)
            {
                EnsureLoaded();
                var u = User(aid);
                // 2026-12-01: group chats hold one shared copy; the first member to receive takes the items
                bool group = KindOf(dialogId) == Kind.Group;
                List<ChatMessage>? all;
                if (group)
                {
                    all = MessagesFor(aid, dialogId, out string? groupError);
                    if (all == null || !shared.groups[dialogId].members.Contains(aid)) { ItemController.Fail(228, groupError ?? "You are not in this group chat."); return; }
                }
                else
                {
                    if (!u.dialogues.TryGetValue(dialogId, out var state)) { ItemController.Fail(228, "Dialogue not found"); return; }
                    all = state.messages;
                }
                var messages = all.Where(m => HasItems(m) && (msgId.Length == 0 || m._id == msgId)).ToList();
                if (messages.Count == 0)
                {
                    var taken = group ? all.FirstOrDefault(m => m._id == msgId && m.collected && !string.IsNullOrEmpty(m.collectedBy)) : null;
                    bool expired = all.Any(m => Expired(m) && (msgId.Length == 0 || m._id == msgId));
                    ItemController.Fail(228, taken != null ? NameOf(taken.collectedBy!) + " took these items already." : expired ? "These items have expired." : "Nothing to receive");
                    return;
                }
                InventoryHelper.EnsureMailTransfer(ch);
                string? transferId = ch.Inventory.MailTransfer;
                if (!string.IsNullOrEmpty(transferId))
                {
                    int placed = 0;
                    bool full = false;
                    foreach (var m in messages)
                    {
                        foreach (var root in m.items!.Where(i => i.ParentId == m._id).ToList())
                        {
                            var tree = InventoryHelper.CloneTree(m.items!, root.Id);
                            var added = new List<Character.Item>();
                            if (!InventoryHelper.PlaceIn(ch, transferId!, tree, added)) { full = true; break; }
                            // the message keeps what did not fit
                            var ids = SubtreeIds(m.items!, root.Id);
                            m.items!.RemoveAll(i => ids.Contains(i.Id));
                            u.transfer[tree[0].Id] = new TransferRef { dialogId = dialogId, msgId = m._id };
                            result.items.@new.AddRange(added);
                            placed++;
                        }
                        if (!m.items!.Any())
                        {
                            m.collected = true;
                            m.collectedBy = aid;
                            m.items = null;
                        }
                        if (full) break;
                    }
                    if (placed == 0)
                    {
                        ItemController.Fail(228, "The received items window is full: take the items there first.");
                        return;
                    }
                    BumpRev(dialogId, aid);
                    SaveUser(aid);
                    Debug.PrintInfo($"{NameOf(aid)} opened {placed} received item(s) from {NameOf(dialogId)}" + (full ? " (window full, the rest stays in the message)" : ""), "CHAT");
                    return;
                }
                // (no transfer stash: straight into the stash, as before)
                int got = 0;
                foreach (var m in messages)
                {
                    var added = new List<Character.Item>();
                    var changed = new List<Character.Item>();
                    var stackBefore = new Dictionary<Character.Item, int?>();
                    bool ok = true;
                    foreach (var root in m.items!.Where(i => i.ParentId == m._id).ToList())
                    {
                        bool hasChildren = m.items!.Any(i => i.ParentId == root.Id);
                        int max = InventoryHelper.StackMax(root.Tpl);
                        if (max > 1 && !hasChildren)
                        {
                            foreach (var it in ch.Inventory.Items.Where(i => i != null && i.Tpl == root.Tpl && i.ParentId == ch.Inventory.Stash))
                                if (!stackBefore.ContainsKey(it)) stackBefore[it] = it.Upd?.StackObjectsCount;
                            if (InventoryHelper.AddStackable(ch, root.Tpl, Math.Max(1, root.Upd?.StackObjectsCount ?? 1), changed, added) > 0) { ok = false; break; }
                            continue;
                        }
                        var tree = InventoryHelper.CloneTree(m.items!, root.Id);
                        if (!InventoryHelper.PlaceInStash(ch, tree, added)) { ok = false; break; }
                    }
                    if (!ok)
                    {
                        foreach (var it in added) ch.Inventory.Items.Remove(it);
                        foreach (var kv in stackBefore) if (kv.Key.Upd != null) kv.Key.Upd.StackObjectsCount = kv.Value;
                        ItemController.Fail(228, got > 0 ? "Not enough room in the stash for the rest" : "Not enough room in the stash");
                        break;
                    }
                    m.collected = true;
                    m.collectedBy = aid;
                    m.items = null;
                    result.items.@new.AddRange(added);
                    foreach (var c in changed) if (!result.items.change.Contains(c) && !added.Contains(c)) result.items.change.Add(c);
                    got++;
                }
                if (got > 0)
                {
                    BumpRev(dialogId, aid);
                    SaveUser(aid);
                    Debug.PrintInfo($"{NameOf(aid)} received the items of {got} message(s) from {NameOf(dialogId)}", "CHAT");
                }
            }
        }

        /// <summary>The ids of an item and everything under it in a flat item list (original ids).</summary>
        static HashSet<string> SubtreeIds(List<Character.Item> items, string rootId)
        {
            var ids = new HashSet<string> { rootId };
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (var it in items)
                    if (it.ParentId != null && ids.Contains(it.ParentId) && ids.Add(it.Id)) grew = true;
            }
            return ids;
        }

        /// <summary>items/moving "MailTransferClose": the received items window closed; what is still in the transfer
        /// stash goes back to its message (removed from the inventory: items.del).</summary>
        public static void CloseTransfer(string aid, ItemController.MoveItems result)
        {
            var ch = CharacterController.GetCharacter(aid);
            if (ch == null) { ItemController.Fail(228, "No character"); return; }
            ReturnTransfer(aid, ch, result);
        }

        /// <summary>Puts the item trees in the transfer stash back into the messages they came from (expired ones are
        /// dropped; items without a known message stay). Returns how many trees were taken out.</summary>
        public static int ReturnTransfer(string aid, Character.Base ch, ItemController.MoveItems? result)
        {
            string? transferId = ch.Inventory?.MailTransfer;
            if (string.IsNullOrEmpty(transferId) || ch.Inventory.Items == null) return 0;
            lock (Gate)
            {
                EnsureLoaded();
                var u = User(aid);
                int moved = 0;
                foreach (var root in ch.Inventory.Items.Where(i => i != null && i.ParentId == transferId).ToList())
                {
                    if (!u.transfer.TryGetValue(root.Id, out var from)) continue;
                    var tree = InventoryHelper.GetTree(ch, root.Id);
                    foreach (var part in tree) ch.Inventory.Items.Remove(part);
                    if (result != null) result.items.del.Add(root);
                    u.transfer.Remove(root.Id);
                    moved++;
                    ChatMessage? m = null;
                    if (KindOf(from.dialogId) == Kind.Group) m = shared.groups[from.dialogId].messages.FirstOrDefault(x => x._id == from.msgId);
                    else if (u.dialogues.TryGetValue(from.dialogId, out var d)) m = d.messages.FirstOrDefault(x => x._id == from.msgId);
                    if (m == null || (Cfg.AttachmentHours > 0 && Now > m.dt + Cfg.AttachmentHours * 3600L))
                    {
                        Debug.PrintInfo($"{NameOf(aid)}: received item {root.Tpl} dropped (message gone or expired)", "CHAT");
                        continue;
                    }
                    var back = tree.Select(i => i).ToList();
                    back[0].ParentId = m._id;
                    back[0].SlotId = "main";
                    back[0].Location = null;
                    m.items ??= new List<Character.Item>();
                    m.items.AddRange(back);
                    m.collected = false;
                    m.collectedBy = null;
                    BumpRev(from.dialogId, aid);
                }
                // forget what the player took out
                var inTransfer = new HashSet<string>(ch.Inventory.Items.Where(i => i != null && i.ParentId == transferId).Select(i => i.Id));
                foreach (var key in u.transfer.Keys.Where(k => !inTransfer.Contains(k)).ToList()) u.transfer.Remove(key);
                if (moved > 0) SaveUser(aid);
                return moved;
            }
        }

        static bool UnderStash(Character.Base ch, Character.Item item, Dictionary<string, Character.Item> byId)
        {
            string stash = ch.Inventory?.Stash ?? "";
            string? parent = item.ParentId;
            for (int guard = 0; parent != null && guard < 64; guard++)
            {
                if (parent == stash) return true;
                parent = byId.TryGetValue(parent, out var p) ? p.ParentId : null;
            }
            return false;
        }

        /// <summary>items/moving "MailSend" {dialogId (receiver's account id), text, items: [{id, tpl, count}]}: the items
        /// (with their contents) leave the sender's stash and become the attachments of a private message, in one step.
        /// Refused in a raid, for items outside the stash (equipment, secured container), when an item changed
        /// (missing, other template or stack size), above sendItemsMax or within the cooldown. Logged.</summary>
        public static void SendItems(string aid, JToken action, ItemController.MoveItems result)
        {
            var ch = CharacterController.GetCharacter(aid);
            string to = action["dialogId"]?.ToString() ?? "";
            string text = (action["text"]?.ToString() ?? "").Trim();
            if (ch == null) { ItemController.Fail(228, "No character"); return; }
            lock (Gate)
            {
                EnsureLoaded();
                if (!Cfg.SendItems) { ItemController.Fail(228, "Sending items is off on this server."); return; }
                // 2026-12-01 (user: "You should be able to send items in group chats"): a group gets one shared copy
                bool group = KindOf(to) == Kind.Group;
                if (group)
                {
                    if (!shared.groups[to].members.Contains(aid)) { ItemController.Fail(228, "You are not in this group chat."); return; }
                }
                else if (!IsAccount(to) || to == aid) { ItemController.Fail(228, "Items can only be sent to another player or a group chat."); return; }
                string? refuse = CheckCanSend(aid, to, false);
                if (refuse != null) { ItemController.Fail(228, refuse); return; }
                if (!group && User(to).ignore.Contains(aid)) { ItemController.Fail(228, "This player does not accept your messages."); return; }
                if (InRaid(aid)) { ItemController.Fail(228, "You cannot send items during a raid."); return; }
                var me = User(aid);
                if (Now - me.lastItemSend < Cfg.SendItemsCooldownSeconds) { ItemController.Fail(228, $"Wait {Cfg.SendItemsCooldownSeconds - (Now - me.lastItemSend)} s before sending items again."); return; }
                var wanted = (action["items"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
                if (wanted.Count == 0) { ItemController.Fail(228, "No items picked."); return; }
                if (wanted.Count > Cfg.SendItemsMax) { ItemController.Fail(228, $"At most {Cfg.SendItemsMax} items per message."); return; }
                var byId = ch.Inventory.Items.Where(i => i?.Id != null).GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
                var roots = new List<Character.Item>();
                foreach (var w in wanted)
                {
                    string id = w["id"]?.ToString() ?? "";
                    if (!byId.TryGetValue(id, out var item)) { ItemController.Fail(228, "An item changed or is gone; pick again."); return; }
                    if (w["tpl"] != null && w["tpl"]!.ToString() != item.Tpl) { ItemController.Fail(228, "An item changed; pick again."); return; }
                    int count = Math.Max(1, item.Upd?.StackObjectsCount ?? 1);
                    if (w["count"] != null && w["count"]!.Value<int>() != count) { ItemController.Fail(228, "A stack changed; pick again."); return; }
                    if (!UnderStash(ch, item, byId)) { ItemController.Fail(228, "Only items in the stash can be sent."); return; }
                    if (roots.Any(r => r.Id == item.Id)) continue;
                    roots.Add(item);
                }
                // an item inside another picked item is sent with it
                roots = roots.Where(r => !roots.Any(o => o != r && InventoryHelper.GetTree(ch, o.Id).Any(t => t.Id == r.Id))).ToList();
                var m = new ChatMessage { _id = NewId(), uid = aid, type = TypeWithItems, dt = Now, text = text.Length > Cfg.MaxLength ? text.Substring(0, Cfg.MaxLength) : text };
                var attached = new List<Character.Item>();
                foreach (var root in roots)
                {
                    var tree = InventoryHelper.GetTree(ch, root.Id);
                    foreach (var part in tree)
                    {
                        ch.Inventory.Items.Remove(part);
                        result.items.change.Remove(part);
                        result.items.del.Add(part);
                    }
                    var copy = InventoryHelper.CloneTree(tree, root.Id);
                    copy[0].ParentId = m._id;
                    copy[0].SlotId = "main";
                    copy[0].Location = null;
                    attached.AddRange(copy);
                }
                m.items = attached;
                m.itemsInfo = Info(attached, m._id);
                me.lastItemSend = Now;
                LastSend[aid] = DateTime.UtcNow;
                string list = string.Join(", ", m.itemsInfo.Select(i => $"{i.count} x {InventoryHelper.GetTemplate(i.tpl)?.Name ?? i.tpl}"));
                if (group)
                {
                    Post(to, m, aid);
                    ModLog($"ITEMS {NameOf(aid)} ({aid}) -> group {shared.groups[to].name} ({to}): {list} [{m._id}]");
                    return;
                }
                var senderCopy = Clone(m);
                senderCopy.collected = true;
                PostPrivate(aid, to, m, TypeUser, senderCopy);
                ModLog($"ITEMS {NameOf(aid)} ({aid}) -> {NameOf(to)} ({to}): {list} [{m._id}]");
            }
        }
    }
}
