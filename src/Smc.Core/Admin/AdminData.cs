using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Smc.Core.Attempts;
using Smc.Core.Delivery;
using Smc.Core.Events;
using Smc.Core.Ranking;

namespace Smc.Core.Admin
{
    /// <summary>data\&lt;event&gt;\admin.json: this PC's freeze and purge state (DESIGN.md 12, 13).</summary>
    public sealed class AdminState
    {
        public const string FileName = "admin.json";

        /// <summary>The leaderboard is frozen: boards say "Results revealed at the awards".</summary>
        public bool Frozen { get; set; }

        /// <summary>Contact details were purged here: results arriving later are purged as they come in.</summary>
        public bool ContactsPurged { get; set; }

        public static AdminState Load(string eventDataFolder)
        {
            var path = Path.Combine(eventDataFolder, FileName);
            try
            {
                return File.Exists(path) ? JsonConvert.DeserializeObject<AdminState>(File.ReadAllText(path)) ?? new AdminState() : new AdminState();
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException)
            {
                Log.Error("Couldn't read " + path, ex);
                return new AdminState();
            }
        }

        public void Save(string eventDataFolder) =>
            DeliveryPaths.WriteAtomic(Path.Combine(eventDataFolder, FileName), Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(this, Formatting.Indented)));
    }

    /// <summary>
    /// After the event: emails and cell numbers go; results stay (DESIGN.md 13). A salted hash of
    /// the contact stays too (agreed 2026-11-05), so a purged person still can't enter twice.
    /// </summary>
    public static class ContactPurge
    {
        public const string HashPrefix = "hash:";

        /// <summary>The record's contact key as a hash (already one if purged).</summary>
        public static string KeyHash(Attempt a, EventPackage ev)
        {
            var key = a.Entrant.ContactKey ?? "";
            if (key.Length == 0) return "";
            return key.StartsWith(HashPrefix, StringComparison.Ordinal) ? key.Substring(HashPrefix.Length) : ev.ContactHash(key);
        }

        /// <summary>Purges one record. True if it changed.</summary>
        public static bool Purge(Attempt a, EventPackage ev)
        {
            var key = a.Entrant.ContactKey ?? "";
            var changed = (a.Entrant.Contact ?? "").Length > 0;
            a.Entrant.Contact = "";
            if (key.Length > 0 && !key.StartsWith(HashPrefix, StringComparison.Ordinal))
            {
                a.Entrant.ContactKey = HashPrefix + ev.ContactHash(key);
                changed = true;
            }
            return changed;
        }
    }

    /// <summary>All results for Excel (DESIGN.md 13): UTF-8 with a BOM, one row per attempt, including contacts.</summary>
    public static class ResultsCsv
    {
        public static void Write(string path, IEnumerable<Attempt> attempts, IEnumerable<LeaderboardRow> board)
        {
            var list = attempts.OrderBy(a => a.StartedUtc).ToList();
            var ranks = board.ToDictionary(r => r.AttemptId, r => r.Rank, StringComparer.Ordinal);
            var parts = list.Select(a => a.Stages.Count).DefaultIfEmpty(0).Max();
            var head = new List<string> { "Rank", "Name", "Company", "Contact", "Station", "Status", "Tier", "Time", "Time ms", "Error %", "Parts passed", "Started", "Finished" };
            for (var i = 1; i <= parts; i++)
                head.AddRange(new[] { "Part " + i + " tier", "Part " + i + " ms", "Part " + i + " credited ms", "Part " + i + " error %", "Part " + i + " shape match %", "Part " + i + " mass g", "Part " + i + " volume mm3" });
            head.AddRange(new[] { "Integrity (hard)", "Integrity (soft)", "Staff notes", "Attempt ID" });

            var sb = new StringBuilder();
            sb.Append(Row(head));
            var inv = CultureInfo.InvariantCulture;
            foreach (var a in list)
            {
                var f = a.Final;
                var cells = new List<string>
                {
                    ranks.TryGetValue(a.AttemptId, out var rank) ? rank.ToString(inv) : "",
                    a.Entrant.Name, a.Entrant.Company, a.Entrant.Contact, a.StationId, a.Status.ToString(),
                    f != null ? f.Tier.ToString(inv) : "",
                    f != null ? Timing.ContestClock.Format(f.TotalMs) : "",
                    f != null ? f.TotalMs.ToString(inv) : "",
                    f != null ? f.ErrorPct.ToString("0.####", inv) : "",
                    f != null ? f.StagesPassed.ToString(inv) : "",
                    a.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", inv),
                    a.FinishedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", inv) ?? "",
                };
                for (var i = 0; i < parts; i++)
                {
                    var s = i < a.Stages.Count ? a.Stages[i] : null;
                    cells.AddRange(s == null ? new[] { "", "", "", "", "", "", "" } : new[]
                    {
                        s.Tier.ToString(inv), s.ElapsedMs.ToString(inv), s.CreditedMs.ToString(inv), s.ErrorPct.ToString("0.####", inv),
                        s.OverlapPct?.ToString("0.##", inv) ?? "", s.MassG.ToString("0.###", inv), s.VolumeMm3.ToString("0.###", inv),
                    });
                }
                cells.Add(string.Join("; ", a.Stages.SelectMany(s => s.IntegrityHard)));
                cells.Add(string.Join("; ", a.Stages.SelectMany(s => s.IntegritySoft)));
                cells.Add(string.Join("; ", a.AdminNotes.Concat(a.AdminHistory.Select(Describe))));
                cells.Add(a.AttemptId);
                sb.Append(Row(cells));
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        }

        /// <summary>A decision in words, for the CSV and the panel.</summary>
        public static string Describe(AdminAction x)
        {
            var what = x.Action == AdminAction.CreditTime
                ? "Credited " + Timing.ContestClock.Format(x.Ms) + " on part " + (x.Stage + 1)
                : x.Action == AdminAction.ConfirmDQ ? "Disqualified"
                : x.Action == AdminAction.Approve ? "Approved"
                : x.Action == AdminAction.Void ? "Voided"
                : x.Action == AdminAction.Reinstate ? "Reinstated"
                : "Note";
            return x.Utc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) + " " + what + " (" + x.Where + ")" + (x.Text.Length > 0 ? ": " + x.Text : "");
        }

        private static string Row(IEnumerable<string> cells) => string.Join(",", cells.Select(Quote)) + "\r\n";

        // RFC 4180, and a leading = + - @ can't start a formula in Excel (names are typed by the public).
        private static string Quote(string? s)
        {
            s = s ?? "";
            if (s.Length > 0 && "=+-@".IndexOf(s[0]) >= 0 && !double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out _)) s = "'" + s;
            return s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
    }

    /// <summary>What the host gives stations (GET /leaderboard, the stick's leaderboard.json).</summary>
    public sealed class LeaderboardSnapshot
    {
        public bool Frozen { get; set; }
        public List<LeaderboardRow> Rows { get; set; } = new List<LeaderboardRow>();
    }
}
