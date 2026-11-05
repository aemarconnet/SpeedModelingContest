using System;
using System.Collections.Generic;
using System.Linq;
using Smc.Core.Attempts;

namespace Smc.Core.Attempts
{
    /// <summary>One staff decision on an attempt (DESIGN.md 13).</summary>
    public sealed class AdminAction
    {
        public const string Approve = "Approve";
        public const string ConfirmDQ = "ConfirmDQ";
        public const string Void = "Void";
        public const string Reinstate = "Reinstate";
        public const string Note = "Note";
        public const string CreditTime = "CreditTime";

        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public DateTime Utc { get; set; }

        /// <summary>Where it was decided: the station ID, or the host's.</summary>
        public string Where { get; set; } = "";

        public string Action { get; set; } = "";
        public string Text { get; set; } = "";

        /// <summary>CreditTime: the part (0-based) and how much came off it.</summary>
        public int Stage { get; set; } = -1;

        public long Ms { get; set; }
        public AttemptStatus StatusBefore { get; set; }
        public AttemptStatus StatusAfter { get; set; }
    }
}

namespace Smc.Core.Admin
{
    /// <summary>
    /// Staff decisions on results (DESIGN.md 13). Each changes the record and is kept in its
    /// history. The host replays its own decisions onto a newer revision from the station, so a
    /// re-send never undoes an approval or a void.
    /// </summary>
    public static class AdminActions
    {
        /// <summary>
        /// Applies a decision and records it. <see cref="InvalidOperationException"/> with a message
        /// for staff if it doesn't apply to this attempt now.
        /// </summary>
        public static AdminAction Apply(Attempt a, string action, string where, string text = "", int stage = -1, long ms = 0)
        {
            var x = new AdminAction { Utc = DateTime.UtcNow, Where = where, Action = action, Text = text, Stage = stage, Ms = ms, StatusBefore = a.Status };
            Effect(a, x);
            x.StatusAfter = a.Status;
            a.AdminHistory.Add(x);
            return x;
        }

        /// <summary>Did staff decide this attempt's standing (beyond notes and time credits)?</summary>
        public static bool HasDecision(Attempt a) => a.AdminHistory.Any(x =>
            x.Action == AdminAction.Approve || x.Action == AdminAction.ConfirmDQ || x.Action == AdminAction.Void || x.Action == AdminAction.Reinstate);

        /// <summary>
        /// Puts decisions made on <paramref name="previous"/> (the host's copy) that
        /// <paramref name="incoming"/> (a newer revision from the station) doesn't have onto it, in
        /// time order. Returns how many. One that no longer applies stays in the history, without effect.
        /// </summary>
        public static int MergeInto(Attempt incoming, Attempt previous)
        {
            var known = new HashSet<string>(incoming.AdminHistory.Select(x => x.Id), StringComparer.Ordinal);
            var count = 0;
            foreach (var x in previous.AdminHistory.Where(p => !known.Contains(p.Id)).OrderBy(p => p.Utc))
            {
                try { Effect(incoming, x); }
                catch (InvalidOperationException ex) { Log.Warn("Attempt " + incoming.AttemptId + ": decision " + x.Action + " no longer applies: " + ex.Message); }
                incoming.AdminHistory.Add(x);
                count++;
            }
            return count;
        }

        private static void Effect(Attempt a, AdminAction x)
        {
            switch (x.Action)
            {
                case AdminAction.Approve:
                    if (a.Final == null) throw new InvalidOperationException("This attempt was never graded, so it can't go on the leaderboard.");
                    if (a.Status != AttemptStatus.NeedsReview && a.Status != AttemptStatus.DQIntegrity) throw new InvalidOperationException("Only a result held for review can be approved.");
                    a.Status = AttemptStatus.Graded;
                    break;
                case AdminAction.ConfirmDQ:
                    if (a.Status != AttemptStatus.NeedsReview && a.Status != AttemptStatus.DQIntegrity && a.Status != AttemptStatus.Graded) throw new InvalidOperationException("Only a graded or held result can be disqualified.");
                    a.Status = AttemptStatus.DQIntegrity;
                    break;
                case AdminAction.Void:
                    if (a.Status == AttemptStatus.InProgress) throw new InvalidOperationException("Abort or finish the attempt first.");
                    if (a.Status == AttemptStatus.Voided) throw new InvalidOperationException("It is already voided.");
                    a.Status = AttemptStatus.Voided;
                    break;
                case AdminAction.Reinstate:
                    if (a.Status != AttemptStatus.Voided) throw new InvalidOperationException("Only a voided attempt can be reinstated.");
                    var voided = a.AdminHistory.LastOrDefault(h => h.Action == AdminAction.Void);
                    a.Status = voided != null ? voided.StatusBefore : AttemptStatus.NeedsReview;
                    break;
                case AdminAction.Note:
                    if (string.IsNullOrWhiteSpace(x.Text)) throw new InvalidOperationException("Write the note first.");
                    break;
                case AdminAction.CreditTime:
                    if (x.Stage < 0 || x.Stage >= a.Stages.Count) throw new InvalidOperationException("That part wasn't reached.");
                    var s = a.Stages[x.Stage];
                    if (x.Ms <= 0 || x.Ms > s.ElapsedMs) throw new InvalidOperationException("The credit must be above zero and no more than the part's time.");
                    s.ElapsedMs -= x.Ms;
                    s.CreditedMs += x.Ms;
                    if (a.Final != null) a.Final = AttemptScoring.Finalize(a.Stages, a.StageCount);
                    break;
                default:
                    throw new InvalidOperationException("Unknown action " + x.Action + ".");
            }
        }
    }
}
