using ServerLib.Controllers;
using ServerLib.Handlers;
using ServerLib.Utilities.Helpers;
using ServerLib.Web;
using System.Net;
using static ServerLib.Web.HTTPServer;

namespace ServerLib
{
    public class ServerLibClass
    {
        public static bool IsAlreadyQuited = false;
        public static string IP = "https://127.0.0.1:7777";
        public static string ip_port = "127.0.0.1:7777";

        /// <summary>
        /// Init the Server by Parameters
        /// </summary>
        /// <param name="Ip">Server IP</param>
        /// <param name="port">Server Port</param>
        /// <param name="LoadPlugin">Can Load Plugins</param>
        public static void InitAll(string Ip, int port)
        {
            if (!Directory.Exists("ServerResponses"))
            {
                Directory.CreateDirectory("ServerResponses");
            }
            else
            {
                Directory.Delete("ServerResponses", true);
                Directory.CreateDirectory("ServerResponses");
            }
            string _ip_port = $"https://{Ip}:{port}";
            IP = _ip_port;
            ip_port = $"{Ip}:{port}";
            // Modding API v2 (2026-12-06): server mods add their game data before anything reads it
            if (!ArgumentHandler.DontLoadPlugin) Modding.ServerModLoader.LoadContent();
            DatabaseController.Init();
            AccountController.Init();
            CharacterController.Init();
            Controllers.DialogueController.Init(); // 0.5.0 chat rooms, groups, mutes
            Start(Ip, port);
            Controllers.DiscordStatus.Start(); // 2026-11-29: optional status message (server.json "discord")
            //WebSocket.Start(Ip, port + 1);
            if (!ArgumentHandler.DontLoadPlugin)
            {
                PluginLoader.LoadPlugins();
                Modding.ServerModLoader.Start(); // 2026-12-06: server mods' routes, events, commands
            }
        }

        /// <summary>
        /// Init The Server from Config file
        /// </summary>
        /// <param name="LoadPlugin">Can Load Plugins</param>
        public static void Init()
        {
            if (!Directory.Exists("ServerResponses"))
            {
                Directory.CreateDirectory("ServerResponses");
            }
            else
            {
                Directory.Delete("ServerResponses", true);
                Directory.CreateDirectory("ServerResponses");
            }
            // Modding API v2 (2026-12-06): server mods add their game data before anything reads it
            if (!ArgumentHandler.DontLoadPlugin) Modding.ServerModLoader.LoadContent();
            DatabaseController.Init();
            var Ip = ConfigController.Configs.Server.Ip;
            var port = ConfigController.Configs.Server.Port;
            string _ip_port = $"https://{Ip}:{port}";
            IP = _ip_port;
            ip_port = $"{Ip}:{port}";
            AccountController.Init();
            CharacterController.Init();
            Controllers.DialogueController.Init(); // 0.5.0 chat rooms, groups, mutes
            Start(Ip, port);
            Controllers.DiscordStatus.Start(); // 2026-11-29: optional status message (server.json "discord")
            //WebSocket.Start(Ip, port + 1);
            if (!ArgumentHandler.DontLoadPlugin)
            {
                PluginLoader.LoadPlugins();
                Modding.ServerModLoader.Start(); // 2026-12-06: server mods' routes, events, commands
            }
        }

        /// <summary>
        /// Get the running Webserver
        /// </summary>
        /// <returns>Webserver</returns>
        public static HttpsBackendServer? GetWebServer()
        {
            return GetServer();
        }

        /// <summary>
        /// Stopping the Server
        /// </summary>
        public static void Stop()
        {
            if (IsAlreadyQuited)
                return;
            PluginLoader.UnloadPlugins();
            Modding.ServerModLoader.Stop(); // 2026-12-06
            Controllers.DiscordStatus.Stop(); // the status message says Offline
            Controllers.GameServerLauncher.StopAll();
            Controllers.DialogueController.SaveAll(); // 0.5.0 chat: last few seconds of messages
            ConfigController.Save();
            HTTPServer.Stop();
            WebSocket.Stop();
            IsAlreadyQuited = true;
        }
    }
}