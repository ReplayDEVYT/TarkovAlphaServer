namespace ServerLib.Utilities
{
    /// <summary>
    /// 0.5.0 (2026-12-01): hooks shared between features so they don't call into each other directly.
    /// StaffNotice: moderation actions (ban/kick/mute/password reset), chat reports and server warnings; the chat
    /// (DialogueController) posts them as the SYSTEM bot in the staff room.
    ///
    /// Modding API v2 (2026-12-06): the server's events for mods (ServerApi.Events is this class). A handler that throws
    /// is logged and skipped; it never breaks the request that raised the event. Session ids are account ids.
    /// </summary>
    public static class ServerEvents
    {
        public static event Action<string>? StaffNotice;

        public static void RaiseStaffNotice(string text) => Raise("StaffNotice", StaffNotice, text);

        /// <summary>A player logged in (sessionId).</summary>
        public static event Action<string>? PlayerLogin;

        /// <summary>A player logged out from the game (sessionId); his profile was just saved.</summary>
        public static event Action<string>? PlayerLogout;

        /// <summary>A new character was made (sessionId).</summary>
        public static event Action<string>? ProfileCreated;

        /// <summary>The game asked for its profile (sessionId): the menu is opening.</summary>
        public static event Action<string>? ProfileRequested;

        /// <summary>A raid result arrives (sessionId, exit status "Survived" / "Killed" / ..., online): before it is merged.</summary>
        public static event Action<string, string, bool>? RaidEnding;

        /// <summary>A raid result was saved (sessionId, exit status, online).</summary>
        public static event Action<string, string, bool>? RaidEnded;

        /// <summary>A player queued for an online raid (sessionId, location id).</summary>
        public static event Action<string, string>? RaidJoining;

        /// <summary>An online match started (match id, location id).</summary>
        public static event Action<string, string>? MatchStarted;

        /// <summary>An online match ended (match id).</summary>
        public static event Action<string>? MatchEnded;

        /// <summary>A trade went through (sessionId, trader id, true = bought / false = sold, roubles of trade).</summary>
        public static event Action<string, string, bool, long>? TraderTrade;

        /// <summary>A quest changed status (sessionId, quest id, "Started" / "Success" / "Fail").</summary>
        public static event Action<string, string, string>? QuestStatus;

        /// <summary>An inventory action of items/moving is handled (sessionId, action name e.g. "Move", "Remove",
        /// "TradingConfirm"); raised before the server applies it.</summary>
        public static event Action<string, string>? ItemsAction;

        /// <summary>Once a minute (server maintenance).</summary>
        public static event Action? Tick;

        public static void RaisePlayerLogin(string sessionId) => Raise("PlayerLogin", PlayerLogin, sessionId);
        public static void RaisePlayerLogout(string sessionId) => Raise("PlayerLogout", PlayerLogout, sessionId);
        public static void RaiseProfileCreated(string sessionId) => Raise("ProfileCreated", ProfileCreated, sessionId);
        public static void RaiseProfileRequested(string sessionId) => Raise("ProfileRequested", ProfileRequested, sessionId);
        public static void RaiseRaidEnding(string sessionId, string status, bool online) => Raise("RaidEnding", RaidEnding, sessionId, status, online);
        public static void RaiseRaidEnded(string sessionId, string status, bool online) => Raise("RaidEnded", RaidEnded, sessionId, status, online);
        public static void RaiseRaidJoining(string sessionId, string location) => Raise("RaidJoining", RaidJoining, sessionId, location);
        public static void RaiseMatchStarted(string matchId, string location) => Raise("MatchStarted", MatchStarted, matchId, location);
        public static void RaiseMatchEnded(string matchId) => Raise("MatchEnded", MatchEnded, matchId);
        public static void RaiseTraderTrade(string sessionId, string traderId, bool bought, long roubles) => Raise("TraderTrade", TraderTrade, sessionId, traderId, bought, roubles);
        public static void RaiseQuestStatus(string sessionId, string questId, string status) => Raise("QuestStatus", QuestStatus, sessionId, questId, status);
        public static void RaiseItemsAction(string sessionId, string action) => Raise("ItemsAction", ItemsAction, sessionId, action);
        public static void RaiseTick() => Raise("Tick", Tick);

        /// <summary>Calls each handler on its own: one that throws is logged and the others still run.</summary>
        static void Raise(string name, Delegate? handlers, params object[] args)
        {
            if (handlers == null) return;
            foreach (var handler in handlers.GetInvocationList())
            {
                try
                {
                    handler.DynamicInvoke(args);
                }
                catch (Exception e)
                {
                    var inner = e is System.Reflection.TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                    Debug.PrintWarn($"{name} handler {handler.Method.DeclaringType?.Name}.{handler.Method.Name} failed: {inner.Message}", "EVENTS");
                }
            }
        }
    }
}
