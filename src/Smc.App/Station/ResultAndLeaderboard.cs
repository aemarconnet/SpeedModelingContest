using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Smc.Core.Ranking;
using Smc.Core.Timing;

namespace Smc.App.Station
{
    internal sealed class ResultModel
    {
        public string Entrant { get; set; } = "";
        public int? Tier { get; set; }                 // null = under review, no tier shown
        public string Headline { get; set; } = "";
        public List<(string Label, string Value)> Facts { get; } = new List<(string, string)>();
        public List<string> Notes { get; } = new List<string>();
        public string? OverlayImage { get; set; }
    }

    internal static class ResultScreens
    {
        /// <summary>Tier, time, accuracy, rank and the difference image (DESIGN.md 5, agreed feedback).</summary>
        public static UIElement Result(ResultModel m, Action onDone)
        {
            var badge = new Border
            {
                Background = m.Tier.HasValue ? Ui.TierBrush(m.Tier.Value) : Ui.Brush("MutedBrush"),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(18, 8, 18, 8),
                Margin = new Thickness(0, 12, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = new TextBlock { Text = m.Headline, Foreground = Brushes.White, FontSize = 26, FontWeight = FontWeights.SemiBold },
            };

            var facts = new Grid { Margin = new Thickness(0, 18, 0, 0) };
            facts.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            facts.ColumnDefinitions.Add(new ColumnDefinition());
            foreach (var (label, value) in m.Facts)
            {
                facts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var l = new TextBlock { Text = label, FontSize = 18, Foreground = Ui.Brush("MutedBrush"), Margin = new Thickness(0, 4, 24, 4) };
                var v = new TextBlock { Text = value, FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Ui.Brush("TextBrush"), Margin = new Thickness(0, 2, 0, 2) };
                Grid.SetRow(l, facts.RowDefinitions.Count - 1);
                Grid.SetRow(v, facts.RowDefinitions.Count - 1);
                Grid.SetColumn(v, 1);
                facts.Children.Add(l);
                facts.Children.Add(v);
            }

            var greeting = m.Tier == 1 || m.Tier == 2 ? "Well done, " : "Thanks for competing, ";
            var col = Ui.Column(Ui.Title(greeting + m.Entrant), badge, facts);
            foreach (var n in m.Notes) col.Children.Add(Ui.Body("• " + n, 6));

            var image = LoadImage(m.OverlayImage);
            if (image != null)
            {
                col.Children.Add(new Image { Source = image, MaxHeight = 300, Margin = new Thickness(0, 18, 0, 0), HorizontalAlignment = HorizontalAlignment.Left });
                col.Children.Add(new TextBlock
                {
                    Text = "Grey: matches the answer   Green: missing from your model   Orange: extra in your model",
                    FontSize = 15,
                    Foreground = Ui.Brush("MutedBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 6, 0, 0),
                });
            }
            col.Children.Add(Ui.Row(24, Ui.Action("See the leaderboard", onDone)));
            return Ui.Page(col, 900);
        }

        public static UIElement Idle(string eventName, IList<LeaderboardRow> rows, int stageCount, Action onStart, bool frozen = false)
        {
            var start = Ui.Action("Start a new entry", onStart);
            start.FontSize = 24;
            start.HorizontalAlignment = HorizontalAlignment.Right;
            var head = new Grid { Margin = new Thickness(32, 24, 32, 8), ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
            head.Children.Add(Ui.Column(Ui.Title(eventName), Ui.Subtitle("Model it fast, model it right. Accuracy first, then time.")));
            Grid.SetColumn(start, 1);
            head.Children.Add(start);
            return Frame(head, frozen ? Frozen() : Board(rows, null, stageCount));
        }

        public static UIElement Leaderboard(string eventName, IList<LeaderboardRow> rows, string? highlight, int stageCount, Action onBack, bool frozen = false)
        {
            var back = Ui.Action("Done", onBack, false);
            back.HorizontalAlignment = HorizontalAlignment.Right;
            var head = new Grid { Margin = new Thickness(32, 24, 32, 8), ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
            head.Children.Add(Ui.Column(Ui.Title(eventName + " · Leaderboard"), Ui.Subtitle(frozen ? "" : rows.Count + " ranked " + (rows.Count == 1 ? "entry" : "entries"))));
            Grid.SetColumn(back, 1);
            head.Children.Add(back);
            return Frame(head, frozen ? Frozen() : Board(rows, highlight, stageCount));
        }

        /// <summary>The leaderboard while staff keep it for the awards (DESIGN.md 12).</summary>
        public static UIElement Frozen() => new TextBlock
        {
            Text = "Results revealed at the awards",
            FontSize = 40,
            FontWeight = FontWeights.SemiBold,
            Foreground = Ui.Brush("TextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(32),
        };

        private static UIElement Frame(UIElement head, UIElement board)
        {
            var dock = new DockPanel();
            DockPanel.SetDock(head, Dock.Top);
            dock.Children.Add(head);
            dock.Children.Add(board);
            return dock;
        }

        /// <summary>Three tier bands (DESIGN.md 12). Tier 3 shows how far off; Tiers 1-2 rank by time.</summary>
        public static UIElement Board(IList<LeaderboardRow> rows, string? highlight, int stageCount)
        {
            var panel = new StackPanel { Margin = new Thickness(32, 8, 32, 32) };
            if (rows.Count == 0)
            {
                panel.Children.Add(Ui.Body("No results yet. Be the first!", 24));
            }
            FrameworkElement? highlighted = null;
            foreach (var tier in new[] { 1, 2, 3 })
            {
                var tierRows = rows.Where(r => r.Tier == tier).ToList();
                if (tierRows.Count == 0) continue;
                var caption = tier == 1 ? "Tier 1 · Accurate · ranked by time"
                    : tier == 2 ? "Tier 2 · Minor deviation (within 1%) · ranked by time"
                    : "Tier 3 · More than 1% off · ranked by accuracy";
                panel.Children.Add(new Border
                {
                    Background = Ui.TierBrush(tier),
                    CornerRadius = new CornerRadius(6, 6, 0, 0),
                    Padding = new Thickness(16, 8, 16, 8),
                    Margin = new Thickness(0, 18, 0, 0),
                    Child = new TextBlock { Text = caption, Foreground = Brushes.White, FontSize = 18, FontWeight = FontWeights.SemiBold },
                });
                foreach (var r in tierRows)
                {
                    var line = RowView(r, stageCount, r.AttemptId == highlight);
                    if (r.AttemptId == highlight) highlighted = line;
                    panel.Children.Add(line);
                }
            }
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = panel };
            if (highlighted != null) highlighted.Loaded += (s, e) => highlighted.BringIntoView();
            return scroll;
        }

        private static FrameworkElement RowView(LeaderboardRow r, int stageCount, bool highlight)
        {
            var g = new Grid { Margin = new Thickness(0) };
            foreach (var w in new[] { 70.0, 3.0, 2.5, 1.4, 1.6 })
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = w > 10 ? new GridLength(w) : new GridLength(w, GridUnitType.Star) });

            string accuracy;
            if (r.Tier == 1) accuracy = "";
            else if (r.Tier == 2) accuracy = r.ErrorPct.ToString("0.###", CultureInfo.InvariantCulture) + "% off";
            else if (r.StagesPassed < stageCount && r.Tier3Score >= 100) accuracy = "Part " + (r.StagesPassed + 1) + " not reached";
            else accuracy = r.Tier3Score.ToString("0.##", CultureInfo.InvariantCulture) + "% off" + (stageCount > 1 ? " (part " + (r.StagesPassed + 1) + ")" : "");

            var cells = new[]
            {
                ("#" + r.Rank, FontWeights.SemiBold, Ui.Brush("MutedBrush")),
                (r.Name, FontWeights.SemiBold, Ui.Brush("TextBrush")),
                (r.Company, FontWeights.Normal, Ui.Brush("MutedBrush")),
                (ContestClock.Format(r.TotalMs), FontWeights.SemiBold, Ui.Brush("TextBrush")),
                (accuracy, FontWeights.Normal, Ui.Brush("MutedBrush")),
            };
            for (var i = 0; i < cells.Length; i++)
            {
                var t = new TextBlock
                {
                    Text = cells[i].Item1,
                    FontWeight = cells[i].Item2,
                    Foreground = cells[i].Item3,
                    FontSize = 20,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(12, 10, 12, 10),
                    FontFamily = i == 3 ? new FontFamily("Consolas") : new FontFamily("Segoe UI"),
                };
                Grid.SetColumn(t, i);
                g.Children.Add(t);
            }
            return new Border
            {
                Background = highlight ? Ui.Brush("HighlightBrush") : Ui.Brush("CardBrush"),
                BorderBrush = Ui.Brush("LineBrush"),
                BorderThickness = new Thickness(1, 0, 1, 1),
                Child = g,
            };
        }

        private static BitmapImage? LoadImage(string? path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad; // don't keep the file locked
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
    }
}
