using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Smc.App.Drawings;
using Smc.Core;
using Smc.Core.Events;
using Smc.Core.Sealing;
using Smc.SolidWorks;
using Smc.SolidWorks.Grading;

namespace Smc.App.Prepare
{
    /// <summary>What Prepare Event needs (DESIGN.md 13).</summary>
    internal sealed class PrepareRequest
    {
        /// <summary>The rules. Each stage's Drawing and Key are full paths to the plain PDF and SLDPRT.</summary>
        public EventConfig Settings { get; set; } = new EventConfig();

        public string? ReadmePath { get; set; }
        public string? TemplatePath { get; set; }
        public string Password { get; set; } = "";

        /// <summary>The folder the event folder goes in (normally events\ beside the app).</summary>
        public string EventsFolder { get; set; } = "";

        /// <summary>Replace an event folder with the same ID (the old one is renamed, not deleted).</summary>
        public bool Replace { get; set; }

        /// <summary>Point this PC's station.json at the new event.</summary>
        public bool UseOnThisStation { get; set; }

        /// <summary>Write the unlock file, so stations open without the password (default on).</summary>
        public bool OpenWithoutPassword { get; set; } = true;
    }

    /// <summary>
    /// Prepare Event (DESIGN.md 13): checks the drawings, measures and self-grades each key in
    /// SolidWorks, then seals everything with the admin password into events\&lt;id&gt;.
    /// </summary>
    internal static class EventPreparer
    {
        public static readonly string AppFolder = AppDomain.CurrentDomain.BaseDirectory;

        public static string DefaultEventsFolder => Path.Combine(AppFolder, "events");

        /// <summary>Problems a person can fix before anything slow starts; empty if none.</summary>
        public static List<string> Check(PrepareRequest r)
        {
            var problems = new List<string>();
            var s = r.Settings;
            if (string.IsNullOrWhiteSpace(s.Name)) problems.Add("Give the event a name.");
            if (string.IsNullOrWhiteSpace(s.EventId) || s.EventId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || s.EventId.StartsWith(".", StringComparison.Ordinal))
                problems.Add("The event ID must be usable as a folder name (letters, digits and dashes).");
            if (s.Stages.Count == 0) problems.Add("Add at least one part.");
            for (var i = 0; i < s.Stages.Count; i++)
            {
                var st = s.Stages[i];
                var part = "Part " + (i + 1);
                if (!File.Exists(st.Drawing)) problems.Add(part + ": choose the drawing (PDF).");
                else if (!st.Drawing.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) problems.Add(part + ": the drawing must be a PDF.");
                if (!File.Exists(st.Key)) problems.Add(part + ": choose the answer key (SLDPRT).");
                else if (!st.Key.EndsWith(".sldprt", StringComparison.OrdinalIgnoreCase)) problems.Add(part + ": the answer key must be a SOLIDWORKS part (.SLDPRT).");
            }
            if (s.Stages.Select(x => x.Key).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).Count() < s.Stages.Count(x => File.Exists(x.Key)))
                problems.Add("Each part needs its own answer key file.");
            if (s.TimeLimitSec < 0) problems.Add("The time limit can't be negative.");
            if (s.BrainstormSec < 0) problems.Add("The brainstorm can't be negative.");
            if (s.Tiers.T1ErrPct <= 0 || s.Tiers.T2ErrPct < s.Tiers.T1ErrPct) problems.Add("The Tier 2 limit must be at least the Tier 1 limit, and both above 0.");
            if (r.TemplatePath != null && !File.Exists(r.TemplatePath)) problems.Add("The part template wasn't found.");
            if (r.TemplatePath != null && !r.TemplatePath.EndsWith(".prtdot", StringComparison.OrdinalIgnoreCase)) problems.Add("The part template must be a .prtdot file.");
            if (r.ReadmePath != null && !File.Exists(r.ReadmePath)) problems.Add("The README file wasn't found.");
            if (r.Password.Length < SealKeys.MinPasswordLength) problems.Add("The admin password needs at least " + SealKeys.MinPasswordLength + " characters.");
            var validId = !string.IsNullOrWhiteSpace(s.EventId) && s.EventId.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
            if (validId && !r.Replace && Directory.Exists(Path.Combine(r.EventsFolder, s.EventId)))
                problems.Add("An event called '" + s.EventId + "' already exists in " + r.EventsFolder + ". Change the event ID, or tick Replace.");
            return problems;
        }

        /// <summary>Runs the whole preparation; returns the sealed event folder.</summary>
        public static async Task<string> RunAsync(PrepareRequest r, Action<string> progress)
        {
            var problems = Check(r);
            if (problems.Count > 0) throw new InvalidOperationException(string.Join(" ", problems));
            var s = r.Settings;

            progress("Checking the drawings...");
            var drawings = new List<byte[]>();
            for (var i = 0; i < s.Stages.Count; i++)
            {
                var bytes = File.ReadAllBytes(s.Stages[i].Drawing);
                int pages;
                try
                {
                    using (var pdf = await PdfDrawing.LoadAsync(bytes)) pages = pdf.PageCount;
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("Part " + (i + 1) + "'s drawing can't be shown: " + ex.Message, ex);
                }
                if (pages < 1) throw new InvalidOperationException("Part " + (i + 1) + "'s drawing has no pages.");
                drawings.Add(bytes);
                progress(string.Format("  Part {0}: {1} ({2} page{3})", i + 1, Path.GetFileName(s.Stages[i].Drawing), pages, pages == 1 ? "" : "s"));
            }

            progress("Starting SolidWorks and checking the answer keys: each one must grade Tier 1 against itself...");
            EventKeys keys;
            using (var session = new SwSession())
            {
                try
                {
                    keys = await session.PrepareEventAsync(s.Stages.Select(x => x.Key).ToList(), selfTest: true, s.Integrity.ForbiddenFeatureTypes);
                }
                finally
                {
                    try { await session.ExitIfLaunchedAsync(); } catch (Exception ex) { Log.Warn("Closing SolidWorks: " + ex.Message); }
                }
            }
            for (var i = 0; i < keys.Keys.Count; i++)
            {
                var k = keys.Keys[i];
                progress(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Part {0} key: {1:F3} g, {2:F1} mm3, {3}; self-test passed",
                    i + 1, k.MassG, k.VolumeMm3, k.Material.Length > 0 ? k.Material : "no material"));
            }
            foreach (var w in keys.Warnings) progress("  Warning: " + w);

            progress("Sealing the drawings and keys with the admin password...");
            var request = new SealRequest
            {
                Settings = s,
                Drawings = drawings,
                Keys = s.Stages.Select(x => File.ReadAllBytes(x.Key)).ToList(),
                Metrics = keys.Keys.Select(Metrics).ToList(),
                ReadmePath = r.ReadmePath,
                TemplatePath = r.TemplatePath,
                Password = r.Password,
                OpenWithoutPassword = r.OpenWithoutPassword,
                PreparedWith = "Speed Modeling Contest " + AppInfo.Version + ", " + keys.Connection.Display,
            };
            var folder = await Task.Run(() => EventSealer.Write(r.EventsFolder, request, r.Replace));
            progress("Sealed event written to " + folder + ", and checked: it unlocks with the password and reads back.");
            progress(r.OpenWithoutPassword
                ? "Stations open it without the password (event.unlock is in the folder); the password is still needed for staff actions."
                : "Stations ask for the password when they start.");

            if (r.UseOnThisStation)
            {
                var station = StationConfig.Load(AppFolder) ?? new StationConfig();
                station.Event = Relative(folder);
                station.Save(AppFolder);
                progress("This station now runs '" + s.Name + "' (station.json updated).");
            }
            progress("Done. " + NextStep(r.UseOnThisStation));
            return folder;
        }

        /// <summary>What to do with a freshly prepared exam. Stations get it from the host when they join; copying the folder is only for PCs with no host.</summary>
        public static string NextStep(bool stationHere) =>
            (stationHere
                ? "This PC runs it as a contest station when this window closes."
                : "Next: close this window and choose Host a contest (or Run on this PC only).") +
            " Other contest PCs need only the app: they get the exam with Join a contest, the host's join code and this password." +
            " Without a host, copy the exam folder into events\\ beside the app on each PC.";

        public static KeyMetrics Metrics(PartMeasure m) => new KeyMetrics
        {
            MassG = m.MassG,
            VolumeMm3 = m.VolumeMm3,
            Material = m.Material,
            GyrationMm = m.GyrationMm.ToArray(),
        };

        /// <summary>A plain event folder as a request: its files as full paths (CLI and "Load settings").</summary>
        public static PrepareRequest FromPlainEvent(EventConfig plain)
        {
            var settings = plain.Clone();
            settings.AdminPasswordCheck = "";
            settings.KdfSalt = "";
            settings.KdfIterations = 0;
            for (var i = 0; i < settings.Stages.Count; i++)
            {
                settings.Stages[i].Drawing = plain.IsSealed ? "" : plain.Resolve(plain.Stages[i].Drawing);
                settings.Stages[i].Key = plain.IsSealed ? "" : plain.Resolve(plain.Stages[i].Key);
            }
            settings.Template = "";
            var readme = Path.Combine(plain.Folder, "README.TXT");
            return new PrepareRequest
            {
                Settings = settings,
                TemplatePath = plain.TemplatePath,
                ReadmePath = File.Exists(readme) ? readme : null,
                EventsFolder = DefaultEventsFolder,
            };
        }

        private static string Relative(string folder)
        {
            var app = AppFolder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return folder.StartsWith(app, StringComparison.OrdinalIgnoreCase) ? folder.Substring(app.Length) : folder;
        }
    }
}
