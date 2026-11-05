using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Smc.App.Drawings;

namespace Smc.App.Station
{
    /// <summary>
    /// The panel beside SolidWorks while modeling: a header strip with who,
    /// which stage and the clock, the drawing, and one Submit button
    /// (DESIGN.md 5.2, the exam-client pattern). Before modeling it can show a
    /// brainstorm: the same drawing full screen with a countdown and a
    /// "Start modeling now" button. The viewer is kept, so zoom and pan carry over.
    /// </summary>
    internal sealed class ModelingScreen : DockPanel
    {
        private readonly TextBlock clock;
        private readonly TextBlock remaining;
        private readonly TextBlock phase;
        private readonly Border phaseChip;
        private readonly TextBlock footnote;
        private readonly Button action;
        private Action? onAction;

        public ModelingScreen(string eventName, string entrant, string stage)
        {
            Background = Ui.Brush("PageBrush");

            clock = new TextBlock { FontSize = 40, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, FontFamily = new FontFamily("Consolas"), HorizontalAlignment = HorizontalAlignment.Right };
            remaining = new TextBlock { FontSize = 16, Foreground = Ui.Brush("HeaderSubtleBrush"), HorizontalAlignment = HorizontalAlignment.Right };
            phase = new TextBlock { Foreground = Brushes.White, FontSize = 15, FontWeight = FontWeights.SemiBold };
            phaseChip = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 3, 10, 3),
                Margin = new Thickness(8, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = phase,
                Visibility = Visibility.Collapsed,
            };
            var chips = Ui.Row(0,
                new Border
                {
                    Background = Ui.Brush("AccentBrush"),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(10, 3, 10, 3),
                    Margin = new Thickness(0, 6, 0, 0),
                    Child = new TextBlock { Text = stage, Foreground = Brushes.White, FontSize = 15, FontWeight = FontWeights.SemiBold },
                },
                phaseChip);
            var left = Ui.Column(
                new TextBlock { Text = eventName, FontSize = 15, Foreground = Ui.Brush("HeaderSubtleBrush"), TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = entrant, FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis },
                chips);
            var header = new Grid { ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } } };
            header.Children.Add(left);
            var right = Ui.Column(clock, remaining);
            Grid.SetColumn(right, 1);
            header.Children.Add(right);
            var top = new Border { Background = Ui.Brush("HeaderBrush"), Padding = new Thickness(20, 14, 20, 14), Child = header };
            SetDock(top, Dock.Top);
            Children.Add(top);

            footnote = new TextBlock { FontSize = 15, Foreground = Ui.Brush("MutedBrush"), TextWrapping = TextWrapping.Wrap };
            action = Ui.Action("", () => onAction?.Invoke());
            action.Margin = new Thickness(0, 10, 0, 0);
            action.FontSize = 22;
            action.HorizontalAlignment = HorizontalAlignment.Stretch;
            var bottom = new Border
            {
                Background = Ui.Brush("CardBrush"),
                BorderBrush = Ui.Brush("LineBrush"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(20, 12, 20, 16),
                Child = Ui.Column(footnote, action),
            };
            SetDock(bottom, Dock.Bottom);
            Children.Add(bottom);

            Viewer = new DrawingViewer { Margin = new Thickness(12), ShowRenderStats = false };
            Children.Add(Viewer);
        }

        public DrawingViewer Viewer { get; }

        /// <summary>Brainstorm: countdown in the header, "Start modeling now" at the bottom.</summary>
        public void SetBrainstorm(string text, Action onStartNow)
        {
            phase.Text = "Brainstorm";
            phaseChip.Background = Ui.Brush("WarnBrush");
            phaseChip.Visibility = Visibility.Visible;
            footnote.Text = text;
            action.Content = "Start modeling now";
            onAction = onStartNow;
            remaining.Text = "until SolidWorks opens";
            remaining.Foreground = Ui.Brush("HeaderSubtleBrush");
        }

        public void UpdateBrainstorm(string countdown) => clock.Text = countdown;

        /// <summary>Modeling: the running clock and the Submit button.</summary>
        public void SetModeling(string submitText, string text, Action onSubmit)
        {
            phaseChip.Visibility = Visibility.Collapsed;
            footnote.Text = text;
            action.Content = submitText;
            onAction = onSubmit;
        }

        public void UpdateClock(string elapsed, string? left, bool warning)
        {
            clock.Text = elapsed;
            remaining.Text = left == null ? "" : left + " left";
            remaining.Foreground = warning ? Brushes.Orange : Ui.Brush("HeaderSubtleBrush");
        }

        public void SetSubmitEnabled(bool enabled) => action.IsEnabled = enabled;
    }
}
