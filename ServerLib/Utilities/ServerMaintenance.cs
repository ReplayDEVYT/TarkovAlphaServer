using ServerLib.Controllers;
using System.Diagnostics;

namespace ServerLib.Utilities
{
    /// <summary>
    /// 0.5.0 (2026-12-01): background housekeeping of the backend, started with the HTTP server: every minute the session
    /// file is written (last-used times), every 5 minutes characters idle for 30 minutes are saved and unloaded
    /// (CharacterController.UnloadIdle) and a memory line is logged:
    /// "[MEMORY] working set N MB, GC heap N MB, characters loaded N/N, accounts N, sessions N".
    /// </summary>
    public static class ServerMaintenance
    {
        public const int CharacterIdleMinutes = 30;
        static Timer? timer;
        static int ticks;
        static int running;

        public static void Start()
        {
            if (timer != null) return;
            timer = new Timer(_ => Tick(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            MemoryLine();
        }

        public static void Stop()
        {
            timer?.Dispose();
            timer = null;
            try { SessionController.Flush(); } catch (Exception) { }
        }

        static void Tick()
        {
            if (Interlocked.Exchange(ref running, 1) == 1) return;
            try
            {
                SessionController.Flush();
                ServerEvents.RaiseTick(); // 2026-12-06: modding API v2
                if (++ticks % 5 == 0)
                {
                    int unloaded = CharacterController.UnloadIdle(CharacterIdleMinutes);
                    if (unloaded > 0)
                        Debug.PrintInfo($"Unloaded {unloaded} idle character(s) (saved first)", "MEMORY");
                    MemoryLine();
                }
            }
            catch (Exception ex)
            {
                Debug.PrintWarn("Maintenance failed: " + ex.Message, "MEMORY");
            }
            finally
            {
                Interlocked.Exchange(ref running, 0);
            }
        }

        public static void MemoryLine()
        {
            long workingSet;
            using (var p = Process.GetCurrentProcess()) workingSet = p.WorkingSet64;
            long heap = GC.GetTotalMemory(false);
            Debug.PrintInfo($"working set {workingSet / 1048576} MB, GC heap {heap / 1048576} MB, characters loaded " +
                $"{CharacterController.Characters.Count}/{CharacterController.IndexedCount}, accounts {AccountController.Accounts.Count}, " +
                $"sessions {SessionController.Count}", "MEMORY");
        }
    }
}
