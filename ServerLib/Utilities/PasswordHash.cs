using System.Security.Cryptography;
using System.Text;

namespace ServerLib.Utilities
{
    /// <summary>
    /// 0.5.0 (2026-12-01): stored passwords. The game client sends the MD5 hex of the typed password (LoginScreen.method_4);
    /// the backend stores PBKDF2-SHA256 of that value with a random 16-byte salt and 100 000 iterations:
    /// "pbkdf2-sha256$100000$&lt;salt base64&gt;$&lt;hash base64&gt;". Older account.json files keep the client value as is
    /// (or its MD5 again with custom.json useSha1); those still verify and are converted at the next login.
    /// </summary>
    public static class PasswordHash
    {
        public const string Prefix = "pbkdf2-sha256$";
        public const int Iterations = 100000;
        const int SaltBytes = 16;
        const int HashBytes = 32;

        public static string Create(string clientHash)
        {
            byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
            byte[] hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(clientHash ?? ""), salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
            return Prefix + Iterations + "$" + Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(hash);
        }

        public static bool IsHashed(string? stored) => stored != null && stored.StartsWith(Prefix, StringComparison.Ordinal);

        /// <summary>A PBKDF2 value against the client's hash (constant-time compare).</summary>
        public static bool Verify(string? stored, string? clientHash)
        {
            if (!IsHashed(stored) || clientHash == null) return false;
            var parts = stored!.Split('$');
            if (parts.Length != 4 || !int.TryParse(parts[1], out int iterations) || iterations < 1000) return false;
            try
            {
                byte[] salt = Convert.FromBase64String(parts[2]);
                byte[] expected = Convert.FromBase64String(parts[3]);
                byte[] actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(clientHash), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
                return CryptographicOperations.FixedTimeEquals(actual, expected);
            }
            catch (FormatException)
            {
                return false;
            }
        }

        /// <summary>Constant-time string compare for secrets and legacy plain values.</summary>
        public static bool SameSecret(string? a, string? b)
        {
            if (a == null || b == null) return false;
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
        }

        /// <summary>Random lowercase hex of this many bytes (tokens, tickets, match secrets).</summary>
        public static string RandomHex(int bytes)
        {
            return Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();
        }

        public static string Sha256Hex(string value)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value ?? ""))).ToLowerInvariant();
        }

        /// <summary>MD5 hex like the game client makes of a typed password (console registeruser).</summary>
        public static string ClientHashOf(string typed)
        {
            return Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(typed ?? ""))).ToLowerInvariant();
        }
    }
}
