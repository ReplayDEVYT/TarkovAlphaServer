using System.Reflection;
using ServerLib.Controllers;
using Debug = ServerLib.Utilities.Debug;

namespace ServerLib.Modding
{
    /// <summary>
    /// Modding API v2 (2026-12-06): finds IServerMod classes in Mods/&lt;guid&gt;/server/*.dll of enabled mods (load order:
    /// ModController.InLoadOrder) and runs their phases: LoadContent before the game data loads (ServerLibClass.Init,
    /// before DatabaseController.Init), Start once the server takes requests, Stop at shutdown / !reload.
    /// </summary>
    public static class ServerModLoader
    {
        sealed class Loaded
        {
            public string Guid = "";
            public string Folder = "";
            public IServerMod Mod = null!;
            public bool Started;
        }

        static readonly List<Loaded> Mods = new();
        static readonly Dictionary<string, string> Errors = new(StringComparer.OrdinalIgnoreCase);
        static bool resolverAdded;

        public static bool IsLoaded(string guid)
        {
            lock (Mods) return Mods.Any(m => string.Equals(m.Guid, guid, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>The last load error of a mod (shown in the mod list), or null.</summary>
        public static string? ErrorOf(string guid)
        {
            lock (Errors) return Errors.TryGetValue(guid, out var e) ? e : null;
        }

        static void SetError(string guid, string text)
        {
            lock (Errors) Errors[guid] = text;
            Debug.PrintError($"Mod {guid}: {text}", "MODS");
        }

        /// <summary>Discovers the server mods and calls OnContent (the generated data of each is rebuilt).</summary>
        public static void LoadContent()
        {
            lock (Errors) Errors.Clear();
            var skipped = new List<string>();
            List<ModController.Mod> ordered;
            try { ordered = ModController.InLoadOrder(skipped); }
            catch (Exception ex)
            {
                Debug.PrintError("Mods could not be listed: " + ex.Message, "MODS");
                return;
            }
            foreach (string s in skipped) Debug.PrintWarn("Mod skipped: " + s, "MODS");
            AddResolver();
            string generatedRoot = Path.Combine(ModController.Root, GameFiles.GeneratedFolder);
            foreach (var mod in ordered)
            {
                string serverDir = Path.Combine(mod.Dir, "server");
                string generated = Path.Combine(generatedRoot, mod.Guid);
                try { if (Directory.Exists(generated)) Directory.Delete(generated, true); } catch (Exception) { }
                if (!Directory.Exists(serverDir)) continue;
                foreach (string file in Directory.GetFiles(serverDir, "*.dll"))
                {
                    Assembly assembly;
                    try { assembly = Assembly.LoadFrom(file); }
                    catch (Exception ex)
                    {
                        SetError(mod.Guid, $"{Path.GetFileName(file)} could not be loaded: {ex.Message}");
                        continue;
                    }
                    foreach (Type type in Types(assembly))
                    {
                        if (!type.IsClass || type.IsAbstract || !type.IsPublic || !typeof(IServerMod).IsAssignableFrom(type)) continue;
                        IServerMod instance;
                        try { instance = (IServerMod)Activator.CreateInstance(type)!; }
                        catch (Exception ex)
                        {
                            SetError(mod.Guid, $"{type.FullName} could not be created: {ex.InnerException?.Message ?? ex.Message}");
                            continue;
                        }
                        var loaded = new Loaded { Guid = mod.Guid, Folder = mod.Dir, Mod = instance };
                        lock (Mods) Mods.Add(loaded);
                        try
                        {
                            instance.OnContent(new ContentContext(mod.Guid, mod.Dir, Path.Combine(generated, "data")));
                            Debug.PrintInfo($"Mod {mod.Guid}: {type.Name} loaded ({mod.Manifest.Version})", "MODS");
                        }
                        catch (Exception ex)
                        {
                            SetError(mod.Guid, $"{type.Name}.OnContent failed: {ex.Message}");
                        }
                    }
                }
            }
            GameFiles.Refresh();
        }

        /// <summary>OnStart of every loaded server mod (the server takes requests now).</summary>
        public static void Start()
        {
            List<Loaded> snapshot;
            lock (Mods) snapshot = Mods.ToList();
            foreach (var m in snapshot)
            {
                try
                {
                    m.Mod.OnStart(new ServerApi(m.Guid, m.Folder));
                    m.Started = true;
                }
                catch (Exception ex)
                {
                    ServerRoutes.RemoveOwner(m.Guid);
                    SetError(m.Guid, $"{m.Mod.GetType().Name}.OnStart failed: {ex.Message}");
                }
            }
        }

        /// <summary>OnStop of every loaded server mod; their routes and filters are removed.</summary>
        public static void Stop()
        {
            List<Loaded> snapshot;
            lock (Mods)
            {
                snapshot = Mods.ToList();
                Mods.Clear();
            }
            foreach (var m in Enumerable.Reverse(snapshot))
            {
                try { if (m.Started) m.Mod.OnStop(); }
                catch (Exception ex) { Debug.PrintWarn($"Mod {m.Guid}: OnStop failed: {ex.Message}", "MODS"); }
                ServerRoutes.RemoveOwner(m.Guid);
            }
        }

        static IEnumerable<Type> Types(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t != null)!; }
        }

        static void AddResolver()
        {
            if (resolverAdded) return;
            resolverAdded = true;
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                string name = new AssemblyName(args.Name).Name + ".dll";
                try
                {
                    foreach (var d in ModController.BackendPluginDirs())
                    {
                        string candidate = Path.Combine(d.Dir, name);
                        if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
                    }
                }
                catch (Exception) { }
                return null;
            };
        }
    }
}
