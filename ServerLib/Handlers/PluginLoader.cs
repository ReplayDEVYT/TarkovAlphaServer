using NetCoreServer;
using ServerLib.Controllers;
using ServerLib.Json.Classes;
using ServerLib.Utilities;
using System.Reflection;
using static ServerLib.Web.HTTPServer;

namespace ServerLib.Handlers
{
    public class PluginLoader
    {
        private static Dictionary<string, PluginInfos> pluginsList = new Dictionary<string, PluginInfos>();
        public static void LoadPlugins()
        {
            string currdir = Directory.GetCurrentDirectory();

            var plugins = ConfigController.Configs.Plugins;
            if (plugins == null ) 
            {
                plugins = new();
            }

            if (!Directory.Exists(Path.Combine(currdir, "Plugins"))) { Directory.CreateDirectory(Path.Combine(currdir, "Plugins")); }

            Dictionary<IPlugin, List<string>> PluginDependencies = new();

            foreach (string file in Directory.GetFiles(Path.Combine(currdir, "Plugins"), "*.dll"))
            {
                Configs.Plugin plugin = new Configs.Plugin()
                { 
                    ignore = false
                };
                string prettyname = file.Replace(Path.Combine(currdir, "Plugins") + Path.DirectorySeparatorChar,"");;
                if (plugins.Where(x => x.file == prettyname).Any())
                {
                    var maybeplugin = plugins.Where(x=>x.file == prettyname).SingleOrDefault();
                    if (maybeplugin != null) 
                    {
                        plugin = maybeplugin;
                    }
                }
                else
                {
                    plugin.file = prettyname;
                }

                if (file.Contains("ignore"))
                {
                    plugin.ignore = true;
                }

                if (plugin.ignore)
                    continue;

                // Reconstruction fix (0.5.0, 2026-12-01): one DLL that is not a plugin (or fails to load) no longer
                // stops the server start.
                IPlugin? iPlugin = null;
                try { iPlugin = CreatePlugin(Assembly.LoadFile(file)); }
                catch (Exception ex) { Debug.PrintError($"Plugin {prettyname} could not be loaded: {ex.Message}"); }
                if (iPlugin == null)
                    continue;

                plugin.dependencies = iPlugin.Dependencies;

                PluginDependencies.Add(iPlugin, plugin.dependencies);

                if (plugins.Where(x => x.file == plugin.file).Any())
                {
                    var maybeplugin = plugins.Where(x => x.file == prettyname).SingleOrDefault();
                    plugins.Remove(maybeplugin);
                }
                plugins.Add(plugin);
            }

            // 0.5.0 (2026-12-01): backend plugins of enabled mods, Mods/<guid>/server/*.dll (ModController).
            LoadModPlugins(PluginDependencies);

            // 2026-12-06 (modding API v2): real dependency order - passes until nothing more can load (was: sorted by the
            // NUMBER of dependencies, which skipped a plugin whose dependency had more dependencies than it)
            var pending = PluginDependencies.ToList();
            bool progress = true;
            while (pending.Count > 0 && progress)
            {
                progress = false;
                foreach (var item in pending.ToList())
                {
                    var deps = item.Value ?? new List<string>();
                    if (!deps.All(d => pluginsList.ContainsKey(d))) continue;
                    pending.Remove(item);
                    progress = true;
                    if (pluginsList.ContainsKey(item.Key.Name))
                    {
                        Debug.PrintWarn($"Plugin {item.Key.Name} is already loaded!");
                        continue;
                    }
                    try
                    {
                        PluginInit(item.Key);
                    }
                    catch (Exception ex)
                    {
                        Debug.PrintError($"Plugin ({item.Key.Name}) failed to initialize: {ex.Message}");
                        continue;
                    }
                    pluginsList.Add(item.Key.Name, new PluginInfos
                    {
                        Plugin = item.Key
                    });
                }
            }
            foreach (var item in pending)
                Debug.PrintError($"Plugin ({item.Key.Name}) cannot be loaded! (Dependency Error: {string.Join(", ", (item.Value ?? new List<string>()).Where(d => !pluginsList.ContainsKey(d)))})");

        }

        /// <summary>0.5.0 (2026-12-01): the plugin class of an assembly: Plugin.Plugin as before, else the first public
        /// class implementing IPlugin. Null for a DLL without one (a mod's dependency library).</summary>
        static IPlugin? CreatePlugin(Assembly assembly)
        {
            Type? type = assembly.GetType("Plugin.Plugin");
            // 2026-12-06: a class that is also an IServerMod belongs to the server mod loader (Modding/ServerModLoader)
            if (type != null && typeof(Modding.IServerMod).IsAssignableFrom(type)) type = null;
            if (type == null || !typeof(IPlugin).IsAssignableFrom(type))
            {
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }
                type = types.FirstOrDefault(t => t.IsClass && !t.IsAbstract && t.IsPublic && typeof(IPlugin).IsAssignableFrom(t) && !typeof(Modding.IServerMod).IsAssignableFrom(t));
            }
            return type == null ? null : (IPlugin?)Activator.CreateInstance(type);
        }

        static bool modResolverAdded;

        /// <summary>0.5.0 (2026-12-01): loads Mods/&lt;guid&gt;/server/*.dll of enabled mods (ModController). Assemblies
        /// load with LoadFrom, so a mod's other DLLs in its server/ folder resolve as dependencies.</summary>
        static void LoadModPlugins(Dictionary<IPlugin, List<string>> pluginDependencies)
        {
            List<(string Guid, string Dir)> dirs;
            try { dirs = ModController.BackendPluginDirs(); }
            catch (Exception ex)
            {
                Debug.PrintError("Mods could not be listed: " + ex.Message);
                return;
            }
            if (dirs.Count == 0)
                return;
            if (!modResolverAdded)
            {
                modResolverAdded = true;
                AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
                {
                    string name = new AssemblyName(args.Name).Name + ".dll";
                    foreach (var d in ModController.BackendPluginDirs())
                    {
                        string candidate = Path.Combine(d.Dir, name);
                        if (File.Exists(candidate))
                            return Assembly.LoadFrom(candidate);
                    }
                    return null;
                };
            }
            foreach (var (guid, dir) in dirs)
            {
                foreach (string file in Directory.GetFiles(dir, "*.dll"))
                {
                    try
                    {
                        IPlugin? iPlugin = CreatePlugin(Assembly.LoadFrom(file));
                        if (iPlugin == null)
                            continue; // a library the mod's plugin uses
                        if (pluginDependencies.Keys.Any(p => p.Name == iPlugin.Name))
                        {
                            Debug.PrintWarn($"Mod {guid}: plugin {iPlugin.Name} is already loaded from Plugins/; skipped.");
                            continue;
                        }
                        pluginDependencies.Add(iPlugin, iPlugin.Dependencies ?? new List<string>());
                        Debug.PrintInfo($"Mod {guid}: backend plugin {iPlugin.Name} {iPlugin.Version} ({Path.GetFileName(file)})", "MODS");
                    }
                    catch (Exception ex)
                    {
                        Debug.PrintError($"Mod {guid}: {Path.GetFileName(file)} could not be loaded: {ex.Message}");
                    }
                }
            }
        }

        public static Dictionary<string, MethodInfo> UrlLoader(Assembly assembly)
        {
            Dictionary<string, MethodInfo> ret = new();
            var methods = assembly.GetTypes().SelectMany(x => x.GetMethods()).ToArray();
            var basemethods = methods.Where(x => x.GetCustomAttribute<HTTPAttribute>() != null && x.ReturnType == typeof(bool)).ToArray();
            methods = basemethods.Where(x => x.GetCustomAttribute<HTTPAttribute>().method.Contains("GET")).ToArray();
            foreach (var method in methods)
            {
                if (method == null)
                    continue;
                var url = method.GetCustomAttribute<HTTPAttribute>().url;
                Utilities.Debug.PrintDebug(method.Name + $" ({url}) is added as an URL", "HTTPServer/Plugin");
                ret.Add(url, method);
            }
            methods = basemethods.Where(x => x.GetCustomAttribute<HTTPAttribute>().method.Contains("POST")).ToArray();
            foreach (var method in methods)
            {
                if (method == null)
                    continue;
                var url = method.GetCustomAttribute<HTTPAttribute>().url;
                Utilities.Debug.PrintDebug(method.Name + $" ({url}) is added as an URL", "HTTPServer/Plugin");
                ret.Add(url, method);
            }
            return ret;
        }

        /// <summary>2026-12-06 (modding API v2): the plugins in load order until one answers (true); a plugin that throws
        /// is logged and the request fails with an error answer instead of taking the server down.</summary>
        public static bool PluginHttpRequest(HttpRequest request, HttpsBackendSession session)
        {
            foreach (var plugin in pluginsList.ToList())
            {
                try
                {
                    if (plugin.Value.Plugin.HttpRequest(request, session)) return true;
                }
                catch (Exception ex)
                {
                    Debug.PrintError($"Plugin {plugin.Key} failed on {session.CurrentUrl}: {ex.Message}", "PLUGIN");
                    if (!session.ResponseSent)
                    {
                        try { Utils.SendUnityResponse(session, Web.ResponseControl.GetBody("null", 500, "Server error in plugin " + plugin.Key)); }
                        catch (Exception) { }
                    }
                    return true;
                }
            }
            return false;
        }

        public static void UnloadPlugins()
        {
            foreach (var plugin in pluginsList)
            {
                plugin.Value.Plugin.ShutDown();
                plugin.Value.Plugin.Dispose();
                Console.WriteLine($"Plugin {plugin.Key} is now unloaded!");
            }
            pluginsList.Clear();
        }
        public static void ManualLoadPlugin(string DllName)
        {

            string currdir = Directory.GetCurrentDirectory();
            IPlugin iPlugin = (IPlugin)Activator.CreateInstance(Assembly.LoadFile(currdir + "/Plugins/" + DllName + ".dll").GetType("Plugin.Plugin"));
            if (pluginsList.ContainsKey(iPlugin.Name))
            {
                Console.WriteLine("Plugin already loaded?");
                iPlugin.ShutDown();
                iPlugin.Dispose();
            }
            else
            {
                PluginInit(iPlugin);
                pluginsList.Add(iPlugin.Name, new PluginInfos
                {
                    Plugin = iPlugin
                });
            }
        }
        private static void PluginInit(IPlugin iPlugin)
        {
            iPlugin.Initialize();
            Utilities.Debug.PrintDebug("New Plugin Loaded" +
                "\nPlugin Name: " + iPlugin.Name +
                "\nPlugin Version: " + iPlugin.Version +
                "\nPlugin Author: " + iPlugin.Author +
                "\nPlugin Desc: " + iPlugin.Description
                , "PLUGIN");
        }

        internal class PluginInfos
        {
            public IPlugin Plugin;
        }
    }
}
