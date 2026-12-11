using Newtonsoft.Json.Linq;
using Debug = ServerLib.Utilities.Debug;

namespace ServerLib.Controllers
{
    /// <summary>
    /// 0.5.3 (2026-12-08; user: "a feature to stop the server after all matches are completed, shrinking the raid time to
    /// all of them down to 10 minutes"): console !updatestop [minutes] [text].
    ///   - every match (running or still waiting) gets the game-server action "endearly": its raid time left becomes at
    ///     most N minutes (10), and the players' raid timer reads "SERVER UPDATE: ENDING EARLY" (game server 1.4.2+,
    ///     EFT.Reconstruction.RaidServer.method_EndEarlyRecon; older game servers ignore it and run their full time);
    ///   - nobody can start or join a raid any more (MatchController.JoinMatch);
    ///   - every player online gets an alert notice (and the SYSTEM chat copy);
    ///   - when no match is left the server stops (as !stop) and the program exits; at the latest N + 5 minutes after the
    ///     command, whatever is still listed.
    /// !updatestop cancel: raids may start again and the server keeps running (raids already shortened stay short).
    /// </summary>
    public static class UpdateStopController
    {
        public const string Caption = "SERVER UPDATE: ENDING EARLY";

        public const string JoinRefusal = "The server restarts for an update once the running raids have ended. No new raids can be started until then; try again in a few minutes.";

        static volatile bool pending;
        static long deadline;
        static int generation;

        /// <summary>An update stop is under way: no raid can be started or joined.</summary>
        public static bool Pending => pending;

        /// <summary>Starts the update stop; returns what to tell the console.</summary>
        public static string Start(int minutes, string text)
        {
            minutes = Math.Clamp(minutes, 1, 120);
            int seconds = minutes * 60;
            bool again = pending;
            pending = true;
            deadline = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + seconds + 300;
            int gen = Interlocked.Increment(ref generation);
            int matches = MatchController.QueueForAll(new JObject
            {
                ["type"] = "endearly",
                ["seconds"] = seconds,
                ["caption"] = Caption
            });
            if (string.IsNullOrWhiteSpace(text))
                text = $"Server update: every raid ends within {minutes} minute{(minutes == 1 ? "" : "s")}, then the server restarts. New raids cannot be started until then.";
            int told = NotifierController.Notice(null, new JObject { ["type"] = "server_alert", ["text"] = text }, out int skipped);
            Debug.PrintInfo($"Update stop: {matches} match(es) end within {minutes} min; {told} player(s) told" +
                (skipped > 0 ? $", {skipped} on an older client not told" : ""), "UpdateStop");
            new Thread(() => Watch(gen)) { IsBackground = true, Name = "UpdateStop" }.Start();
            return (again ? "Update stop renewed: " : "Update stop: ") + $"{matches} match(es) end within {minutes} min, no new raids; " +
                $"the server stops when the last raid has ended (at the latest in {minutes + 5} min). {told} player(s) told." +
                (skipped > 0 ? $" {skipped} on an older client could not be told." : "");
        }

        public static string Cancel()
        {
            if (!pending) return "No update stop is under way.";
            pending = false;
            Interlocked.Increment(ref generation);
            Debug.PrintInfo("Update stop cancelled: raids can start again", "UpdateStop");
            return "Update stop cancelled: raids can be started again (raids already shortened keep their shorter time).";
        }

        static void Watch(int gen)
        {
            int lastCount = -1;
            while (pending && gen == Volatile.Read(ref generation))
            {
                Thread.Sleep(5000);
                if (!pending || gen != Volatile.Read(ref generation)) return;
                int count;
                try { count = MatchController.Snapshot().Count; }
                catch (Exception e) { Debug.PrintWarn("Match count failed: " + e.Message, "UpdateStop"); continue; }
                if (count != lastCount)
                {
                    lastCount = count;
                    if (count > 0) Debug.PrintInfo($"Update stop: waiting for {count} match(es) to end", "UpdateStop");
                }
                bool late = DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= deadline;
                if (count > 0 && !late) continue;
                Debug.PrintInfo(count == 0 ? "Update stop: every raid has ended; stopping the server"
                    : $"Update stop: {count} match(es) still listed after the time limit; stopping the server anyway", "UpdateStop");
                Thread.Sleep(3000); // the last raid's end/save requests finish
                try { ServerLibClass.Stop(); }
                catch (Exception e) { Debug.PrintWarn("Stop failed: " + e.Message, "UpdateStop"); }
                Environment.Exit(0);
            }
        }
    }
}
