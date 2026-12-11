using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using ServerLib.Json;
using Debug = ServerLib.Utilities.Debug;

namespace ServerLib.Controllers
{
    /// <summary>
    /// 0.5.0 (2026-12-01): mods, SPT-like layout. The mod's GUID is its folder name:
    /// <code>
    /// Mods/&lt;guid&gt;/mod.json     {guid, name, version, author, description, side: client|server|both, required,
    ///                            restart, configs: [{file, editableBy: player|admin|none, side: client|server}]}
    /// Mods/&lt;guid&gt;/client/      files for the player's BepInEx/plugins/&lt;guid&gt;/ (downloaded by the game)
    /// Mods/&lt;guid&gt;/server/      backend plugin DLLs (IPlugin), loaded at start by PluginLoader
    /// Mods/&lt;guid&gt;/gameserver/  BepInEx plugins for game servers: copied to the game server's BepInEx/plugins/&lt;guid&gt;/
    ///                            (gameserver/config/* goes to its BepInEx/config/ instead)
    /// Mods/&lt;guid&gt;/forced.json  client config values forced by admins [{file, section, key, value}]
    /// Mods/mods_state.json      admin choices per mod {guid: {enabled, required}} (missing = mod.json / enabled)
    /// </code>
    /// Admins install a mod by unzipping it into Mods/. Folders starting with '_' or '.' are not mods.
    /// Client config files ("side": "client") are BepInEx .cfg files in the player's BepInEx/config/; server config
    /// files are paths inside the mod folder (e.g. "gameserver/config/x.cfg", "server/settings.json").
    /// </summary>
    public static class ModController
    {
        public class ModConfigDef
        {
            [JsonProperty("file")] public string File { get; set; } = "";
            /// <summary>player | admin | none.</summary>
            [JsonProperty("editableBy")] public string EditableBy { get; set; } = "none";
            /// <summary>client | server; empty = client for .cfg files of client mods, else server.</summary>
            [JsonProperty("side", NullValueHandling = NullValueHandling.Ignore)] public string? Side { get; set; }
        }

        public class ModManifest
        {
            [JsonProperty("guid")] public string Guid { get; set; } = "";
            [JsonProperty("name")] public string Name { get; set; } = "";
            [JsonProperty("version")] public string Version { get; set; } = "";
            [JsonProperty("author")] public string Author { get; set; } = "";
            [JsonProperty("description")] public string Description { get; set; } = "";
            /// <summary>client | server | both.</summary>
            [JsonProperty("side")] public string Side { get; set; } = "client";
            [JsonProperty("required")] public bool Required { get; set; }
            /// <summary>The game must restart to load it (BepInEx plugins). false = an IReconMod loaded at once.</summary>
            [JsonProperty("restart")] public bool Restart { get; set; } = true;
            [JsonProperty("configs")] public List<ModConfigDef> Configs { get; set; } = new();
            /// <summary>2026-12-06 (modding API v2): the API version the mod was made for (0 = before v2).</summary>
            [JsonProperty("apiVersion")] public int ApiVersion { get; set; }
            /// <summary>2026-12-06: content and server mods load in this order (low first), then by guid.</summary>
            [JsonProperty("loadOrder")] public int LoadOrder { get; set; }
            /// <summary>2026-12-06: guids of mods this one needs; they load first, and it is skipped when one is missing.</summary>
            [JsonProperty("dependencies")] public List<string> Dependencies { get; set; } = new();
        }

        public class ForcedValue
        {
            [JsonProperty("file")] public string File { get; set; } = "";
            [JsonProperty("section")] public string Section { get; set; } = "";
            [JsonProperty("key")] public string Key { get; set; } = "";
            [JsonProperty("value")] public string Value { get; set; } = "";
        }

        public class ModState
        {
            [JsonProperty("enabled", NullValueHandling = NullValueHandling.Ignore)] public bool? Enabled { get; set; }
            [JsonProperty("required", NullValueHandling = NullValueHandling.Ignore)] public bool? Required { get; set; }
        }

        public class ModFile
        {
            [JsonProperty("path")] public string Path { get; set; } = "";
            [JsonProperty("size")] public long Size { get; set; }
            [JsonProperty("sha256")] public string Sha256 { get; set; } = "";
        }

        public class Mod
        {
            public string Guid = "";
            public string Dir = "";
            public ModManifest Manifest = new();
            public bool Enabled = true;
            public bool Required;
            public string? Error;
            public bool HasClient => Directory.Exists(System.IO.Path.Combine(Dir, "client"));
            public bool HasServer => Directory.Exists(System.IO.Path.Combine(Dir, "server"));
            public bool HasGameServer => Directory.Exists(System.IO.Path.Combine(Dir, "gameserver"));
            /// <summary>2026-12-06: content bundles (client/bundles/), which game servers need too.</summary>
            public bool HasBundles => Directory.Exists(System.IO.Path.Combine(Dir, "client", "bundles"));
            public string Side => NormalizeSide(Manifest.Side);
        }

        static readonly object Sync = new();
        static readonly Regex GuidPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._\-]{0,127}$");
        static readonly Dictionary<string, (long Size, DateTime Time, string Hash)> HashCache = new(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, (string Stamp, byte[] Zip)> ZipCache = new(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> Warned = new();

        public static ModsConfig Config => ConfigController.Configs?.Server?.Mods ?? new ModsConfig();

        /// <summary>The mods folder (created on first use).</summary>
        public static string Root
        {
            get
            {
                string folder = string.IsNullOrWhiteSpace(Config.Folder) ? "Mods" : Config.Folder;
                string root = System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(folder) ? folder : System.IO.Path.Combine(Directory.GetCurrentDirectory(), folder));
                try { Directory.CreateDirectory(root); } catch (Exception) { }
                return root;
            }
        }

        static string StatePath => System.IO.Path.Combine(Root, "mods_state.json");

        public static bool IsValidGuid(string? guid) => !string.IsNullOrEmpty(guid) && GuidPattern.IsMatch(guid) && !guid.Contains("..");

        public static string NormalizeSide(string? side)
        {
            switch ((side ?? "").Trim().ToLowerInvariant())
            {
                case "server": return "server";
                case "both": return "both";
                default: return "client";
            }
        }

        static void WarnOnce(string key, string text)
        {
            lock (Warned)
            {
                if (!Warned.Add(key)) return;
            }
            Debug.PrintWarn(text, "MODS");
        }

        // ------------------------------------------------------------------ discovery and state

        static Dictionary<string, ModState> ReadState()
        {
            try
            {
                if (File.Exists(StatePath))
                    return JsonConvert.DeserializeObject<Dictionary<string, ModState>>(File.ReadAllText(StatePath))
                        ?? new Dictionary<string, ModState>();
            }
            catch (Exception ex)
            {
                WarnOnce("state:" + ex.Message, "Mods/mods_state.json is unreadable (" + ex.Message + "); every mod counts as enabled.");
            }
            return new Dictionary<string, ModState>();
        }

        static void WriteState(Dictionary<string, ModState> state)
        {
            string temp = StatePath + ".tmp";
            File.WriteAllText(temp, JsonConvert.SerializeObject(state, Formatting.Indented));
            File.Move(temp, StatePath, true);
        }

        /// <summary>Every mod folder with its mod.json and admin state, sorted by name. Read per call (small files).</summary>
        public static List<Mod> All()
        {
            var result = new List<Mod>();
            if (!Config.Enabled) return result;
            Dictionary<string, ModState> state;
            lock (Sync) state = ReadState();
            string root = Root;
            string[] dirs;
            try { dirs = Directory.GetDirectories(root); }
            catch (Exception) { return result; }
            foreach (string dir in dirs)
            {
                string guid = System.IO.Path.GetFileName(dir);
                if (guid.StartsWith("_") || guid.StartsWith(".")) continue;
                if (!IsValidGuid(guid))
                {
                    WarnOnce("guid:" + guid, $"Mods/{guid}: the folder name is the mod's GUID and may only hold letters, digits, '.', '_' and '-'. Skipped.");
                    continue;
                }
                var mod = new Mod { Guid = guid, Dir = dir };
                string manifestPath = System.IO.Path.Combine(dir, "mod.json");
                if (!File.Exists(manifestPath))
                {
                    WarnOnce("nomanifest:" + guid, $"Mods/{guid} has no mod.json. Skipped.");
                    continue;
                }
                try
                {
                    mod.Manifest = JsonConvert.DeserializeObject<ModManifest>(File.ReadAllText(manifestPath)) ?? new ModManifest();
                }
                catch (Exception ex)
                {
                    mod.Error = "mod.json unreadable: " + ex.Message;
                    WarnOnce("badmanifest:" + guid + ex.Message, $"Mods/{guid}/mod.json is unreadable: {ex.Message}");
                }
                if (!string.IsNullOrEmpty(mod.Manifest.Guid) && !string.Equals(mod.Manifest.Guid, guid, StringComparison.OrdinalIgnoreCase))
                    WarnOnce("guidmismatch:" + guid, $"Mods/{guid}/mod.json says guid \"{mod.Manifest.Guid}\"; the folder name counts.");
                mod.Manifest.Guid = guid;
                if (string.IsNullOrWhiteSpace(mod.Manifest.Name)) mod.Manifest.Name = guid;
                mod.Manifest.Configs ??= new List<ModConfigDef>();
                mod.Enabled = mod.Error == null;
                mod.Required = mod.Manifest.Required;
                if (state.TryGetValue(guid, out var s))
                {
                    if (s.Enabled.HasValue) mod.Enabled = s.Enabled.Value && mod.Error == null;
                    if (s.Required.HasValue) mod.Required = s.Required.Value;
                }
                // 2026-12-06: a server mod that failed to load says so in the mod list (it stays enabled)
                mod.Error ??= Modding.ServerModLoader.ErrorOf(guid);
                result.Add(mod);
            }
            result.Sort((a, b) => string.Compare(a.Manifest.Name, b.Manifest.Name, StringComparison.OrdinalIgnoreCase));
            return result;
        }

        /// <summary>
        /// 2026-12-01 (user: "Players can join servers without mods that are required"): null when the login may go on,
        /// else the reason shown on the login screen. Required = enabled, required, with client files. running = the login
        /// body's "guid@version" list (null: a client without the mod system). Only the GUID is compared; the client checks
        /// files and versions itself before it lets the player log in.
        /// </summary>
        public static string? MissingAtLogin(List<string>? running)
        {
            if (!Config.Enabled || !Config.EnforceAtLogin) return null;
            var required = All().Where(m => m.Enabled && m.Required && HasClientFiles(m)).ToList();
            if (required.Count == 0) return null;
            if (running == null)
                return "This server requires mods (" + string.Join(", ", required.Select(m => m.Manifest.Name)) +
                       "). Update the game with the launcher to install them.";
            var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in running)
            {
                if (string.IsNullOrEmpty(entry)) continue;
                int at = entry.IndexOf('@');
                have.Add(at >= 0 ? entry.Substring(0, at) : entry);
            }
            var missing = required.Where(m => !have.Contains(m.Guid)).ToList();
            if (missing.Count == 0) return null;
            return "This server requires mods your game is not running: " + string.Join(", ", missing.Select(m => m.Manifest.Name)) +
                   ". Install them and restart the game before logging in.";
        }

        static bool HasClientFiles(Mod mod)
        {
            try
            {
                string client = System.IO.Path.Combine(mod.Dir, "client");
                return Directory.Exists(client) && Directory.EnumerateFiles(client, "*", SearchOption.AllDirectories).Any();
            }
            catch (Exception) { return false; }
        }

        public static Mod? Find(string? guid)
        {
            if (!IsValidGuid(guid)) return null;
            return All().FirstOrDefault(m => string.Equals(m.Guid, guid, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Admin: enable/disable a mod and/or mark it required (null = unchanged). Persisted in mods_state.json.</summary>
        public static string? SetState(string guid, bool? enabled, bool? required)
        {
            var mod = Find(guid);
            if (mod == null) return "No such mod.";
            lock (Sync)
            {
                var state = ReadState();
                if (!state.TryGetValue(mod.Guid, out var s))
                {
                    s = new ModState();
                    state[mod.Guid] = s;
                }
                if (enabled.HasValue) s.Enabled = enabled.Value;
                if (required.HasValue) s.Required = required.Value;
                WriteState(state);
            }
            Debug.PrintInfo($"Mod {mod.Guid}: " + (enabled.HasValue ? (enabled.Value ? "enabled " : "disabled ") : "") +
                (required.HasValue ? (required.Value ? "required" : "optional") : ""), "MODS");
            return null;
        }

        // ------------------------------------------------------------------ files

        static string Sha256Of(string path)
        {
            var info = new FileInfo(path);
            lock (HashCache)
            {
                if (HashCache.TryGetValue(path, out var cached) && cached.Size == info.Length && cached.Time == info.LastWriteTimeUtc)
                    return cached.Hash;
            }
            string hash;
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
                hash = Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
            lock (HashCache) HashCache[path] = (info.Length, info.LastWriteTimeUtc, hash);
            return hash;
        }

        /// <summary>The files of a folder, relative paths with '/', sorted (stable order: the download index).</summary>
        static List<string> FilesUnder(string dir)
        {
            if (!Directory.Exists(dir)) return new List<string>();
            var list = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                .Select(f => System.IO.Path.GetRelativePath(dir, f).Replace('\\', '/'))
                .ToList();
            list.Sort(StringComparer.Ordinal);
            return list;
        }

        /// <summary>The client/ files the game downloads (path relative to client/, size, sha256). Index = download index.</summary>
        public static List<ModFile> ClientFiles(Mod mod)
        {
            var result = new List<ModFile>();
            string dir = System.IO.Path.Combine(mod.Dir, "client");
            long max = Math.Max(1, Config.MaxClientFileMb) * 1024L * 1024L;
            foreach (string rel in FilesUnder(dir))
            {
                string full = System.IO.Path.Combine(dir, rel);
                try
                {
                    long size = new FileInfo(full).Length;
                    if (size > max)
                    {
                        WarnOnce("big:" + full, $"Mods/{mod.Guid}/client/{rel} is bigger than mods.maxClientFileMb; not offered.");
                        continue;
                    }
                    result.Add(new ModFile { Path = rel, Size = size, Sha256 = Sha256Of(full) });
                }
                catch (Exception ex)
                {
                    WarnOnce("read:" + full, $"Mods/{mod.Guid}/client/{rel}: {ex.Message}");
                }
            }
            return result;
        }

        /// <summary>The full path of client file number <paramref name="index"/> (ClientFiles order), or null.</summary>
        public static string? ClientFilePath(Mod mod, int index)
        {
            var files = ClientFiles(mod);
            if (index < 0 || index >= files.Count) return null;
            return System.IO.Path.Combine(mod.Dir, "client", files[index].Path.Replace('/', System.IO.Path.DirectorySeparatorChar));
        }

        /// <summary>A zip of the mod's client/ folder (paths relative to client/), cached until a file changes.</summary>
        public static byte[]? ClientZip(Mod mod)
        {
            string dir = System.IO.Path.Combine(mod.Dir, "client");
            if (!Directory.Exists(dir)) return null;
            var files = FilesUnder(dir);
            var stamp = new StringBuilder();
            foreach (string rel in files)
            {
                var info = new FileInfo(System.IO.Path.Combine(dir, rel));
                stamp.Append(rel).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append(';');
            }
            string key = stamp.ToString();
            lock (ZipCache)
            {
                if (ZipCache.TryGetValue(mod.Guid, out var cached) && cached.Stamp == key) return cached.Zip;
            }
            byte[] zip;
            using (var memory = new MemoryStream())
            {
                using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
                {
                    foreach (string rel in files)
                        archive.CreateEntryFromFile(System.IO.Path.Combine(dir, rel), rel, CompressionLevel.Optimal);
                }
                zip = memory.ToArray();
            }
            lock (ZipCache) ZipCache[mod.Guid] = (key, zip);
            return zip;
        }

        // ------------------------------------------------------------------ configs

        /// <summary>"client" or "server" for a config entry of this mod.</summary>
        public static string ConfigSide(Mod mod, ModConfigDef def)
        {
            string side = (def.Side ?? "").Trim().ToLowerInvariant();
            if (side == "client" || side == "server") return side;
            if (mod.Side == "server") return "server";
            if (mod.Side == "client") return "client";
            return (def.File ?? "").EndsWith(".cfg", StringComparison.OrdinalIgnoreCase) && !(def.File ?? "").Contains('/') && !(def.File ?? "").Contains('\\')
                ? "client" : "server";
        }

        /// <summary>A server config file's full path, only when mod.json lists it and it stays inside the mod folder.</summary>
        public static string? ServerConfigPath(Mod mod, string? file)
        {
            if (string.IsNullOrWhiteSpace(file)) return null;
            var def = mod.Manifest.Configs.FirstOrDefault(c => string.Equals(c.File, file, StringComparison.OrdinalIgnoreCase));
            if (def == null || ConfigSide(mod, def) != "server") return null;
            string full = System.IO.Path.GetFullPath(System.IO.Path.Combine(mod.Dir, def.File.Replace('/', System.IO.Path.DirectorySeparatorChar)));
            string root = System.IO.Path.GetFullPath(mod.Dir) + System.IO.Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            return full;
        }

        public class ServerConfigText
        {
            [JsonProperty("file")] public string File { get; set; } = "";
            [JsonProperty("editableBy")] public string EditableBy { get; set; } = "";
            [JsonProperty("exists")] public bool Exists { get; set; }
            [JsonProperty("text")] public string Text { get; set; } = "";
        }

        /// <summary>Admin: the server-side config files of a mod with their text.</summary>
        public static List<ServerConfigText> ServerConfigs(Mod mod)
        {
            var result = new List<ServerConfigText>();
            foreach (var def in mod.Manifest.Configs)
            {
                string? path = ServerConfigPath(mod, def.File);
                if (path == null) continue;
                var item = new ServerConfigText { File = def.File, EditableBy = def.EditableBy ?? "none", Exists = File.Exists(path) };
                if (item.Exists)
                {
                    try { item.Text = File.ReadAllText(path); }
                    catch (Exception ex) { item.Text = ""; item.Exists = false; Debug.PrintWarn($"Mods/{mod.Guid}/{def.File}: {ex.Message}", "MODS"); }
                }
                result.Add(item);
            }
            return result;
        }

        /// <summary>Admin: writes a server-side config file (a copy of the old one is kept as .bak).</summary>
        public static string? WriteServerConfig(Mod mod, string? file, string? text)
        {
            string? path = ServerConfigPath(mod, file);
            if (path == null) return "That file is not a server config of this mod (mod.json \"configs\").";
            var def = mod.Manifest.Configs.First(c => string.Equals(c.File, file, StringComparison.OrdinalIgnoreCase));
            if (string.Equals(def.EditableBy, "none", StringComparison.OrdinalIgnoreCase)) return "This config is not editable.";
            if (text == null) return "No text.";
            if (text.Length > 1024 * 1024) return "Too long.";
            lock (Sync)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                if (File.Exists(path)) File.Copy(path, path + ".bak", true);
                File.WriteAllText(path, text);
            }
            Debug.PrintInfo($"Mod {mod.Guid}: server config {def.File} written", "MODS");
            return null;
        }

        static string ForcedPath(Mod mod) => System.IO.Path.Combine(mod.Dir, "forced.json");

        /// <summary>Client config values forced by admins (applied by the game at login, fields locked).</summary>
        public static List<ForcedValue> Forced(Mod mod)
        {
            try
            {
                string path = ForcedPath(mod);
                if (File.Exists(path))
                    return JsonConvert.DeserializeObject<List<ForcedValue>>(File.ReadAllText(path)) ?? new List<ForcedValue>();
            }
            catch (Exception ex)
            {
                WarnOnce("forced:" + mod.Guid + ex.Message, $"Mods/{mod.Guid}/forced.json is unreadable: {ex.Message}");
            }
            return new List<ForcedValue>();
        }

        /// <summary>Admin: forces (value != null) or releases (value == null) a client config value.</summary>
        public static string? SetForced(Mod mod, string? file, string? section, string? key, string? value)
        {
            if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(key)) return "file and key are needed.";
            var def = mod.Manifest.Configs.FirstOrDefault(c => string.Equals(c.File, file, StringComparison.OrdinalIgnoreCase));
            if (def == null || ConfigSide(mod, def) != "client") return "That file is not a client config of this mod (mod.json \"configs\").";
            if (value != null && value.Length > 4096) return "Value too long.";
            if (value != null && (value.Contains('\n') || value.Contains('\r'))) return "Values are one line.";
            lock (Sync)
            {
                var list = Forced(mod);
                list.RemoveAll(f => string.Equals(f.File, def.File, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(f.Section ?? "", section ?? "", StringComparison.Ordinal)
                    && string.Equals(f.Key, key, StringComparison.Ordinal));
                if (value != null)
                    list.Add(new ForcedValue { File = def.File, Section = section ?? "", Key = key!, Value = value });
                File.WriteAllText(ForcedPath(mod), JsonConvert.SerializeObject(list, Formatting.Indented));
            }
            Debug.PrintInfo($"Mod {mod.Guid}: {def.File} [{section}] {key} " + (value == null ? "released" : "forced to \"" + value + "\""), "MODS");
            return null;
        }

        // ------------------------------------------------------------------ load order (modding API v2, 2026-12-06)

        /// <summary>Enabled mods in load order: dependencies first, then loadOrder, then guid. A mod with a missing or
        /// disabled dependency (or in a dependency loop) is left out and noted in <paramref name="skipped"/>.</summary>
        public static List<Mod> InLoadOrder(List<string>? skipped = null)
        {
            var enabled = All().Where(m => m.Enabled).ToList();
            var byGuid = enabled.ToDictionary(m => m.Guid, StringComparer.OrdinalIgnoreCase);
            var result = new List<Mod>();
            var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var bad = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            bool Visit(Mod mod)
            {
                if (done.Contains(mod.Guid)) return true;
                if (bad.Contains(mod.Guid)) return false;
                if (!visiting.Add(mod.Guid))
                {
                    skipped?.Add($"{mod.Guid}: dependency loop");
                    bad.Add(mod.Guid);
                    return false;
                }
                foreach (string dep in mod.Manifest.Dependencies ?? new List<string>())
                {
                    if (!byGuid.TryGetValue(dep, out var d) || !Visit(d))
                    {
                        skipped?.Add($"{mod.Guid}: needs {dep} (missing, disabled or broken)");
                        bad.Add(mod.Guid);
                        visiting.Remove(mod.Guid);
                        return false;
                    }
                }
                visiting.Remove(mod.Guid);
                done.Add(mod.Guid);
                result.Add(mod);
                return true;
            }

            foreach (var mod in enabled.OrderBy(m => m.Manifest.LoadOrder).ThenBy(m => m.Guid, StringComparer.OrdinalIgnoreCase))
                Visit(mod);
            return result;
        }

        /// <summary>data/ folders of enabled mods in load order (GameFiles overlays them on Files/).</summary>
        public static List<(string Guid, string Dir)> ContentDataDirs()
        {
            var result = new List<(string, string)>();
            foreach (var mod in InLoadOrder())
            {
                string dir = System.IO.Path.Combine(mod.Dir, "data");
                if (Directory.Exists(dir)) result.Add((mod.Guid, dir));
            }
            return result;
        }

        // ------------------------------------------------------------------ backend plugins

        /// <summary>server/ folders of enabled mods (PluginLoader loads the DLLs in them).</summary>
        public static List<(string Guid, string Dir)> BackendPluginDirs()
        {
            var result = new List<(string, string)>();
            foreach (var mod in InLoadOrder()) // 2026-12-06: dependencies first (was: by name)
            {
                string dir = System.IO.Path.Combine(mod.Dir, "server");
                if (Directory.Exists(dir)) result.Add((mod.Guid, dir));
            }
            return result;
        }

        // ------------------------------------------------------------------ game servers

        const string Marker = ".recon_mod";

        /// <summary>
        /// Before a game server starts: copies the enabled mods' gameserver/ folders into that game server's
        /// BepInEx/plugins/&lt;guid&gt;/ (gameserver/config/* into BepInEx/config/), removes folders this method copied
        /// earlier for mods that are gone or disabled, and installs BepInEx from mods.gameServerBepInEx when needed.
        /// Returns true when the game server should start with doorstop (BepInEx) on: some enabled mod has a
        /// gameserver/ folder and BepInEx is present. Files a running game server holds open are left as they are.
        /// </summary>
        public static bool PrepareGameServer(string gameServerExeDir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(gameServerExeDir) || !Directory.Exists(gameServerExeDir)) return false;
                var cfg = Config;
                // 2026-12-06 (modding API v2): mods with content bundles (client/bundles/) go to game servers too (their
                // raids load mod items and maps); only gameserver/ plugins need BepInEx
                var mods = cfg.Enabled && cfg.GameServerMods
                    ? All().Where(m => m.Enabled && (m.HasGameServer || m.HasBundles)).ToList()
                    : new List<Mod>();
                bool needBepInEx = mods.Any(m => m.HasGameServer);
                string bepinex = System.IO.Path.Combine(gameServerExeDir, "BepInEx");
                string plugins = System.IO.Path.Combine(bepinex, "plugins");
                lock (Sync)
                {
                    // remove what an earlier launch copied for mods that are no longer enabled
                    if (Directory.Exists(plugins))
                    {
                        var keep = new HashSet<string>(mods.Select(m => m.Guid), StringComparer.OrdinalIgnoreCase);
                        foreach (string dir in Directory.GetDirectories(plugins))
                        {
                            if (!File.Exists(System.IO.Path.Combine(dir, Marker))) continue;
                            if (keep.Contains(System.IO.Path.GetFileName(dir))) continue;
                            try
                            {
                                Directory.Delete(dir, true);
                                Debug.PrintInfo($"Game server mod {System.IO.Path.GetFileName(dir)} removed from {plugins}", "MODS");
                            }
                            catch (Exception ex)
                            {
                                Debug.PrintWarn($"Could not remove the old game server mod {dir}: {ex.Message}", "MODS");
                            }
                        }
                    }
                    if (mods.Count == 0) return false;

                    if (needBepInEx && !HasBepInEx(gameServerExeDir)) InstallBepInEx(gameServerExeDir);
                    if (needBepInEx && !HasBepInEx(gameServerExeDir))
                    {
                        WarnOnce("nobepinex:" + gameServerExeDir, $"{mods.Count} enabled mod(s) have game server plugins, but the game server at {gameServerExeDir} " +
                            $"has no BepInEx (winhttp.dll, BepInEx/core/BepInEx.Preloader.dll) and mods.gameServerBepInEx has none to copy; started without them.");
                        return false;
                    }

                    foreach (var mod in mods)
                    {
                        string source = System.IO.Path.Combine(mod.Dir, "gameserver");
                        string target = System.IO.Path.Combine(plugins, mod.Guid);
                        Directory.CreateDirectory(target);
                        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        // 2026-12-06: content bundles -> BepInEx/plugins/<guid>/bundles/ (the game loads them from there)
                        string bundles = System.IO.Path.Combine(mod.Dir, "client", "bundles");
                        if (Directory.Exists(bundles))
                        {
                            foreach (string rel in FilesUnder(bundles))
                            {
                                string to = System.IO.Path.Combine(target, "bundles", rel);
                                wanted.Add(System.IO.Path.GetFullPath(to));
                                CopyIfChanged(System.IO.Path.Combine(bundles, rel), to);
                            }
                        }
                        if (!Directory.Exists(source)) source = System.IO.Path.Combine(mod.Dir, "_none_");
                        foreach (string rel in Directory.Exists(source) ? FilesUnder(source) : new List<string>())
                        {
                            // backups WriteServerConfig keeps next to an edited config stay on the backend
                            if (rel.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)) continue;
                            string from = System.IO.Path.Combine(source, rel);
                            string to;
                            if (rel.StartsWith("config/", StringComparison.OrdinalIgnoreCase))
                                to = System.IO.Path.Combine(bepinex, "config", rel.Substring("config/".Length));
                            else
                            {
                                to = System.IO.Path.Combine(target, rel);
                                wanted.Add(System.IO.Path.GetFullPath(to));
                            }
                            CopyIfChanged(from, to);
                        }
                        // files of an older version of the mod
                        foreach (string file in Directory.GetFiles(target, "*", SearchOption.AllDirectories))
                        {
                            if (System.IO.Path.GetFileName(file) == Marker) continue;
                            if (wanted.Contains(System.IO.Path.GetFullPath(file))) continue;
                            try { File.Delete(file); } catch (Exception) { }
                        }
                        File.WriteAllText(System.IO.Path.Combine(target, Marker),
                            JsonConvert.SerializeObject(new { guid = mod.Guid, version = mod.Manifest.Version, copied = DateTime.UtcNow }));
                    }
                }
                Debug.PrintInfo($"Game server mods: {string.Join(", ", mods.Select(m => m.Guid + " " + m.Manifest.Version))}", "MODS");
                return needBepInEx;
            }
            catch (Exception ex)
            {
                Debug.PrintError("Preparing game server mods failed: " + ex.Message, "MODS");
                return false;
            }
        }

        static bool HasBepInEx(string dir) =>
            File.Exists(System.IO.Path.Combine(dir, "winhttp.dll")) &&
            File.Exists(System.IO.Path.Combine(dir, "BepInEx", "core", "BepInEx.Preloader.dll"));

        static void InstallBepInEx(string gameServerExeDir)
        {
            string template = Config.GameServerBepInEx;
            if (string.IsNullOrWhiteSpace(template)) return;
            if (!System.IO.Path.IsPathRooted(template)) template = System.IO.Path.Combine(Directory.GetCurrentDirectory(), template);
            if (!Directory.Exists(template)) return;
            foreach (string rel in FilesUnder(template))
            {
                // only the loader: never the template's plugins or configs
                if (rel.StartsWith("BepInEx/plugins/", StringComparison.OrdinalIgnoreCase)) continue;
                string to = System.IO.Path.Combine(gameServerExeDir, rel);
                if (File.Exists(to)) continue;
                CopyIfChanged(System.IO.Path.Combine(template, rel), to);
            }
            Debug.PrintInfo($"BepInEx copied from {template} into the game server at {gameServerExeDir}", "MODS");
        }

        static void CopyIfChanged(string from, string to)
        {
            try
            {
                var src = new FileInfo(from);
                var dst = new FileInfo(to);
                if (dst.Exists && dst.Length == src.Length && dst.LastWriteTimeUtc == src.LastWriteTimeUtc) return;
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(to)!);
                File.Copy(from, to, true);
                File.SetLastWriteTimeUtc(to, src.LastWriteTimeUtc);
            }
            catch (Exception ex)
            {
                // a running game server holds its plugin DLLs open; it keeps the old copy until the next launch
                Debug.PrintWarn($"Could not copy {from} to {to}: {ex.Message}", "MODS");
            }
        }
    }
}
