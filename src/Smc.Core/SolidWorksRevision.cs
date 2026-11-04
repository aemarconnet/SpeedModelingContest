using System.Globalization;

namespace Smc.Core
{
    /// <summary>
    /// A SOLIDWORKS revision as returned by <c>ISldWorks.RevisionNumber()</c>,
    /// e.g. "34.3.2" = SOLIDWORKS 2026 SP3.2 (major version + 1992 = year).
    /// </summary>
    public sealed class SolidWorksRevision
    {
        private SolidWorksRevision(int major, int servicePack, int minor)
        {
            Major = major;
            ServicePack = servicePack;
            Minor = minor;
        }

        /// <summary>Oldest SOLIDWORKS the app supports (DESIGN.md 6.1, agreed 2026-11-04).</summary>
        public const int MinimumSupportedYear = 2022;

        public int Major { get; }
        public int ServicePack { get; }
        public int Minor { get; }
        public int Year => Major + 1992;
        public bool IsSupported => Year >= MinimumSupportedYear;

        public static bool TryParse(string? text, out SolidWorksRevision? revision)
        {
            revision = null;
            var parts = (text ?? "").Trim().Split('.');
            if (parts.Length < 1) return false;

            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) || major < 1)
                return false;
            var sp = 0;
            var minor = 0;
            if (parts.Length > 1 && !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out sp))
                return false;
            if (parts.Length > 2 && !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out minor))
                return false;

            revision = new SolidWorksRevision(major, sp, minor);
            return true;
        }

        public override string ToString() =>
            string.Format(CultureInfo.InvariantCulture, "SOLIDWORKS {0} SP{1}.{2}", Year, ServicePack, Minor);
    }
}
