using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Utilities;
using ServerLib.Web;

namespace ServerLib.Controllers
{
    /// <summary>
    /// Discord status message for a public server (added 2026-11-29): one message in a channel, posted through a webhook
    /// (server.json "discord.webhookUrl") and edited every updateSeconds: online, players online, matches with their map
    /// and player count, and a leaderboard (highest level, most kills). The message id is kept in discord_status.json
    /// next to server.json's folder (Files/configs/), so a restart edits the same message; a deleted message is posted
    /// again. On shutdown the message says Offline.
    /// </summary>
    public static class DiscordStatus
    {
        const string StateFile = "Files/configs/discord_status.json";
        static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
        static Timer? timer;
        static string? messageId;
        static int busy;
        static readonly DateTime StartedUtc = DateTime.UtcNow;

        static Json.ServerConfig.Base.DiscordConfig? Cfg => ConfigController.Configs.Server?.Discord;

        static string Url => (Cfg?.WebhookUrl ?? "").Trim();

        public static void Start()
        {
            if (Url == "")
                return;
            if (!Url.StartsWith("https://discord.com/api/webhooks/") && !Url.StartsWith("https://discordapp.com/api/webhooks/"))
            {
                Debug.PrintWarn("discord.webhookUrl is not a Discord webhook URL; no status message", "Discord");
                return;
            }
            LoadState();
            int seconds = Math.Max(15, Cfg!.UpdateSeconds);
            timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(seconds));
            Debug.PrintInfo($"Status message every {seconds} s", "Discord");
        }

        /// <summary>Last update: the message says Offline (waits a few seconds at most).</summary>
        public static void Stop()
        {
            if (timer == null)
                return;
            timer.Dispose();
            timer = null;
            try
            {
                Send(Build(false)).Wait(TimeSpan.FromSeconds(8));
            }
            catch (Exception)
            {
                // shutting down: nothing to do about it
            }
        }

        static void Tick()
        {
            if (Interlocked.Exchange(ref busy, 1) == 1)
                return;
            try
            {
                Send(Build(true)).Wait();
            }
            catch (Exception e)
            {
                Debug.PrintWarn("Status update failed: " + (e.InnerException ?? e).Message, "Discord");
            }
            finally
            {
                Interlocked.Exchange(ref busy, 0);
            }
        }

        static void LoadState()
        {
            try
            {
                if (!File.Exists(StateFile))
                    return;
                var state = JObject.Parse(File.ReadAllText(StateFile));
                // a message belongs to the webhook that posted it
                if ((string?)state["webhook"] == WebhookId())
                    messageId = (string?)state["messageId"];
            }
            catch (Exception)
            {
                messageId = null;
            }
        }

        static void SaveState()
        {
            try
            {
                File.WriteAllText(StateFile, JsonConvert.SerializeObject(new { webhook = WebhookId(), messageId }));
            }
            catch (Exception e)
            {
                Debug.PrintWarn("Cannot save " + StateFile + ": " + e.Message, "Discord");
            }
        }

        /// <summary>The webhook's numeric id (never the token, which stays in server.json only).</summary>
        static string WebhookId()
        {
            var parts = Url.Split('/', StringSplitOptions.RemoveEmptyEntries);
            int i = Array.IndexOf(parts, "webhooks");
            return i >= 0 && i + 1 < parts.Length ? parts[i + 1] : "";
        }

        static async Task Send(object payload)
        {
            string url = Url.Split('?')[0].TrimEnd('/');
            string body = JsonConvert.SerializeObject(payload);
            if (messageId != null)
            {
                var patch = new HttpRequestMessage(HttpMethod.Patch, url + "/messages/" + messageId)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                var rsp = await Http.SendAsync(patch);
                if (rsp.IsSuccessStatusCode)
                    return;
                if ((int)rsp.StatusCode != 404)
                {
                    Debug.PrintWarn($"Editing the status message: HTTP {(int)rsp.StatusCode}", "Discord");
                    return;
                }
                messageId = null; // deleted in Discord: post a new one
            }
            var post = await Http.PostAsync(url + "?wait=true", new StringContent(body, Encoding.UTF8, "application/json"));
            string text = await post.Content.ReadAsStringAsync();
            if (!post.IsSuccessStatusCode)
            {
                Debug.PrintWarn($"Posting the status message: HTTP {(int)post.StatusCode}", "Discord");
                return;
            }
            messageId = (string?)JObject.Parse(text)["id"];
            SaveState();
            Debug.PrintInfo("Status message posted", "Discord");
        }

        static string MapName(string? location)
        {
            switch ((location ?? "").ToLowerInvariant())
            {
                case "bigmap": return "Customs";
                case "factory4": return "Factory";
                case "factory4_day": return "Factory";
                case "woods": return "Woods";
                case "hvh": return "HvH";
                default: return string.IsNullOrEmpty(location) ? "?" : location!;
            }
        }

        static string Clean(string? text)
        {
            // nicknames are player input: no mentions, no markdown
            var sb = new StringBuilder();
            foreach (char c in text ?? "")
                sb.Append("*_`~|>@#\\[]()".IndexOf(c) >= 0 ? ' ' : c);
            string s = sb.ToString().Trim();
            return s == "" ? "?" : (s.Length > 24 ? s.Substring(0, 24) : s);
        }

        static long Kills(Json.Classes.Character.Base c, out long pmc)
        {
            long total = 0;
            pmc = 0;
            var items = c.Stats?.OverallCounters?.Items;
            if (items == null)
                return 0;
            foreach (var item in items)
            {
                if (item?.Key == null || item.Key.Length != 1)
                    continue;
                string k = item.Key[0];
                // every kill is counted once in one level band (KilledLevel0010 ... KilledLevel100)
                if (k.StartsWith("KilledLevel"))
                    total += item.Value;
                else if (k == "KilledBear" || k == "KilledUsec")
                    pmc += item.Value;
            }
            return total;
        }

        static object Build(bool online)
        {
            var cfg = Cfg ?? new Json.ServerConfig.Base.DiscordConfig();
            string? name = ConfigController.Configs.Server?.Name;
            if (string.IsNullOrWhiteSpace(name))
                name = "EFT Alpha server";
            var embeds = new List<object>();
            var fields = new List<object>();
            string description;
            if (online)
            {
                int players = ClientServerInfo.ActivePlayers();
                List<MatchController.MatchData> matches;
                try { matches = MatchController.Snapshot(); }
                catch (Exception) { matches = new(); }
                int started = matches.Count(m => m.IsStarted);
                int waiting = matches.Count - started;
                int inRaid = matches.Where(m => m.IsStarted).Sum(m => m.Users?.Count ?? 0);
                TimeSpan up = DateTime.UtcNow - StartedUtc;
                description = "🟢 **Online**";
                fields.Add(new { name = "Players online", value = players.ToString(), inline = true });
                fields.Add(new { name = "In raid", value = inRaid.ToString(), inline = true });
                fields.Add(new { name = "Matches", value = started + " running, " + waiting + " waiting", inline = true });
                if (matches.Count > 0)
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    var lines = matches.OrderByDescending(m => m.IsStarted).Take(10).Select(m =>
                        "**" + MapName(m.Location) + "** · " + (m.Users?.Count ?? 0) + " player(s) · " +
                        (m.IsStarted ? (Math.Max(0, (now - m.StartedAt) / 60) + " min in") : "waiting to start"));
                    fields.Add(new { name = "Raids", value = string.Join("\n", lines), inline = false });
                }
                if (!string.IsNullOrWhiteSpace(cfg.Address))
                    fields.Add(new { name = "Address", value = "`" + cfg.Address.Replace("`", "") + "`", inline = false });
                fields.Add(new { name = "Up for", value = (int)up.TotalHours + " h " + up.Minutes + " min", inline = true });
            }
            else
            {
                description = "🔴 **Offline**";
            }
            embeds.Add(new
            {
                title = name,
                description,
                color = online ? 0x3BA55D : 0xED4245,
                fields,
                footer = new { text = "Version " + (ConfigController.Configs.Server?.Version ?? "?") + " · updated" },
                timestamp = DateTime.UtcNow.ToString("o")
            });
            if (cfg.Leaderboard)
            {
                var board = Leaderboard(cfg);
                if (board != null)
                    embeds.Add(board);
            }
            return new { content = "", embeds, allowed_mentions = new { parse = new string[0] } };
        }

        static object? Leaderboard(Json.ServerConfig.Base.DiscordConfig cfg)
        {
            List<Json.Classes.Character.Base> all;
            try
            {
                // Characters is changed by request threads: copy it, and skip this update if that collides
                // 0.5.0: SnapshotAll includes characters unloaded after 30 min idle (CharacterController.UnloadIdle)
                all = CharacterController.SnapshotAll();
                // 2026-12-03: each account under its main character (ProfilesController)
                all = all.Select(c => (c?.Aid != null ? ProfilesController.PublicCharacter(c.Aid) : null) ?? c).ToList();
            }
            catch (Exception)
            {
                return null;
            }
            var exclude = new HashSet<string>(cfg.LeaderboardExclude ?? new(), StringComparer.OrdinalIgnoreCase);
            var players = all.Where(c => c?.Info != null && !string.IsNullOrEmpty(c.Info.Nickname) && !exclude.Contains(c.Info.Nickname)).ToList();
            if (players.Count == 0)
                return null;
            int size = Math.Clamp(cfg.LeaderboardSize, 1, 25);
            string[] medal = { "🥇", "🥈", "🥉" };
            string Rank(int i) => i < 3 ? medal[i] : "`" + (i + 1) + ".`";
            var byLevel = players.Where(c => c.Info.Experience > 0).OrderByDescending(c => c.Info.Experience).ThenBy(c => c.Info.Nickname).Take(size)
                .Select((c, i) => Rank(i) + " " + Clean(c.Info.Nickname) + " — level " + c.Info.Level).ToList();
            var byKills = players.Select(c => new { c, kills = Kills(c, out long pmc), pmc })
                .Where(x => x.kills > 0).OrderByDescending(x => x.kills).ThenByDescending(x => x.pmc).Take(size)
                .Select((x, i) => Rank(i) + " " + Clean(x.c.Info.Nickname) + " — " + x.kills + " kills (" + x.pmc + " PMC)").ToList();
            var fields = new List<object>
            {
                new { name = "Highest level", value = byLevel.Count > 0 ? string.Join("\n", byLevel) : "nobody yet", inline = true },
                new { name = "Most kills", value = byKills.Count > 0 ? string.Join("\n", byKills) : "nobody yet", inline = true }
            };
            return new { title = "🏆 Leaderboard", color = 0xF1C40F, fields };
        }
    }
}
