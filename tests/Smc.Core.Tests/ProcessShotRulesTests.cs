using System;
using System.Collections.Generic;
using Smc.Core.Attempts;
using Xunit;

namespace Smc.Core.Tests
{
    /// <summary>
    /// DESIGN.md 5.4: sketches are shot as they were just before they were exited (dimensions
    /// showing), features as their PropertyManager just before OK and then just after.
    /// Each test replays polls of SolidWorks through the rules, with a pretend recorder.
    /// </summary>
    public sealed class ProcessShotRulesTests
    {
        private sealed class Station
        {
            private string? heldSketch;
            private string? heldSettings;
            private int grace;
            public List<string> Shots { get; } = new List<string>();

            public Station Poll(string? openSketch = null, string? dialog = null, string kind = "", params string[] names)
            {
                var steps = ProcessShotRules.Plan(kind, names, openSketch, dialog, heldSketch, ref grace);
                var finished = string.Join(", ", names);
                foreach (var step in steps)
                {
                    switch (step)
                    {
                        case ShotStep.CommitSketch:
                            Shots.Add("sketch before exit: " + heldSketch);
                            heldSketch = null;
                            break;
                        case ShotStep.CaptureSketch:
                            Shots.Add("sketch after exit: " + finished);
                            break;
                        case ShotStep.CommitSettings:
                            if (heldSettings != null) Shots.Add("settings: " + finished + " (" + heldSettings + ")");
                            heldSettings = null;
                            break;
                        case ShotStep.CaptureFeature:
                            Shots.Add("feature: " + finished);
                            break;
                        case ShotStep.HoldSketch:
                            heldSketch = openSketch;
                            break;
                        case ShotStep.HoldSettings:
                            heldSettings = dialog;
                            break;
                        case ShotStep.DropSettings:
                            heldSettings = null;
                            break;
                        default:
                            throw new InvalidOperationException(step.ToString());
                    }
                }
                return this;
            }
        }

        [Fact]
        public void ASketchIsShotFromItsLastFrameBeforeItWasExited()
        {
            var s = new Station()
                .Poll(openSketch: "Sketch1")
                .Poll(openSketch: "Sketch1")
                .Poll(kind: "sketch", names: "Sketch1");
            Assert.Equal(new[] { "sketch before exit: Sketch1" }, s.Shots);
        }

        [Fact]
        public void ASketchOpenedAndClosedBetweenPollsIsShotAfterwards()
        {
            var s = new Station().Poll(kind: "sketch", names: "Sketch2");
            Assert.Equal(new[] { "sketch after exit: Sketch2" }, s.Shots);
        }

        [Fact]
        public void AFeatureGetsItsSettingsThenItsResult()
        {
            var s = new Station()
                .Poll(dialog: "Boss-Extrude")
                .Poll(dialog: "Boss-Extrude")
                .Poll(kind: "feature", names: "Boss-Extrude1");
            Assert.Equal(new[] { "settings: Boss-Extrude1 (Boss-Extrude)", "feature: Boss-Extrude1" }, s.Shots);
        }

        [Fact]
        public void FromASketchStraightIntoAFeature()
        {
            // Extrude clicked while still in the sketch: SolidWorks closes the sketch and opens the dialog.
            var s = new Station()
                .Poll(openSketch: "Sketch1")
                .Poll(dialog: "Boss-Extrude", kind: "sketch", names: "Sketch1")
                .Poll(dialog: "Boss-Extrude")
                .Poll(kind: "feature", names: "Boss-Extrude1");
            Assert.Equal(new[] { "sketch before exit: Sketch1", "settings: Boss-Extrude1 (Boss-Extrude)", "feature: Boss-Extrude1" }, s.Shots);
        }

        [Fact]
        public void ACancelledDialogLeavesNoSettingsShotForALaterFeature()
        {
            var s = new Station()
                .Poll(dialog: "Fillet")
                .Poll()
                .Poll()
                .Poll(kind: "feature", names: "Boss-Extrude2"); // made without a dialog (e.g. pasted)
            Assert.Equal(new[] { "feature: Boss-Extrude2" }, s.Shots);
        }

        [Fact]
        public void AFeatureSeenOnePollAfterItsDialogClosedStillGetsItsSettings()
        {
            var s = new Station()
                .Poll(dialog: "Fillet")
                .Poll()
                .Poll(kind: "feature", names: "Fillet1");
            Assert.Equal(new[] { "settings: Fillet1 (Fillet)", "feature: Fillet1" }, s.Shots);
        }

        [Fact]
        public void APinnedDialogShotsEachFeatureAndKeepsWatching()
        {
            var s = new Station()
                .Poll(dialog: "Fillet")
                .Poll(dialog: "Fillet", kind: "feature", names: "Fillet1")
                .Poll(dialog: "Fillet")
                .Poll(kind: "feature", names: "Fillet2");
            Assert.Equal(new[] { "settings: Fillet1 (Fillet)", "feature: Fillet1", "settings: Fillet2 (Fillet)", "feature: Fillet2" }, s.Shots);
        }

        [Fact]
        public void SwitchingSketchesBetweenPollsKeepsTheFirstOnesFrame()
        {
            var s = new Station()
                .Poll(openSketch: "Sketch1")
                .Poll(openSketch: "Sketch2", kind: "sketch", names: "Sketch1")
                .Poll(kind: "sketch", names: "Sketch2");
            Assert.Equal(new[] { "sketch before exit: Sketch1", "sketch before exit: Sketch2" }, s.Shots);
        }
    }
}
