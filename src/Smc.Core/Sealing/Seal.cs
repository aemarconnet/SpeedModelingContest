using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Smc.Core.Sealing
{
    /// <summary>A sealed file was changed, swapped or opened with the wrong password.</summary>
    public sealed class SealException : Exception
    {
        public SealException(string message) : base(message) { }
    }

    /// <summary>
    /// Keys derived from the event's admin password (DESIGN.md 4.2). PBKDF2-SHA256 gives a
    /// master key; HMAC-SHA256 of the master key with fixed labels gives the encryption key,
    /// the MAC key and the password check stored in event.json. The check reveals nothing
    /// about the other two keys. Only ever held in memory.
    /// </summary>
    public sealed class SealKeys
    {
        public const int DefaultIterations = 200_000;
        public const int MinIterations = 10_000;
        public const int MinPasswordLength = 8;

        private SealKeys(byte[] enc, byte[] mac, string check)
        {
            Enc = enc;
            Mac = mac;
            Check = check;
        }

        internal byte[] Enc { get; }
        internal byte[] Mac { get; }

        /// <summary>Base64 password check, for event.json's adminPasswordCheck.</summary>
        public string Check { get; }

        /// <summary>About 0.4 s at the default iterations: call it off the UI thread.</summary>
        public static SealKeys Derive(string password, byte[] salt, int iterations)
        {
            if (password == null) throw new ArgumentNullException(nameof(password));
            if (salt == null || salt.Length < 16) throw new ArgumentException("The salt must be at least 16 bytes.", nameof(salt));
            if (iterations < MinIterations) throw new ArgumentOutOfRangeException(nameof(iterations), "At least " + MinIterations + " iterations.");
            byte[] master;
            using (var kdf = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256))
                master = kdf.GetBytes(32);
            try
            {
                using (var h = new HMACSHA256(master))
                {
                    var enc = h.ComputeHash(Encoding.ASCII.GetBytes("smc seal enc v1"));
                    var mac = h.ComputeHash(Encoding.ASCII.GetBytes("smc seal mac v1"));
                    var check = h.ComputeHash(Encoding.ASCII.GetBytes("smc password check v1"));
                    return new SealKeys(enc, mac, Convert.ToBase64String(check));
                }
            }
            finally
            {
                Array.Clear(master, 0, master.Length);
            }
        }

        /// <summary>Constant-time comparison with a stored password check.</summary>
        public bool Matches(string storedCheck)
        {
            byte[] stored;
            try { stored = Convert.FromBase64String(storedCheck ?? ""); }
            catch (FormatException) { return false; }
            return Seal.FixedTimeEquals(stored, Convert.FromBase64String(Check));
        }

        public static byte[] NewSalt() => Seal.Random(16);

        /// <summary>
        /// The file keys only, for an event's unlock file (DESIGN.md 4.2): they open the sealed
        /// files but can't be turned back into the password, so they don't pass the password check.
        /// </summary>
        public byte[] ExportFileKeys()
        {
            var b = new byte[Enc.Length + Mac.Length];
            Buffer.BlockCopy(Enc, 0, b, 0, Enc.Length);
            Buffer.BlockCopy(Mac, 0, b, Enc.Length, Mac.Length);
            return b;
        }

        /// <summary>Keys from <see cref="ExportFileKeys"/>. Their <see cref="Check"/> matches no password.</summary>
        public static SealKeys FromFileKeys(byte[] fileKeys)
        {
            if (fileKeys == null || fileKeys.Length != 64) throw new SealException("The unlock file isn't valid.");
            var enc = new byte[32];
            var mac = new byte[32];
            Buffer.BlockCopy(fileKeys, 0, enc, 0, 32);
            Buffer.BlockCopy(fileKeys, 32, mac, 0, 32);
            return new SealKeys(enc, mac, "");
        }
    }

    /// <summary>
    /// Sealed blobs: AES-256-CBC, then HMAC-SHA256 over everything (encrypt-then-MAC), all
    /// built into .NET 4.8. The MAC also covers a label naming what the blob is
    /// ("&lt;eventId&gt;/drawing/1"), so sealed files can't be swapped between parts or events.
    /// Layout: "SMCSEAL1" | IV (16) | ciphertext | tag (32).
    /// </summary>
    public static class Seal
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("SMCSEAL1");
        private const int IvLength = 16;
        private const int TagLength = 32;

        public static byte[] Close(SealKeys keys, string label, byte[] plain)
        {
            if (plain == null) throw new ArgumentNullException(nameof(plain));
            var iv = Random(IvLength);
            byte[] cipher;
            using (var aes = NewAes(keys, iv))
            using (var enc = aes.CreateEncryptor())
                cipher = enc.TransformFinalBlock(plain, 0, plain.Length);

            var output = new byte[Magic.Length + IvLength + cipher.Length + TagLength];
            Buffer.BlockCopy(Magic, 0, output, 0, Magic.Length);
            Buffer.BlockCopy(iv, 0, output, Magic.Length, IvLength);
            Buffer.BlockCopy(cipher, 0, output, Magic.Length + IvLength, cipher.Length);
            var tag = Tag(keys, label, output, output.Length - TagLength);
            Buffer.BlockCopy(tag, 0, output, output.Length - TagLength, TagLength);
            return output;
        }

        /// <summary>Checks the tag first, then decrypts. Throws <see cref="SealException"/> if anything is off.</summary>
        public static byte[] Open(SealKeys keys, string label, byte[] sealedBytes)
        {
            if (sealedBytes == null || sealedBytes.Length < Magic.Length + IvLength + 16 + TagLength)
                throw new SealException("Not a sealed file (too short).");
            for (var i = 0; i < Magic.Length; i++)
                if (sealedBytes[i] != Magic[i]) throw new SealException("Not a sealed file.");

            var bodyLength = sealedBytes.Length - TagLength;
            var expected = Tag(keys, label, sealedBytes, bodyLength);
            var actual = new byte[TagLength];
            Buffer.BlockCopy(sealedBytes, bodyLength, actual, 0, TagLength);
            if (!FixedTimeEquals(expected, actual))
                throw new SealException("The sealed file '" + label + "' was changed, belongs to another part or event, or the password is wrong.");

            var iv = new byte[IvLength];
            Buffer.BlockCopy(sealedBytes, Magic.Length, iv, 0, IvLength);
            var cipherOffset = Magic.Length + IvLength;
            try
            {
                using (var aes = NewAes(keys, iv))
                using (var dec = aes.CreateDecryptor())
                    return dec.TransformFinalBlock(sealedBytes, cipherOffset, bodyLength - cipherOffset);
            }
            catch (CryptographicException ex)
            {
                throw new SealException("The sealed file '" + label + "' couldn't be decrypted: " + ex.Message);
            }
        }

        public static byte[] OpenFile(SealKeys keys, string label, string path) => Open(keys, label, File.ReadAllBytes(path));

        internal static byte[] Random(int length)
        {
            var b = new byte[length];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return b;
        }

        internal static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            var diff = 0;
            for (var i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static Aes NewAes(SealKeys keys, byte[] iv)
        {
            var aes = Aes.Create();
            aes.KeySize = 256;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = keys.Enc;
            aes.IV = iv;
            return aes;
        }

        // HMAC(label length | label | magic | IV | ciphertext).
        private static byte[] Tag(SealKeys keys, string label, byte[] data, int count)
        {
            var labelBytes = Encoding.UTF8.GetBytes(label ?? "");
            using (var h = new HMACSHA256(keys.Mac))
            {
                var length = BitConverter.GetBytes(labelBytes.Length);
                h.TransformBlock(length, 0, length.Length, null, 0);
                h.TransformBlock(labelBytes, 0, labelBytes.Length, null, 0);
                h.TransformFinalBlock(data, 0, count);
                return h.Hash;
            }
        }
    }
}
