using System;
using System.Collections.Generic;

namespace Smc.Core.Attempts
{
    public enum AttemptStatus
    {
        InProgress,
        Graded,
        NeedsReview,
        DQIntegrity,
        Voided,
        Aborted,
    }

    public sealed class Entrant
    {
        public string Name { get; set; } = "";
        public string Contact { get; set; } = "";
        public string ContactKey { get; set; } = "";
        public string Company { get; set; } = "";
        public bool Consent { get; set; }
    }

    public sealed class FeatureEntry
    {
        public string Name { get; set; } = "";
        public string Type { get; set; } = "";

        /// <summary>SolidWorks' DateCreated, in the PC's own date format.</summary>
        public string Created { get; set; } = "";

        /// <summary>Came with the part template (planes, origin), so its date says nothing.</summary>
        public bool Template { get; set; }
    }

    /// <summary>
    /// One silent screenshot of the participant's SolidWorks window (DESIGN.md 5.4), taken
    /// when they finish a sketch, add a feature or submit: the frames of the process video.
    /// </summary>
    public sealed class ProcessShot
    {
        /// <summary>Contest clock (all parts so far) when it was taken.</summary>
        public long ClockMs { get; set; }

        /// <summary>
        /// "sketch" (a sketch just before it was exited, dimensions showing), "settings" (a feature's
        /// PropertyManager just before OK), "feature" (the feature just made) or "submit".
        /// </summary>
        public string Kind { get; set; } = "";

        /// <summary>What was finished: "Sketch1", "Boss-Extrude1 (settings)", "Boss-Extrude1", "Submitted".</summary>
        public string Label { get; set; } = "";

        /// <summary>The JPEG, relative to the attempt folder (process\0003-feature.jpg), so the folder can move.</summary>
        public string File { get; set; } = "";

        /// <summary>
        /// "screen": the window as the participant saw it. "view": SolidWorks' own render of
        /// the graphics area, used when the screen couldn't be read (a locked PC).
        /// </summary>
        public string Source { get; set; } = "";
    }

    /// <summary>One graded stage (DESIGN.md 9).</summary>
    public sealed class StageRecord
    {
        public int Index { get; set; }
        public string Title { get; set; } = "";
        public long ElapsedMs { get; set; }

        /// <summary>Time staff or a recovery took off <see cref="ElapsedMs"/> (a crash's downtime, DESIGN.md 15).</summary>
        public long CreditedMs { get; set; }

        public bool AutoSubmitted { get; set; }

        /// <summary>Brainstorm used before this part (not in <see cref="ElapsedMs"/>); 0 if none.</summary>
        public long BrainstormMs { get; set; }

        /// <summary>What ended the brainstorm: "time", "participant", "solidworks" (early use); empty if none.</summary>
        public string BrainstormEndedBy { get; set; } = "";

        public DateTime SubmittedUtc { get; set; }
        public double MassG { get; set; }
        public double VolumeMm3 { get; set; }
        public string Material { get; set; } = "";
        public double MassDevPct { get; set; }
        public double VolumeDevPct { get; set; }
        public double ErrorPct { get; set; }
        public double? OverlapPct { get; set; }
        public double MissingMm3 { get; set; }
        public double ExtraMm3 { get; set; }
        public string Alignment { get; set; } = "";
        public int Tier { get; set; }
        public double Tier3Score { get; set; }
        public string Reason { get; set; } = "";
        public bool NeedsReview { get; set; }
        public List<string> Notes { get; set; } = new List<string>();
        public List<string> IntegrityHard { get; set; } = new List<string>();
        public List<string> IntegritySoft { get; set; } = new List<string>();
        public List<FeatureEntry> Features { get; set; } = new List<FeatureEntry>();

        /// <summary>Process shots taken while this part was modeled, in order.</summary>
        public List<ProcessShot> Shots { get; set; } = new List<ProcessShot>();

        public string PartFile { get; set; } = "";
        public string OverlayImage { get; set; } = "";
        public string OverlayPart { get; set; } = "";
        public string Grader { get; set; } = "";
        public string SolidWorks { get; set; } = "";
        public bool Passed => Tier >= 1 && Tier <= 2;
    }

    public sealed class AttemptFinal
    {
        public int Tier { get; set; }
        public long TotalMs { get; set; }
        public double ErrorPct { get; set; }

        /// <summary>Tier 3 accuracy score (lower is better); also kept for Tiers 1-2.</summary>
        public double Tier3Score { get; set; }

        public int StagesPassed { get; set; }
    }

    /// <summary>
    /// The contest clock as last saved while modeling (every few seconds), so an attempt can
    /// resume after the app crashes, with only the time up to the crash counted (DESIGN.md 15).
    /// </summary>
    public sealed class AttemptClock
    {
        public long ElapsedMs { get; set; }

        /// <summary>The part being modeled (0-based), and the clock when it started.</summary>
        public int StageIndex { get; set; }

        public long StageStartMs { get; set; }
        public DateTime SavedUtc { get; set; }

        /// <summary>Features that came with the template, for the date check after resuming.</summary>
        public List<string> TemplateFeatures { get; set; } = new List<string>();
    }

    /// <summary>attempt.json: the whole record of one entrant's attempt.</summary>
    public sealed class Attempt
    {
        public int Schema { get; set; } = 1;

        /// <summary>
        /// Goes up each time the station saves the record. Delivery (DESIGN.md 10) uses it so a
        /// re-sent attempt replaces an older copy at the host, never the reverse.
        /// </summary>
        public int Revision { get; set; }

        public string AttemptId { get; set; } = Guid.NewGuid().ToString("N");
        public string EventId { get; set; } = "";
        public string StationId { get; set; } = "";
        public Entrant Entrant { get; set; } = new Entrant();
        public AttemptStatus Status { get; set; } = AttemptStatus.InProgress;
        public DateTime StartedUtc { get; set; }
        public DateTime? FinishedUtc { get; set; }
        public int StageCount { get; set; } = 1;
        public List<StageRecord> Stages { get; set; } = new List<StageRecord>();
        public AttemptFinal? Final { get; set; }

        /// <summary>The process video (DESIGN.md 5.4), made after the attempt; empty if none.</summary>
        public string ProcessVideo { get; set; } = "";

        public List<string> AdminNotes { get; set; } = new List<string>();

        /// <summary>Every staff decision on this attempt (DESIGN.md 13); travels with it to the host.</summary>
        public List<AdminAction> AdminHistory { get; set; } = new List<AdminAction>();

        /// <summary>The live part while modeling: a random temp path, off the data folder (DESIGN.md 8). Empty once finished.</summary>
        public string LivePath { get; set; } = "";

        /// <summary>The last saved clock while in progress; null once finished.</summary>
        public AttemptClock? Clock { get; set; }
    }
}
