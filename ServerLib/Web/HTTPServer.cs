using NetCoreServer;
using ServerLib.Controllers;
using ServerLib.Handlers;
using ServerLib.Utilities;
using ServerLib.Utilities.Helpers;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;

namespace ServerLib.Web
{
    public class HTTPServer
    {
        static Dictionary<string, MethodInfo> HttpServerThingy = new();

        /// <summary>The plain-HTTP listener: the public one, or (with HTTPS on) the loopback one for game servers.</summary>
        static HttpsBackendServer? server = null;

        /// <summary>0.5.0 (2026-12-01): the public HTTPS listener (security.https.enabled), else null.</summary>
        static TlsBackendServer? tlsServer = null;

        /// <summary>The address the backend listens on (server.json "ip", or 0.0.0.0 when that is not this PC's).</summary>
        public static IPAddress BoundAddress { get; private set; } = IPAddress.Loopback;

        /// <summary>0.5.0: the public port is HTTPS.</summary>
        public static bool HttpsEnabled => tlsServer != null;

        /// <summary>0.5.0: the plain-HTTP loopback port game servers on this PC use while HTTPS is on (0 = none).</summary>
        public static int LocalHttpPort { get; private set; }

        /// <summary>How processes on this PC (the launched game servers) reach the backend. With HTTPS on: the plain
        /// loopback listener (Mono in Unity 5.3 only speaks TLS 1.0).</summary>
        public static string LocalUrl
        {
            get
            {
                if (HttpsEnabled && LocalHttpPort > 0) return $"http://127.0.0.1:{LocalHttpPort}";
                var a = BoundAddress;
                bool local = IPAddress.IsLoopback(a) || a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any);
                return $"http://{(local ? "127.0.0.1" : a.ToString())}:{ConfigController.Configs.Server.Port}";
            }
        }

        public static void Start(string IP, int Port)
        {
            HttpServerThingy.Clear();
            // "ip" is the address to listen on. A public/router address is not on any of this PC's network cards
            // (home router, most VPS providers), and listening on it fails; listen on all addresses instead.
            IPAddress bind;
            if (!IPAddress.TryParse((IP ?? "").Trim(), out bind!))
            {
                Console.WriteLine($"[Network] \"ip\" in Files/configs/server.json is \"{IP}\", not an IP address: listening on all addresses (0.0.0.0).");
                bind = IPAddress.Any;
            }
            else if (!NetAddress.IsThisMachine(bind.ToString()))
            {
                Console.WriteLine($"[Network] \"ip\" {bind} is not an address of this PC (a public or router address?): listening on all addresses (0.0.0.0) instead.");
                bind = IPAddress.Any;
            }
            BoundAddress = bind;
            var https = ConfigController.Configs.Server?.Security?.Https ?? new Json.ServerConfig.HttpsConfig();
            if (https.Enabled)
                StartHttps(bind, Port, https, IP ?? "");
            else
                StartPlain(bind, Port, true);
            NetworkReport.Print(bind, Port);
            var methods = Assembly.GetExecutingAssembly().GetTypes().SelectMany(x => x.GetMethods()).ToArray();
            var basemethods = methods.Where(x => x.GetCustomAttribute<HTTPAttribute>() != null && x.ReturnType == typeof(bool)).ToArray();
            methods = basemethods.Where(x => x.GetCustomAttribute<HTTPAttribute>()!.method.Contains("GET")).ToArray();
            foreach (var method in methods)
            {
                if (method == null)
                    continue;
                var url = method.GetCustomAttribute<HTTPAttribute>()!.url;
                Utilities.Debug.PrintDebug(method.Name + $" ({url}) is added as an URL", "HTTPServer");
                HttpServerThingy.Add(url, method);
            }
            methods = basemethods.Where(x => x.GetCustomAttribute<HTTPAttribute>()!.method.Contains("POST")).ToArray();
            foreach (var method in methods)
            {
                if (method == null)
                    continue;
                var url = method.GetCustomAttribute<HTTPAttribute>()!.url;
                Utilities.Debug.PrintDebug(method.Name + $" ({url}) is added as an URL", "HTTPServer");
                HttpServerThingy.Add(url, method);
            }
            ServerMaintenance.Start(); // 0.5.0: session saves, idle character unload, memory line
        }

        static void StartPlain(IPAddress bind, int port, bool isPublic)
        {
            server = new HttpsBackendServer(bind, port);
            try
            {
                if (!server.Start())
                    Console.WriteLine($"[Network] The backend could not start listening on {bind}:{port}.");
                else
                    Console.WriteLine((isPublic ? "[HTTP] Server started on http://" : "[HTTP] Game-server listener (this PC only) on http://") + bind + ":" + port);
            }
            catch (SocketException ex)
            {
                Console.WriteLine($"[Network] The backend cannot listen on {bind}:{port}: {ex.SocketErrorCode}" +
                    (ex.SocketErrorCode == SocketError.AddressAlreadyInUse ? " (another server or program already uses this port)" : ""));
                if (isPublic) throw;
            }
        }

        /// <summary>
        /// 0.5.0 (2026-12-01), SPT's approach: HTTPS on the public port with certs/server.pfx, or a self-signed certificate
        /// made on first start (Web/HttpsCertificate). The game's WWW requests accept it. A plain-HTTP listener on
        /// 127.0.0.1 stays for game servers on this PC (Mono's WebClient in Unity 5.3 speaks TLS 1.0 only).
        /// </summary>
        static void StartHttps(IPAddress bind, int port, Json.ServerConfig.HttpsConfig cfg, string configuredIp)
        {
            var certificate = HttpsCertificate.Load(cfg, configuredIp);
            SslProtocols protocols = SslProtocols.Tls12;
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348) || !OperatingSystem.IsWindows())
                protocols |= SslProtocols.Tls13;
#pragma warning disable SYSLIB0039 // TLS 1.0/1.1 only on request (game servers on another PC)
            if (cfg.AllowLegacyTls)
                protocols |= SslProtocols.Tls | SslProtocols.Tls11;
#pragma warning restore SYSLIB0039
            var context = new SslContext(protocols, certificate);
            tlsServer = new TlsBackendServer(context, bind, port);
            try
            {
                if (!tlsServer.Start())
                    Console.WriteLine($"[Network] The backend could not start listening on {bind}:{port}.");
                else
                    Console.WriteLine($"[HTTPS] Server started on https://{bind}:{port} ({protocols})");
            }
            catch (SocketException ex)
            {
                Console.WriteLine($"[Network] The backend cannot listen on {bind}:{port}: {ex.SocketErrorCode}" +
                    (ex.SocketErrorCode == SocketError.AddressAlreadyInUse ? " (another server or program already uses this port)" : ""));
                throw;
            }
            LocalHttpPort = cfg.LocalHttpPort > 0 ? cfg.LocalHttpPort : port + 1;
            StartPlain(IPAddress.Loopback, LocalHttpPort, false);
        }

        public static void Stop()
        {
            server?.Stop();
            server?.Dispose();
            server = null;
            tlsServer?.Stop();
            tlsServer?.Dispose();
            tlsServer = null;
            ServerMaintenance.Stop();
            Console.WriteLine("[HTTPS] Server Stopped");
        }

        [HTTP("GET", "/test/{thing}")]
        public static bool TestParam(HttpRequest request, HttpsBackendSession session)
        {
            string resp = "test param: " + session.HttpParam["thing"];
            session.SendResponse(session.Response.MakeGetResponse(resp));
            return true;
        }

        [HTTP("GET", "/test")]
        public static bool Test(HttpRequest request, HttpsBackendSession session)
        {
            string resp = "test";
            session.SendResponse(session.Response.MakeGetResponse(resp));
            return true;
        }

        [HTTP("GET", "/getBundleList")]
        public static bool GetBundeList(HttpRequest request, HttpsBackendSession session)
        {
            Utils.PrintRequest(request, session);
            string resp = "[]"; //Need better handling on bundles
            return Utils.SendUnityResponse(session, resp);
        }

        [HTTP("GET", "/ServerInternalIPAddress")]
        public static bool ServerInternalIPAddress(HttpRequest request, HttpsBackendSession session)
        {
            string resp = ConfigController.Configs.Server.Ip;
            session.SendResponse(session.Response.MakeGetResponse(resp));
            return true;
        }

        [HTTP("GET", "/ServerExternalIPAddress")]
        public static bool ServerExternalIPAddress(HttpRequest request, HttpsBackendSession session)
        {
            string resp = ConfigController.Configs.Server.Ip;
            session.SendResponse(session.Response.MakeGetResponse(resp));
            return true;
        }

        public static HttpsBackendServer? GetServer()
        {
            return server;
        }

        /// <summary>The plain-HTTP server (name kept from before 0.5.0, when it was the only one).</summary>
        public class HttpsBackendServer : HttpServer
        {
            public HttpsBackendServer(IPAddress address, int port) : base(address, port) { }

            HttpsBackendSession? session;

            public HttpsBackendSession? GetSession()
            {
                return session;
            }

            protected override TcpSession CreateSession()
            {
                var plain = new PlainSession(this);
                session = plain.Backend;
                return plain;
            }

            protected override void OnError(SocketError error)
            {
                Console.WriteLine($"HTTP server caught an error: {error}");
            }
        }

        /// <summary>0.5.0: the HTTPS server (security.https.enabled).</summary>
        public class TlsBackendServer : HttpsServer
        {
            public TlsBackendServer(SslContext context, IPAddress address, int port) : base(context, address, port) { }

            protected override SslSession CreateSession() => new TlsSession(this);

            protected override void OnError(SocketError error)
            {
                Console.WriteLine($"HTTPS server caught an error: {error}");
            }
        }

        sealed class PlainSession : HttpSession
        {
            public readonly HttpsBackendSession Backend;

            public PlainSession(HttpServer server) : base(server)
            {
                Backend = new HttpsBackendSession(false, () => Socket, () => Response, r => base.SendResponse(r));
            }

            protected override void OnReceivedRequest(HttpRequest request) => Backend.Handle(request);

            protected override void OnReceivedRequestError(HttpRequest request, string error) => Console.WriteLine($"Request error: {error}");

            protected override void OnError(SocketError error) => Console.WriteLine($"HTTP session caught an error: {error}");
        }

        sealed class TlsSession : HttpsSession
        {
            public readonly HttpsBackendSession Backend;

            public TlsSession(HttpsServer server) : base(server)
            {
                Backend = new HttpsBackendSession(true, () => Socket, () => Response, r => base.SendResponse(r));
            }

            protected override void OnReceivedRequest(HttpRequest request) => Backend.Handle(request);

            protected override void OnReceivedRequestError(HttpRequest request, string error) => Console.WriteLine($"Request error: {error}");

            protected override void OnError(SocketError error)
            {
                // handshakes that fail (scanners, clients refusing the certificate) are common: not worth the console
                Utilities.Debug.PrintDebug($"HTTPS session error: {error}", "HTTPS");
            }
        }

        /// <summary>
        /// One client connection as the route handlers see it (headers, URL parameters, answer). 0.5.0 (2026-12-01): no
        /// longer a NetCoreServer session itself but a view of one, so the same handlers serve the HTTP and the HTTPS
        /// listener. Members kept from before: Headers, HttpParam, Response, SendResponse, Socket, HostHeader,
        /// LastRequest, ResponseSent.
        /// </summary>
        public class HttpsBackendSession
        {
            public Dictionary<string, string> HttpParam = new();
            public Dictionary<string, string> Headers = new();

            readonly Func<Socket> socket;
            readonly Func<HttpResponse> response;
            readonly Func<HttpResponse, long> send;

            /// <summary>The request came over the HTTPS listener.</summary>
            public bool IsHttps { get; }

            internal HttpsBackendSession(bool isHttps, Func<Socket> socket, Func<HttpResponse> response, Func<HttpResponse, long> send)
            {
                IsHttps = isHttps;
                this.socket = socket;
                this.response = response;
                this.send = send;
            }

            public Socket Socket => socket();

            public HttpResponse Response => response();

            HttpRequest? _request;

            public HttpRequest? LastRequest()
            {
                return _request;
            }

            /// <summary>2026-12-06: the current request's URL (unescaped, without "?retry="), for response filters.</summary>
            public string CurrentUrl = "";

            /// <summary>The caller's address ("1.2.3.4", IPv4-mapped IPv6 shortened), or null.</summary>
            public string? RemoteIp
            {
                get
                {
                    try
                    {
                        var ip = (Socket?.RemoteEndPoint as IPEndPoint)?.Address.ToString();
                        return ip == null ? null : NetAddress.Normalize(ip);
                    }
                    catch (ObjectDisposedException)
                    {
                        return null;
                    }
                }
            }

            public string RemoteEndPointText
            {
                get
                {
                    try { return Socket?.RemoteEndPoint?.ToString() ?? "?"; }
                    catch (ObjectDisposedException) { return "?"; }
                }
            }

            /// <summary>An answer to the current request has been sent (set by SendResponse below).</summary>
            public bool ResponseSent;

            public long SendResponse(HttpResponse response)
            {
                ResponseSent = true;
                return send(response);
            }

            /// <summary>The Host header the client used ("1.2.3.4:6969"), or "".</summary>
            public string HostHeader
            {
                get
                {
                    foreach (var pair in Headers)
                        if (pair.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)) return pair.Value;
                    return "";
                }
            }

            internal void Handle(HttpRequest request)
            {
                Headers.Clear();
                for (int i = 0; i < request.Headers; i++)
                {
                    var headerpart = request.Header(i);
                    Headers[headerpart.Item1] = headerpart.Item2;
                }
                string url = request.Url;
                url = Uri.UnescapeDataString(url);
                Utilities.Debug.PrintDebug(url);
                RequestContext.Begin(RemoteIp);
                try
                {
                    ClientServerInfo.Touch(Headers); // players online for /client/server/info

                    if (url.Contains("?retry="))
                    {
                        var retry = url.Split("?retry=");
                        Utilities.Debug.PrintDebug("Retreid: " + retry[1]);
                        url = retry[0];
                    }

                    // Modding API v2 (2026-12-06): the request, URL and parameters are set before mods and plugins see
                    // it (Utils.SendUnityResponse and session.HttpParam failed for plugins); mod routes first, then the
                    // older IPlugins (one at a time, the first that answers wins, an exception fails only the request)
                    _request = request;
                    CurrentUrl = url;
                    ResponseSent = false;
                    HttpParam = new Dictionary<string, string>();
                    if (Modding.ServerRoutes.TryHandle(url, request, this))
                        return;
                    if (PluginLoader.PluginHttpRequest(request, this))
                        return;

                    bool Sent = false;
                    foreach (var item in HttpServerThingy)
                    {
                        if (UrlHelper.Match(url, item.Key, out HttpParam) || item.Key == url)
                        {
                            Utilities.Debug.PrintDebug("Url Called function: " + item.Value.Name);
                            // 0.5.0: the whole request (headers with the session token, bodies with password hashes) was
                            // written to the log for every call; now method + URL, and only with debug on
                            if (ArgumentHandler.Debug)
                                Debug.logger.Log("REQUEST", request.Method + " " + url);
                            Sent = true;
                            // Reconstruction fix: an exception in a handler (e.g. a body that is not zlib/JSON) ended the
                            // whole backend process (unhandled on the socket thread). Now it fails only this request.
                            try { item.Value.Invoke(this, new object[] { request, this }); }
                            catch (Exception ex)
                            {
                                var inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                                Console.WriteLine($"[HTTP] {url} failed: {inner.GetType().Name}: {inner.Message}");
                                Debug.logger.Log("ERROR", url + "\n" + inner);
                                if (!ResponseSent)
                                {
                                    try { Utils.SendUnityResponse(this, ResponseControl.GetBody("null", 500, "Server error: " + inner.Message)); }
                                    catch (Exception) { }
                                }
                            }
                        }
                    }

                    // 0.5.0: unknown URLs (scanners on a public server) are noted only with debug on; the file grew forever
                    if (!Sent && ArgumentHandler.Debug)
                    {
                        try { File.AppendAllText("REQUESTED.txt", url + "\n"); } catch (Exception) { }
                    }

                    // Reconstruction fix: this empty "200 OK" used to follow every answer. On a kept-alive connection the
                    // client then read it as the answer to its next request (an empty reply). Only unanswered requests get it.
                    if (!ResponseSent)
                        SendResponse(Response.MakeOkResponse());
                }
                finally
                {
                    RequestContext.End();
                }
            }
        }
    }
}
