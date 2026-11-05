using System;
using System.Security.Cryptography;
using System.Text;

namespace Smc.Core.Delivery
{
    /// <summary>
    /// Station-to-host requests carry X-SMC-Signature: HMAC-SHA256(networkKey, METHOD \n PATH \n
    /// SHA256(body)) in hex (DESIGN.md 11). The network key is in event.sealed, so only an unlocked
    /// station can post. There is no timestamp: station clocks may drift, and a replayed request
    /// changes nothing because every write is idempotent.
    /// </summary>
    public static class RequestSignature
    {
        public const string Header = "X-SMC-Signature";
        public const string StationHeader = "X-SMC-Station";

        public static string Sign(byte[] networkKey, string method, string path, byte[] body)
        {
            string bodyHash;
            using (var sha = SHA256.Create()) bodyHash = Hex(sha.ComputeHash(body ?? Array.Empty<byte>()));
            using (var hmac = new HMACSHA256(networkKey))
                return Hex(hmac.ComputeHash(Encoding.UTF8.GetBytes(method.ToUpperInvariant() + "\n" + path + "\n" + bodyHash)));
        }

        public static bool Verify(byte[] networkKey, string method, string path, byte[] body, string? signature)
        {
            if (string.IsNullOrEmpty(signature)) return false;
            var expected = Encoding.ASCII.GetBytes(Sign(networkKey, method, path, body));
            var actual = Encoding.ASCII.GetBytes(signature!.Trim().ToLowerInvariant());
            if (expected.Length != actual.Length) return false;
            var diff = 0;
            for (var i = 0; i < expected.Length; i++) diff |= expected[i] ^ actual[i];
            return diff == 0;
        }

        private static string Hex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }
    }
}
