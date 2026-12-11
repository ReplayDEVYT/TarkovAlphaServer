using ServerLib.Utilities;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ServerLib.Web
{
    /// <summary>
    /// 0.5.0 (2026-12-01): the HTTPS certificate (security.https). certs/server.pfx (pfxPath, pfxPassword) when it exists,
    /// e.g. a Let's Encrypt certificate from win-acme exported as .pfx; otherwise a self-signed RSA-2048 certificate
    /// (SAN: the configured ip, certHosts, localhost, 127.0.0.1, this PC's name and addresses; 10 years) is made on
    /// first start and saved there, like SPT's server does. The game client (Unity WWW) accepts a self-signed one.
    /// The SHA-256 fingerprint is printed at every start.
    /// </summary>
    public static class HttpsCertificate
    {
        public static string Fingerprint { get; private set; } = "";

        public static X509Certificate2 Load(Json.ServerConfig.HttpsConfig cfg, string configuredIp)
        {
            string path = string.IsNullOrWhiteSpace(cfg.PfxPath) ? "certs/server.pfx" : cfg.PfxPath;
            string password = cfg.PfxPassword ?? "";
            X509Certificate2 certificate;
            if (File.Exists(path))
            {
                certificate = new X509Certificate2(path, password, X509KeyStorageFlags.Exportable);
                Debug.PrintInfo($"Certificate {path}: {certificate.Subject}, valid until {certificate.NotAfter:yyyy-MM-dd}", "HTTPS");
                if (certificate.NotAfter < DateTime.Now)
                    Debug.PrintError($"The certificate {path} has EXPIRED ({certificate.NotAfter:yyyy-MM-dd}). Renew it (win-acme) or delete it to get a new self-signed one.", "HTTPS");
                else if (certificate.NotAfter < DateTime.Now.AddDays(14))
                    Debug.PrintWarn($"The certificate {path} expires on {certificate.NotAfter:yyyy-MM-dd}.", "HTTPS");
            }
            else
            {
                certificate = CreateSelfSigned(configuredIp, cfg.CertHosts ?? new List<string>());
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, password));
                // reload from the file: a key made in memory cannot be used by SslStream on Windows
                certificate = new X509Certificate2(path, password, X509KeyStorageFlags.Exportable);
                Debug.PrintInfo($"Made a self-signed certificate: {path} ({certificate.Subject})", "HTTPS");
            }
            if (!certificate.HasPrivateKey)
                throw new InvalidOperationException($"The certificate {path} has no private key (export it from win-acme as .pfx with the key).");
            Fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            Debug.PrintInfo("Certificate SHA-256 fingerprint: " + Fingerprint, "HTTPS");
            return certificate;
        }

        static X509Certificate2 CreateSelfSigned(string configuredIp, List<string> extraHosts)
        {
            using var rsa = RSA.Create(2048);
            string cn = !string.IsNullOrWhiteSpace(configuredIp) && configuredIp != "0.0.0.0" ? configuredIp.Trim() : Dns.GetHostName();
            var request = new CertificateRequest("CN=" + cn + ", O=EFT Alpha server", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string? host)
            {
                host = (host ?? "").Trim();
                if (host.Length == 0 || host == "0.0.0.0" || !names.Add(host)) return;
                if (IPAddress.TryParse(host, out var ip)) san.AddIpAddress(ip);
                else san.AddDnsName(host);
            }
            Add(configuredIp);
            foreach (var h in extraHosts) Add(h);
            Add("localhost");
            Add("127.0.0.1");
            try { Add(Dns.GetHostName()); } catch (Exception) { }
            foreach (var ip in NetAddress.LocalIPv4()) Add(ip.ToString());
            request.CertificateExtensions.Add(san.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
            var now = DateTimeOffset.UtcNow;
            return request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        }
    }
}
