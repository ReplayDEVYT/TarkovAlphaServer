using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Debug = ServerLib.Utilities.Debug;

namespace ServerLib.Controllers
{
    /// <summary>
    /// The game's notification channel (client GClass749): it long-polls GET http://&lt;server&gt;/push/notifier/get/&lt;channel&gt;
    /// (channel = the session id from /client/game/profile/select) and reads the answer as plain UTF-8 text, one JSON
    /// object per line, each with "type" and "EventId" (ping and channel_deleted are ignored by the client; trader_supply
    /// shows "{0} has restocked", ported from 0.1.0.1191). The answer must not come faster than every 0.5 s on average or
    /// the client stops polling, so a poll is held up to <see cref="HoldSeconds"/> until something is queued and then
    /// answered with a ping. Before 2026-11-19 the backend answered a wrapped {"err":0,...,"data":[]}, which the client
    /// could not parse, so it reset the channel on every poll.
    /// </summary>
    public static class NotifierController
    {
        /// <summary>
        /// How long an empty poll is held. Short since 2026-11-19 (was 10): a held poll kept one of the game's few
        /// connections to the backend busy all the time and the other requests queued behind it (felt as lag). Current
        /// clients wait 5 s between polls (GClass744.RepeatDelayRecon); 1 s also keeps older clients, which poll again at
        /// once, above the client's 0.5 s minimum average.
        /// </summary>
        public const int HoldSeconds = 1;

        /// <summary>Channels polled in the last few minutes get broadcasts.</summary>
        const int ChannelTtlSeconds = 300;

        sealed class Channel
        {
            public readonly Queue<string> Lines = new();
            public long LastPoll;
            /// <summary>The client sent X-Recon-Notices (client 0.4.2+): it reads server_* notices. An older client stops
            /// its notification manager on a type it does not know, so it never gets them.</summary>
            public bool Notices;
        }

        /// <summary>
        /// A server notice (console !notify / !softshutdown) for one channel (an account id) or, with null, every channel
        /// polled recently. Only clients that read notices get it; <paramref name="skipped"/> counts the others.
        /// Returns how many got it.
        /// </summary>
        public static int Notice(string? channelId, JObject message, out int skipped)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            List<Channel> targets;
            lock (Channels)
            {
                if (channelId != null)
                    targets = Channels.TryGetValue(channelId.ToLowerInvariant(), out var one) ? new List<Channel> { one } : new List<Channel>();
                else
                    targets = Channels.Values.ToList();
            }
            targets = targets.Where(c => now - Interlocked.Read(ref c.LastPoll) < ChannelTtlSeconds).ToList();
            int sent = 0;
            skipped = 0;
            foreach (var c in targets)
            {
                if (!c.Notices) { skipped++; continue; }
                lock (c) { c.Lines.Enqueue(Line((JObject)message.DeepClone())); Monitor.PulseAll(c); }
                sent++;
            }
            try { ChatAlert(channelId, message); }
            catch (Exception ex) { Debug.PrintWarn("SYSTEM chat copy of a notice: " + ex.Message, "NOTIFIER"); }
            return sent;
        }

        /// <summary>
        /// 0.5.0 (2026-12-01, user: "System should be able to message you with any alerts"): every notice is also a
        /// SYSTEM chat message (the player's system dialogue), so it stays readable after the pop-up: for one account, or
        /// for a broadcast every account whose chat client is connected.
        /// </summary>
        static void ChatAlert(string? channelId, JObject message)
        {
            string text = message["text"]?.ToString() ?? "";
            if (text.Length == 0) return;
            string title = message["title"]?.ToString() ?? "";
            string line = title.Length > 0 ? "[b]" + title + "[/b]\n" + text : text;
            List<string> accounts;
            if (channelId != null) accounts = new List<string> { channelId };
            else lock (ChatChannels) accounts = ChatChannels.Keys.ToList();
            foreach (var aid in accounts)
                if (CharacterController.IsKnown(aid)) DialogueController.PostSystem(aid, line);
        }

        // ---------------------------------------------------------------- 0.5.0 (2026-12-01): chat events

        /// <summary>Account id -> notifier channel of a client that reads chat events (it said hello with its channel,
        /// /client/chat/hello). Older clients stop their notification manager on an unknown type, so they never get them.</summary>
        static readonly Dictionary<string, string> ChatChannels = new();

        /// <summary>The client of this account reads chat_* events on this notifier channel.</summary>
        public static void ChatHello(string accountId, string? channelId)
        {
            if (string.IsNullOrEmpty(accountId)) return;
            // 2026-12-02: polls are filed under the account id the channel resolves to (token or account id; Web/Client.cs
            // PushNotifier -> Poll(aid)), so chat events go to that same key whatever channel string the client uses
            string channel = accountId;
            lock (ChatChannels) ChatChannels[accountId.ToLowerInvariant()] = channel.ToLowerInvariant();
            Get(channel.ToLowerInvariant());
        }

        /// <summary>A chat event (type chat_message / chat_mention / chat_friend / chat_attachment / chat_notice, flat
        /// string values: the client reads each line as Dictionary&lt;string, string&gt;) for an account's client, when that
        /// client said hello and polled recently. Returns whether it was queued.</summary>
        public static bool SendChat(string accountId, JObject message)
        {
            if (string.IsNullOrEmpty(accountId)) return false;
            string? channel;
            lock (ChatChannels)
                if (!ChatChannels.TryGetValue(accountId.ToLowerInvariant(), out channel)) return false;
            Channel? c;
            lock (Channels)
                if (!Channels.TryGetValue(channel, out c)) return false;
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Interlocked.Read(ref c.LastPoll) >= ChannelTtlSeconds) return false;
            lock (c) { c.Lines.Enqueue(Line(message)); Monitor.PulseAll(c); }
            return true;
        }

        /// <summary>Online for the chat: this account's chat client polled its notifier in the last 2 minutes.</summary>
        public static bool ChatOnline(string accountId)
        {
            if (string.IsNullOrEmpty(accountId)) return false;
            string? channel;
            lock (ChatChannels)
                if (!ChatChannels.TryGetValue(accountId.ToLowerInvariant(), out channel)) return false;
            Channel? c;
            lock (Channels)
                if (!Channels.TryGetValue(channel, out c)) return false;
            return DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Interlocked.Read(ref c.LastPoll) < 120;
        }

        static readonly Dictionary<string, Channel> Channels = new();
        static long eventId;

        static NotifierController()
        {
            // every held poll occupies a pool thread for up to HoldSeconds; without spare threads the pool grows slowly
            // and other requests would queue behind the polls
            ThreadPool.GetMinThreads(out int worker, out int io);
            ThreadPool.SetMinThreads(Math.Max(worker, 64), Math.Max(io, 64));
        }

        static Channel Get(string channelId)
        {
            lock (Channels)
            {
                if (!Channels.TryGetValue(channelId, out var c))
                    Channels[channelId] = c = new Channel();
                return c;
            }
        }

        static string Line(JObject message)
        {
            message["EventId"] = Interlocked.Increment(ref eventId).ToString();
            return message.ToString(Formatting.None);
        }

        /// <summary>Queues a notification for one channel (a session id).</summary>
        public static void Send(string channelId, JObject message)
        {
            var c = Get(channelId);
            lock (c) { c.Lines.Enqueue(Line(message)); Monitor.PulseAll(c); }
        }

        /// <summary>Queues a notification for every channel polled recently.</summary>
        public static void Broadcast(JObject message)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            List<Channel> targets;
            lock (Channels)
                targets = Channels.Values.Where(c => now - Interlocked.Read(ref c.LastPoll) < ChannelTtlSeconds).ToList();
            foreach (var c in targets)
                lock (c) { c.Lines.Enqueue(Line((JObject)message.DeepClone())); Monitor.PulseAll(c); }
        }

        /// <summary>One poll: the queued lines, or a ping after <see cref="HoldSeconds"/> without any.</summary>
        public static string Poll(string channelId, bool notices = false)
        {
            var c = Get(channelId);
            c.Notices = notices;
            Interlocked.Exchange(ref c.LastPoll, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            // restocks are found lazily (on access); look now so trader_supply goes out on time
            try { TraderStock.CheckAll(); }
            catch (Exception ex) { Debug.PrintWarn("restock check failed: " + ex.Message, "Notifier"); }
            var deadline = DateTime.UtcNow.AddSeconds(HoldSeconds);
            lock (c)
            {
                while (c.Lines.Count == 0)
                {
                    var left = deadline - DateTime.UtcNow;
                    if (left <= TimeSpan.Zero) break;
                    Monitor.Wait(c, left);
                }
                if (c.Lines.Count == 0)
                    return new JObject { ["type"] = "ping", ["EventId"] = "ping" }.ToString(Formatting.None);
                var lines = new List<string>();
                while (c.Lines.Count > 0) lines.Add(c.Lines.Dequeue());
                return string.Join("\n", lines);
            }
        }

        /// <summary>trader_supply for every recent channel (client GClass746: tid, name, surname, nickname).</summary>
        public static void TraderRestocked(string traderId)
        {
            // only traders the players can see (trader file "display" not false, working; there is no unlock
            // system yet): a hidden trader's restock was announced to everyone (user report 2026-11-23)
            if (!TraderVisible(traderId))
            {
                return;
            }
            var msg = new JObject { ["type"] = "trader_supply", ["tid"] = traderId };
            try
            {
                var path = Modding.GameFiles.PathOf("traders/" + traderId + ".json"); // 2026-12-06: or a mod's
                if (path != null)
                {
                    var t = JObject.Parse(File.ReadAllText(path));
                    var data = t["data"] as JObject ?? t;
                    foreach (var key in new[] { "name", "surname", "nickname" })
                        if (data[key] != null) msg[key] = data[key]!.ToString();
                }
            }
            catch (Exception) { }
            Broadcast(msg);
        }

        /// <summary>Listed for players: "display" not false in its trader file, an ObjectId id, "working" not false
        /// (0.5.0: TraderRegistry, was traderList.json).</summary>
        public static bool TraderVisible(string traderId)
        {
            try
            {
                return TraderRegistry.Visible(traderId);
            }
            catch (Exception)
            {
                return true;
            }
        }
    }
}
