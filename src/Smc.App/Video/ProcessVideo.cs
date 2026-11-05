using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Smc.App.Drawings;
using Smc.App.Station;
using Smc.Core;
using Smc.Core.Attempts;
using Smc.Core.Events;
using Smc.Core.Timing;
using Smc.Core.Video;

namespace Smc.App.Video
{
    /// <summary>What goes into one attempt's process video.</summary>
    internal sealed class ProcessVideoInput
    {
        public string EventName { get; set; } = "";
        public string Entrant { get; set; } = "";
        public DateTime Date { get; set; }

        /// <summary>As on the result screen: "Tier 1 · Accurate".</summary>
        public string Headline { get; set; } = "";

        /// <summary>1-3, or 0 while the result is under review.</summary>
        public int Tier { get; set; }

        public string Time { get; set; } = "";

        /// <summary>"2 of 2 parts passed"; empty for a one-part event.</summary>
        public string Detail { get; set; } = "";

        /// <summary>The event has several parts, so captions start with the part's title.</summary>
        public bool PartTitles { get; set; }

        public List<ProcessVideoPart> Parts { get; } = new List<ProcessVideoPart>();
    }

    internal sealed class ProcessVideoPart
    {
        public string Title { get; set; } = "";

        /// <summary>The part's drawing (PDF bytes, decrypted in memory for a sealed event); null for none.</summary>
        public byte[]? Drawing { get; set; }
        public long StartClockMs { get; set; }
        public List<ProcessShot> Shots { get; set; } = new List<ProcessShot>();
    }

    /// <summary>
    /// The process video (DESIGN.md 5.4): a short MP4 of how the participant built the part,
    /// from the silent shots. Title card, then each part's drawing and its shots (captioned
    /// with the feature and the contest clock), then the result. Interim Marconnet colours
    /// from Station/Theme.xaml.
    /// </summary>
    internal static class ProcessVideo
    {
        public const string FileName = "process.mp4";
        private const int ContentHeight = 720;
        private const int BarHeight = 64;
        private const int MinWidth = 720;
        private const int MaxWidth = 1280;
        private const int BitsPerSecond = 2_500_000;

        /// <summary>
        /// The video's content for attempt <paramref name="a"/>. <paramref name="drawing"/> gives a
        /// part's PDF by index (an unlocked event's <see cref="EventPackage.ReadDrawing"/>); without
        /// it the video has no drawing cards.
        /// </summary>
        public static ProcessVideoInput Describe(Attempt a, EventConfig? ev, Func<int, byte[]>? drawing)
        {
            string Title(int i) => ev != null && i >= 0 && i < ev.Stages.Count && ev.Stages[i].Title.Length > 0 ? ev.Stages[i].Title : "Part " + (i + 1);
            var input = new ProcessVideoInput
            {
                EventName = ev?.Name ?? a.EventId,
                Entrant = a.Entrant.Name,
                Date = (a.FinishedUtc ?? a.StartedUtc).ToLocalTime(),
                Headline = Ui.Headline(a, Title),
                Tier = a.Status == AttemptStatus.Graded ? a.Final?.Tier ?? 0 : 0,
                Time = ContestClock.Format(a.Final?.TotalMs ?? a.Stages.Sum(s => s.ElapsedMs)),
                Detail = a.StageCount > 1 ? (a.Final?.StagesPassed ?? 0) + " of " + a.StageCount + " parts passed" : "",
                PartTitles = a.StageCount > 1,
            };
            long start = 0;
            foreach (var s in a.Stages)
            {
                var i = s.Index - 1;
                byte[]? pdf = null;
                if (drawing != null && ev != null && i >= 0 && i < ev.Stages.Count)
                {
                    try { pdf = drawing(i); }
                    catch (Exception ex) { Log.Warn("Process video: no drawing for part " + (i + 1) + ": " + ex.Message); }
                }
                input.Parts.Add(new ProcessVideoPart
                {
                    Title = s.Title.Length > 0 ? s.Title : Title(i),
                    Drawing = pdf,
                    StartClockMs = start,
                    Shots = s.Shots,
                });
                start += s.ElapsedMs;
            }
            return input;
        }

        /// <summary>
        /// Makes the MP4 on its own thread at below-normal priority, so the next participant at
        /// this station isn't slowed down. Call it on the UI thread (it reads the theme first);
        /// the returned task doesn't need the UI thread, so it is safe to wait on there.
        /// </summary>
        public static Task MakeAsync(ProcessVideoInput input, string attemptFolder, string mp4Path)
        {
            var palette = Palette.FromTheme();
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    Make(input, attemptFolder, mp4Path, palette);
                    done.SetResult(true);
                }
                catch (Exception ex)
                {
                    done.SetException(ex);
                }
            })
            { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Process video" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            return done.Task;
        }

        private static void Make(ProcessVideoInput input, string attemptFolder, string mp4Path, Palette palette)
        {
            var watch = Stopwatch.StartNew();
            string Full(ProcessShot s) => Path.Combine(attemptFolder, s.File);
            foreach (var part in input.Parts) part.Shots = part.Shots.Where(s => File.Exists(Full(s))).ToList();
            var shots = input.Parts.SelectMany(p => p.Shots).ToList();
            if (shots.Count == 0) throw new InvalidOperationException("There are no process shots to make a video from.");

            // As wide as the widest shot needs at 720 px high (the docked SolidWorks window is
            // about square), in steps of 16 px for the encoder.
            var aspect = shots.Select(s => ImageAspect(Full(s))).Max();
            var width = Math.Max(MinWidth, Math.Min(MaxWidth, (int)Math.Round(ContentHeight * aspect / 16) * 16));
            var canvas = new Canvas(width, ContentHeight, BarHeight, palette);

            var drawings = input.Parts.Select(p => RenderDrawing(p.Drawing, width - 48, ContentHeight - 48)).ToList();
            try
            {
                var plan = VideoPlan.Layout(input.Parts.Select(p => p.Shots.Count).ToList(), p => drawings[p] != null);
                var partial = Path.Combine(Path.GetDirectoryName(mp4Path)!, Path.GetFileNameWithoutExtension(mp4Path) + ".partial.mp4");
                if (File.Exists(partial)) File.Delete(partial);
                long frames;
                using (var mp4 = new Mp4Writer(partial, canvas.Width, canvas.Height, VideoPlan.Fps, BitsPerSecond))
                {
                    byte[]? previous = null;
                    var blend = new byte[canvas.Width * canvas.Height * 4];
                    foreach (var segment in plan)
                    {
                        var frame = Compose(canvas, input, segment, drawings, Full);
                        var fade = previous == null ? 0 : VideoPlan.FadeFor(segment.Frames);
                        for (var i = 1; i <= fade; i++)
                        {
                            Blend(previous!, frame, i / (fade + 1.0), blend);
                            mp4.Write(blend);
                        }
                        for (var i = fade; i < segment.Frames; i++) mp4.Write(frame);
                        previous = frame;
                    }
                    mp4.Finish();
                    frames = mp4.FramesWritten;
                }
                if (File.Exists(mp4Path)) File.Delete(mp4Path);
                File.Move(partial, mp4Path);
                Log.Info(string.Format(CultureInfo.InvariantCulture, "Process video {0}: {1} x {2}, {3} shots, {4:F1} s, {5:N0} bytes, made in {6} ms",
                    mp4Path, canvas.Width, canvas.Height, shots.Count, frames / (double)VideoPlan.Fps, new FileInfo(mp4Path).Length, watch.ElapsedMilliseconds));
            }
            finally
            {
                foreach (var d in drawings) d?.Dispose();
            }
        }

        private static byte[] Compose(Canvas canvas, ProcessVideoInput input, VideoSegment segment, IList<Bitmap?> drawings, Func<ProcessShot, string> path)
        {
            var several = input.PartTitles;
            switch (segment.Kind)
            {
                case SegmentKind.Title:
                    return canvas.Title(input.EventName, input.Entrant, input.Date.ToString("d MMMM yyyy", CultureInfo.CurrentCulture));
                case SegmentKind.Drawing:
                {
                    var part = input.Parts[segment.Part];
                    return canvas.Drawing(drawings[segment.Part]!, part.Title + " · the drawing", ContestClock.Format(part.StartClockMs));
                }
                case SegmentKind.Shot:
                {
                    var part = input.Parts[segment.Part];
                    var shot = part.Shots[segment.Shot];
                    using (var image = LoadImage(path(shot)))
                        return canvas.Shot(image, (several ? part.Title + " · " : "") + shot.Label, ContestClock.Format(shot.ClockMs));
                }
                default:
                    return canvas.End(input.Entrant, input.Headline, input.Tier, input.Time, input.Detail);
            }
        }

        private static void Blend(byte[] from, byte[] to, double t, byte[] into)
        {
            var a = (int)Math.Round(t * 256);
            var b = 256 - a;
            for (var i = 0; i < into.Length; i++) into[i] = (byte)((from[i] * b + to[i] * a) >> 8);
        }

        // Reads the file into memory first, so the JPEG isn't left locked.
        private static Bitmap LoadImage(string path)
        {
            using (var stream = new MemoryStream(File.ReadAllBytes(path)))
            using (var image = Image.FromStream(stream))
                return new Bitmap(image);
        }

        private static double ImageAspect(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var image = Image.FromStream(stream, false, false)) // header only
                return image.Height > 0 ? Math.Max(0.5, Math.Min(2.5, image.Width / (double)image.Height)) : 1;
        }

        // The part's drawing (first sheet), sized to fit the frame; null if there is none or it can't be read.
        private static Bitmap? RenderDrawing(byte[]? pdf, int maxWidth, int maxHeight)
        {
            if (pdf == null) return null;
            try
            {
                using (var drawing = PdfDrawing.Load(pdf))
                {
                    var (w, h) = drawing.PageSize(0);
                    var widthPx = (int)Math.Floor(Math.Min(maxWidth, maxHeight * w / h));
                    var source = drawing.Render(0, widthPx);
                    var bmp = new Bitmap(source.PixelWidth, source.PixelHeight, PixelFormat.Format32bppRgb);
                    var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                    try { source.CopyPixels(System.Windows.Int32Rect.Empty, data.Scan0, data.Stride * data.Height, data.Stride); }
                    finally { bmp.UnlockBits(data); }
                    return bmp;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Process video: couldn't render a drawing: " + ex.Message);
                return null;
            }
        }

        /// <summary>Colours for the video, read from the station theme so the branding stays in one place.</summary>
        internal sealed class Palette
        {
            public Color Brand { get; private set; } = ColorTranslator.FromHtml("#BA0C2F");
            public Color Header { get; private set; } = ColorTranslator.FromHtml("#202226");
            public Color Subtle { get; private set; } = ColorTranslator.FromHtml("#B9BDC4");
            public Color Page { get; private set; } = ColorTranslator.FromHtml("#F4F4F5");
            public Color Line { get; private set; } = ColorTranslator.FromHtml("#DCDDE0");
            public Color[] Tiers { get; private set; } =
            {
                ColorTranslator.FromHtml("#4B5260"), ColorTranslator.FromHtml("#2E7D32"),
                ColorTranslator.FromHtml("#B7791F"), ColorTranslator.FromHtml("#4B5260"),
            };

            public static Palette FromTheme()
            {
                var p = new Palette();
                try
                {
                    var theme = System.Windows.Application.Current?.Resources
                        ?? (System.Windows.ResourceDictionary)System.Windows.Application.LoadComponent(
                            new Uri("/SpeedModelingContest;component/Station/Theme.xaml", UriKind.Relative));
                    Color Get(string key, Color fallback)
                    {
                        switch (theme[key])
                        {
                            case System.Windows.Media.Color c: return Color.FromArgb(c.R, c.G, c.B);
                            case System.Windows.Media.SolidColorBrush b: return Color.FromArgb(b.Color.R, b.Color.G, b.Color.B);
                            default: return fallback;
                        }
                    }
                    p.Brand = Get("BrandColor", p.Brand);
                    p.Header = Get("HeaderBrush", p.Header);
                    p.Subtle = Get("HeaderSubtleBrush", p.Subtle);
                    p.Page = Get("PageBrush", p.Page);
                    p.Line = Get("LineBrush", p.Line);
                    p.Tiers = new[] { Get("Tier3Brush", p.Tiers[0]), Get("Tier1Brush", p.Tiers[1]), Get("Tier2Brush", p.Tiers[2]), Get("Tier3Brush", p.Tiers[3]) };
                }
                catch (Exception ex)
                {
                    Log.Warn("Process video: theme colours not found, using the defaults: " + ex.Message);
                }
                return p;
            }
        }

        /// <summary>Draws the stills: the content area with a caption bar under it (brand rule on top).</summary>
        private sealed class Canvas
        {
            private readonly int content;
            private readonly int bar;
            private readonly Palette palette;

            public Canvas(int width, int contentHeight, int barHeight, Palette palette)
            {
                Width = width;
                Height = contentHeight + barHeight;
                content = contentHeight;
                bar = barHeight;
                this.palette = palette;
            }

            public int Width { get; }
            public int Height { get; }

            public byte[] Title(string eventName, string entrant, string date) => Draw(g =>
            {
                g.Clear(palette.Header);
                using (var brand = new SolidBrush(palette.Brand)) g.FillRectangle(brand, (Width - 120) / 2, (int)(content * 0.34), 120, 6);
                Text(g, eventName, 40, FontStyle.Bold, Color.White, Band(0.38, 0.50), StringAlignment.Center);
                Text(g, entrant, 30, FontStyle.Regular, Color.White, Band(0.51, 0.60), StringAlignment.Center);
                Text(g, "Speed modeling run · " + date, 20, FontStyle.Regular, palette.Subtle, Band(0.61, 0.68), StringAlignment.Center);
                Bar(g, "", "00:00.0");
            });

            public byte[] Drawing(Bitmap drawing, string caption, string clock) => Draw(g =>
            {
                g.Clear(palette.Page);
                var box = Fit(drawing.Size, new Rectangle(0, 0, Width, content));
                g.DrawImage(drawing, box);
                using (var line = new Pen(palette.Line)) g.DrawRectangle(line, box.X - 1, box.Y - 1, box.Width + 1, box.Height + 1);
                Bar(g, caption, clock);
            });

            public byte[] Shot(Bitmap shot, string caption, string clock) => Draw(g =>
            {
                g.Clear(palette.Header);
                g.DrawImage(shot, Fit(shot.Size, new Rectangle(0, 0, Width, content)));
                Bar(g, caption, clock);
            });

            public byte[] End(string entrant, string headline, int tier, string time, string detail) => Draw(g =>
            {
                g.Clear(palette.Header);
                Text(g, entrant, 28, FontStyle.Regular, palette.Subtle, Band(0.24, 0.32), StringAlignment.Center);
                using (var font = new Font("Segoe UI", 30, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    var size = g.MeasureString(headline, font);
                    var chipW = Math.Min(Width - 40, (int)size.Width + 48);
                    var chip = new Rectangle((Width - chipW) / 2, (int)(content * 0.35), chipW, (int)(content * 0.10));
                    using (var fill = new SolidBrush(palette.Tiers[Math.Max(0, Math.Min(3, tier))])) g.FillRectangle(fill, chip);
                    Text(g, headline, 30, FontStyle.Bold, Color.White, chip, StringAlignment.Center);
                }
                Text(g, time, 80, FontStyle.Bold, Color.White, Band(0.49, 0.66), StringAlignment.Center);
                Text(g, detail, 22, FontStyle.Regular, palette.Subtle, Band(0.67, 0.74), StringAlignment.Center);
                Bar(g, "Finished", time);
            });

            private RectangleF Band(double top, double bottom) =>
                new RectangleF(24, (float)(content * top), Width - 48, (float)(content * (bottom - top)));

            private void Bar(Graphics g, string left, string right)
            {
                using (var header = new SolidBrush(palette.Header)) g.FillRectangle(header, 0, content, Width, bar);
                using (var brand = new SolidBrush(palette.Brand)) g.FillRectangle(brand, 0, content, Width, 4);
                var split = Width * 0.7f;
                Text(g, left, 24, FontStyle.Regular, Color.White, new RectangleF(20, content + 4, split - 20, bar - 4), StringAlignment.Near);
                Text(g, right, 26, FontStyle.Bold, Color.White, new RectangleF(split, content + 4, Width - split - 20, bar - 4), StringAlignment.Far);
            }

            private byte[] Draw(Action<Graphics> paint)
            {
                using (var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppRgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        paint(g);
                    }
                    var data = bmp.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                    try
                    {
                        var bytes = new byte[Width * Height * 4];
                        for (var y = 0; y < Height; y++)
                            Marshal.Copy(data.Scan0 + y * data.Stride, bytes, y * Width * 4, Width * 4);
                        return bytes;
                    }
                    finally
                    {
                        bmp.UnlockBits(data);
                    }
                }
            }

            private static Rectangle Fit(Size image, Rectangle area)
            {
                var scale = Math.Min(area.Width / (double)image.Width, area.Height / (double)image.Height);
                var w = (int)Math.Round(image.Width * scale);
                var h = (int)Math.Round(image.Height * scale);
                return new Rectangle(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h);
            }

            // Shrinks the font until the text fits on one line.
            private static void Text(Graphics g, string text, float size, FontStyle style, Color color, RectangleF box, StringAlignment align)
            {
                if (string.IsNullOrEmpty(text)) return;
                using (var format = new StringFormat(StringFormatFlags.NoWrap) { Alignment = align, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
                using (var brush = new SolidBrush(color))
                {
                    var font = new Font("Segoe UI", size, style, GraphicsUnit.Pixel);
                    while (font.Size > 12 && g.MeasureString(text, font).Width > box.Width)
                    {
                        var smaller = font.Size - 2;
                        font.Dispose();
                        font = new Font("Segoe UI", smaller, style, GraphicsUnit.Pixel);
                    }
                    using (font) g.DrawString(text, font, brush, box, format);
                }
            }
        }
    }
}
