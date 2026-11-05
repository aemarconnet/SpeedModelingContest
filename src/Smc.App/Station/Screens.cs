using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Smc.App.Station
{
    /// <summary>The simple station screens (DESIGN.md 5).</summary>
    internal static class Screens
    {
        /// <summary>A message with optional buttons: busy, info and error states.</summary>
        public static UIElement Message(string title, string text, params (string Text, Action OnClick, bool Primary)[] buttons)
        {
            var col = Ui.Column(Ui.Title(title, 30), Ui.Body(text, 12));
            if (buttons.Length > 0)
            {
                var row = Ui.Row(28);
                foreach (var b in buttons) row.Children.Add(Ui.Action(b.Text, b.OnClick, b.Primary));
                col.Children.Add(row);
            }
            return Ui.Page(col, 720);
        }

        public static UIElement Instructions(string eventName, string text, Action onContinue, Action onCancel)
        {
            var body = new TextBlock
            {
                Text = text,
                FontFamily = new System.Windows.Media.FontFamily("Consolas, Segoe UI"),
                FontSize = 17,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Ui.Brush("TextBrush"),
            };
            var col = Ui.Column(
                Ui.Title(eventName),
                Ui.Subtitle("Please read the instructions"),
                new Border { Child = body, Margin = new Thickness(0, 20, 0, 0) },
                Ui.Row(28, Ui.Action("I've read the instructions", onContinue), Ui.Action("Cancel", onCancel, false)));
            return Ui.Page(col, 900);
        }

        /// <summary>Name, email or cell, company, optional consent. validate returns an error message or null.</summary>
        public static UIElement Registration(string? consentText, Func<string, string, string, bool, string?> validate, Action onCancel)
        {
            var col = Ui.Column(Ui.Title("Your details"), Ui.Subtitle("Shown on the leaderboard: your name and company. Your email or cell is only used to contact winners."));
            var name = Ui.Field(col, "Name");
            var contact = Ui.Field(col, "Email or cell", "One entry per person.");
            var company = Ui.Field(col, "Company");
            CheckBox? consent = null;
            if (!string.IsNullOrWhiteSpace(consentText))
            {
                consent = new CheckBox { Content = new TextBlock { Text = consentText, TextWrapping = TextWrapping.Wrap, FontSize = 16 }, Margin = new Thickness(0, 18, 0, 0) };
                col.Children.Add(consent);
            }
            var error = new TextBlock { Foreground = Ui.Brush("DangerBrush"), FontSize = 17, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 16, 0, 0) };
            col.Children.Add(error);

            void Submit()
            {
                var problem = validate(name.Text.Trim(), contact.Text.Trim(), company.Text.Trim(), consent?.IsChecked == true);
                error.Text = problem ?? "";
            }
            col.Children.Add(Ui.Row(20, Ui.Action("Continue", Submit), Ui.Action("Cancel", onCancel, false)));
            col.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; Submit(); }
            };
            col.Loaded += (s, e) => name.Focus();
            return Ui.Page(col, 680);
        }

        public static UIElement Ready(string entrant, string summary, Action onStart, Action onCancel)
        {
            var col = Ui.Column(
                Ui.Title("Ready, " + entrant + "?"),
                Ui.Body(summary, 16),
                Ui.Body("The clock starts when the drawing appears. SolidWorks opens a new part on the right; the drawing stays on the left.", 16),
                Ui.Row(28, Ui.Action("Start", onStart), Ui.Action("Cancel", onCancel, false)));
            return Ui.Page(col, 760);
        }
    }
}
