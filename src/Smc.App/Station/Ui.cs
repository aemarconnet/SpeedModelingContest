using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Smc.App.Station
{
    /// <summary>Small builders for the station screens, using the Theme.xaml resources.</summary>
    internal static class Ui
    {
        public static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
        public static Style Style(string key) => (Style)Application.Current.FindResource(key);

        public static TextBlock Title(string text, double size = 34) =>
            new TextBlock { Text = text, Style = Style("Title"), FontSize = size };

        public static TextBlock Subtitle(string text) => new TextBlock { Text = text, Style = Style("Subtitle") };

        public static TextBlock Body(string text, double top = 0) =>
            new TextBlock { Text = text, Style = Style("Body"), Margin = new Thickness(0, top, 0, 0) };

        public static Button Action(string text, Action onClick, bool primary = true)
        {
            var b = new Button { Content = text, Style = Style(primary ? "ActionButton" : "QuietButton") };
            b.Click += (s, e) => onClick();
            return b;
        }

        public static StackPanel Row(double top, params UIElement[] items)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, top, 0, 0) };
            foreach (var i in items) p.Children.Add(i);
            return p;
        }

        public static StackPanel Column(params UIElement[] items)
        {
            var p = new StackPanel();
            foreach (var i in items) p.Children.Add(i);
            return p;
        }

        /// <summary>A centred card on the page, scrolling if the window is small.</summary>
        public static UIElement Page(UIElement content, double maxWidth = 820)
        {
            var card = new Border { Style = Style("Card"), Child = content, MaxWidth = maxWidth, Margin = new Thickness(32) };
            return new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new Grid { Children = { card }, VerticalAlignment = VerticalAlignment.Center },
            };
        }

        public static TextBox Field(Panel into, string label, string? hint = null)
        {
            into.Children.Add(new TextBlock { Text = label, Style = Style("FieldLabel") });
            var box = new TextBox { Style = Style("Field") };
            AutomationProperties.SetName(box, label);
            into.Children.Add(box);
            if (hint != null)
                into.Children.Add(new TextBlock { Text = hint, Foreground = Brush("MutedBrush"), FontSize = 14, Margin = new Thickness(0, 4, 0, 0) });
            return box;
        }

        public static Brush TierBrush(int tier) => Brush(tier == 1 ? "Tier1Brush" : tier == 2 ? "Tier2Brush" : "Tier3Brush");

        public static string TierName(int tier) =>
            tier == 1 ? "Tier 1 · Accurate" : tier == 2 ? "Tier 2 · Minor deviation" : "Tier 3 · Over the limit";

        /// <summary>The result headline, for the result screen and the process video.</summary>
        public static string Headline(Smc.Core.Attempts.Attempt a, Func<int, string> stageTitle)
        {
            var f = a.Final;
            if (f == null || a.Stages.Count == 0 || a.Status == Smc.Core.Attempts.AttemptStatus.DQIntegrity || a.Status == Smc.Core.Attempts.AttemptStatus.NeedsReview)
                return "Submitted · result under review";
            // Tier 3 because time ran out after a passed part, not because of accuracy.
            var notReached = f.Tier == 3 && a.Stages[a.Stages.Count - 1].Passed && f.StagesPassed < a.StageCount;
            return notReached ? "Tier 3 · " + stageTitle(f.StagesPassed) + " not reached" : TierName(f.Tier);
        }
    }
}
