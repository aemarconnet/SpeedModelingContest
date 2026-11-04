using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Smc.Core
{
    /// <summary>
    /// The normalized identity of an entrant's email address or cell number,
    /// used to enforce "once per person" (DESIGN.md section 9).
    /// </summary>
    public static class ContactKey
    {
        private static readonly Regex EmailPattern =
            new Regex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.CultureInvariant);

        private const string PhoneSeparators = " +-().";

        /// <summary>
        /// Turns what the entrant typed into a key such as
        /// <c>email:jane@example.com</c> or <c>phone:5551234567</c>.
        /// Returns false with a message the entrant can act on.
        /// </summary>
        public static bool TryNormalize(string? input, out string key, out string error)
        {
            key = "";
            error = "";
            var s = (input ?? "").Trim();

            if (s.Length == 0)
            {
                error = "Enter an email address or a cell number.";
                return false;
            }

            if (s.IndexOf('@') >= 0)
            {
                if (!EmailPattern.IsMatch(s))
                {
                    error = "That email address doesn't look complete.";
                    return false;
                }
                key = "email:" + s.ToLowerInvariant();
                return true;
            }

            var digits = new StringBuilder(s.Length);
            foreach (var c in s)
            {
                if (c >= '0' && c <= '9')
                {
                    digits.Append(c);
                }
                else if (PhoneSeparators.IndexOf(c) < 0)
                {
                    error = "A cell number can only contain digits, spaces and + - ( ) .";
                    return false;
                }
            }

            var d = digits.ToString();
            // North American numbers are often typed with a leading 1.
            if (d.Length == 11 && d[0] == '1') d = d.Substring(1);
            if (d.Length < 10 || d.Length > 15)
            {
                error = "A cell number needs 10 to 15 digits.";
                return false;
            }

            key = "phone:" + d;
            return true;
        }

        /// <summary>
        /// Salted SHA-256 of a contact key, lower-case hex. Shared registries
        /// hold this instead of the raw contact (DESIGN.md section 10).
        /// </summary>
        public static string Hash(string key, string eventSalt)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(eventSalt + "\n" + key));
                var hex = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes) hex.Append(b.ToString("x2"));
                return hex.ToString();
            }
        }
    }
}
