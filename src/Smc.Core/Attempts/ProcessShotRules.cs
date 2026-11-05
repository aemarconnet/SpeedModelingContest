using System.Collections.Generic;
using System.Linq;

namespace Smc.Core.Attempts
{
    /// <summary>One thing to do with the process shots after a poll of SolidWorks (DESIGN.md 5.4).</summary>
    public enum ShotStep
    {
        /// <summary>Save the held frame of the sketch that is no longer open: its shot, dimensions showing.</summary>
        CommitSketch,

        /// <summary>A sketch was exited with no frame of it open (closed between polls): shoot it now.</summary>
        CaptureSketch,

        /// <summary>Save the held frame of the PropertyManager that made the new feature: its settings.</summary>
        CommitSettings,

        /// <summary>Shoot the new feature now, just after it was applied.</summary>
        CaptureFeature,

        /// <summary>Hold the newest frame of the open sketch (replacing the one before).</summary>
        HoldSketch,

        /// <summary>Hold the newest frame of the open PropertyManager (replacing the one before).</summary>
        HoldSettings,

        /// <summary>Forget the held PropertyManager frame: it closed without making a feature.</summary>
        DropSettings,
    }

    /// <summary>
    /// When the station saves or holds process shots (DESIGN.md 5.4). It can't know the instant
    /// before the participant exits a sketch or clicks OK, so while a sketch or PropertyManager is
    /// open it holds the newest frame, and saves it once the sketch is gone or the feature appears.
    /// </summary>
    public static class ProcessShotRules
    {
        /// <summary>Polls a closed PropertyManager's frame waits for its feature to appear.</summary>
        public const int SettingsGracePolls = 2;

        /// <summary>
        /// The steps for one poll, in order. <paramref name="kind"/> and <paramref name="names"/>
        /// say what was finished since the last poll ("sketch", "feature" or ""); the open sketch
        /// and PropertyManager title say what is open now; <paramref name="heldSketch"/> is the
        /// sketch whose frame is held. <paramref name="settingsGrace"/> carries over between polls.
        /// </summary>
        public static List<ShotStep> Plan(string kind, IReadOnlyCollection<string> names, string? openSketch, string? commandTitle,
            string? heldSketch, ref int settingsGrace)
        {
            var steps = new List<ShotStep>();
            var sketchCommitted = heldSketch != null && heldSketch != openSketch;
            if (sketchCommitted) steps.Add(ShotStep.CommitSketch);
            if (kind == "sketch" && !(sketchCommitted && names.Contains(heldSketch!)))
                steps.Add(ShotStep.CaptureSketch);
            if (kind == "feature")
            {
                steps.Add(ShotStep.CommitSettings);
                steps.Add(ShotStep.CaptureFeature);
                settingsGrace = 0;
            }

            if (openSketch != null)
            {
                steps.Add(ShotStep.HoldSketch);
            }
            else if (commandTitle != null)
            {
                steps.Add(ShotStep.HoldSettings);
                settingsGrace = SettingsGracePolls;
            }
            else if (settingsGrace > 0 && --settingsGrace == 0)
            {
                steps.Add(ShotStep.DropSettings);
            }
            return steps;
        }
    }
}
