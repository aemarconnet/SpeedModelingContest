using System;
using System.Collections.Generic;
using System.Linq;

namespace Smc.Core.Video
{
    public enum SegmentKind
    {
        Title,
        Drawing,
        Shot,
        End,
    }

    /// <summary>One still in the process video, shown for <see cref="Frames"/> frames.</summary>
    public sealed class VideoSegment
    {
        public SegmentKind Kind { get; set; }

        /// <summary>Part index (0-based); -1 for the title and end cards.</summary>
        public int Part { get; set; } = -1;

        /// <summary>Shot index within the part; -1 for cards.</summary>
        public int Shot { get; set; } = -1;

        public int Frames { get; set; }
    }

    /// <summary>
    /// Timing of the process video (DESIGN.md 5.4): a title card, then each part's drawing
    /// followed by its shots, then an end card with the result. The shots share about 40 s,
    /// so a long build moves faster, but each stays up long enough to read its caption.
    /// </summary>
    public static class VideoPlan
    {
        public const int Fps = 15;
        public const int FadeFrames = 4;            // cross-fade into each still
        public const double TitleSec = 2.0;
        public const double DrawingSec = 2.5;
        public const double EndSec = 3.0;
        public const double LastShotExtraSec = 1.5; // the finished model stays up a little longer
        public const double ShotsBudgetSec = 40;
        public const double MinShotSec = 0.3;
        public const double MaxShotSec = 0.9;

        public static double SecondsPerShot(int shots) =>
            shots <= 0 ? 0 : Math.Max(MinShotSec, Math.Min(MaxShotSec, ShotsBudgetSec / shots));

        public static int FramesFor(double seconds) => Math.Max(1, (int)Math.Round(seconds * Fps));

        /// <summary>Cross-fade frames at the start of a still: never more than half of it.</summary>
        public static int FadeFor(int frames) => Math.Min(FadeFrames, frames / 2);

        public static double Seconds(IEnumerable<VideoSegment> segments) => segments.Sum(s => s.Frames) / (double)Fps;

        /// <summary>
        /// The stills in order. A part with no shots is left out (its drawing too);
        /// <paramref name="hasDrawing"/> says whether a part's drawing can be shown.
        /// </summary>
        public static List<VideoSegment> Layout(IReadOnlyList<int> shotsPerPart, Func<int, bool> hasDrawing)
        {
            var list = new List<VideoSegment> { new VideoSegment { Kind = SegmentKind.Title, Frames = FramesFor(TitleSec) } };
            var shotFrames = FramesFor(SecondsPerShot(shotsPerPart.Sum()));
            for (var p = 0; p < shotsPerPart.Count; p++)
            {
                if (shotsPerPart[p] <= 0) continue;
                if (hasDrawing(p)) list.Add(new VideoSegment { Kind = SegmentKind.Drawing, Part = p, Frames = FramesFor(DrawingSec) });
                for (var s = 0; s < shotsPerPart[p]; s++)
                    list.Add(new VideoSegment { Kind = SegmentKind.Shot, Part = p, Shot = s, Frames = shotFrames });
            }
            var last = list.LastOrDefault(x => x.Kind == SegmentKind.Shot);
            if (last != null) last.Frames += FramesFor(LastShotExtraSec);
            list.Add(new VideoSegment { Kind = SegmentKind.End, Frames = FramesFor(EndSec) });
            return list;
        }
    }
}
