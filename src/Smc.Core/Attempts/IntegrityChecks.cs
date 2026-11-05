using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Smc.Core.Events;

namespace Smc.Core.Attempts
{
    /// <summary>The integrity checks that need no SolidWorks (DESIGN.md 8).</summary>
    public static class IntegrityChecks
    {
        /// <summary>
        /// Slack for the DateCreated check: SolidWorks keeps whole seconds, and the part is
        /// created a moment after the attempt starts.
        /// </summary>
        public static readonly TimeSpan CreatedTolerance = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Soft check: features (not from the template) that SolidWorks says were created before
        /// the attempt started, e.g. a part built beforehand and passed off as the attempt's.
        /// DateCreated is local time in the PC's own format, compared with the start on the
        /// same PC, so time zones don't matter. <paramref name="unreadable"/> counts dates
        /// that couldn't be parsed.
        /// </summary>
        public static List<string> CreatedBeforeStart(IEnumerable<FeatureEntry> features, DateTime startedLocal, CultureInfo culture, out int unreadable)
        {
            unreadable = 0;
            var flags = new List<string>();
            foreach (var f in features)
            {
                if (f.Template || f.Created.Length == 0) continue;
                if (!TryParseCreated(f.Created, culture, out var created))
                {
                    unreadable++;
                    continue;
                }
                if (created < startedLocal - CreatedTolerance)
                    flags.Add(string.Format(culture, "{0} ({1}) is dated {2}, before the attempt started at {3:G}", f.Name, f.Type, f.Created, startedLocal));
            }
            return flags;
        }

        public static bool TryParseCreated(string text, CultureInfo culture, out DateTime value) =>
            DateTime.TryParse(text, culture, DateTimeStyles.AssumeLocal | DateTimeStyles.AllowWhiteSpaces, out value)
            || DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AllowWhiteSpaces, out value);

        /// <summary>
        /// Documents the participant opened in SolidWorks during the attempt. Anything from the
        /// contest's own folders (other entrants' parts and overlays, keys) is a hard flag: the
        /// result waits for staff. Anything else is soft, for staff to judge.
        /// </summary>
        public static (List<string> Hard, List<string> Soft) OpenedDocuments(IEnumerable<string> paths, string appFolder)
        {
            var hard = new List<string>();
            var soft = new List<string>();
            var app = Path.GetFullPath(appFolder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var full = Path.GetFullPath(path);
                if (full.StartsWith(app, StringComparison.OrdinalIgnoreCase) || TempKeyFiles.IsKeyPath(full))
                    hard.Add("opened " + full + " (a contest file) during the attempt");
                else
                    soft.Add("opened " + full + " during the attempt");
            }
            return (hard, soft);
        }
    }
}
