using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Smc.App.Station;
using Smc.Core;
using Smc.Core.Events;
using Smc.Core.Sealing;

namespace Smc.App.Prepare
{
    /// <summary>
    /// Prepare Event (DESIGN.md 13): staff pick the drawings, answer keys and rules, set the
    /// admin password, and get a sealed events\&lt;id&gt; folder for the host to hand out.
    /// Opened with "SpeedModelingContest.exe prepare [plainEventFolder]", or from the station
    /// when it has no event. Part of the admin panel in M5.
    /// </summary>
    internal sealed class PrepareEventWindow : Window
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private readonly TextBox name, eventId, timeLimit, brainstorm, t1, t2, readme, template, consent, log;
        private readonly PartFields part1, part2;
        private readonly CheckBox twoParts, recordProcess, factorySettings, personalSettings, contestAddIns, replace, useHere, askPassword;
        private readonly PasswordBox password, confirm;
        private readonly TextBlock error, target;
        private readonly Button prepare;
        private bool idEdited;
        private bool settingId;

        public PrepareEventWindow(string? plainEventFolder = null)
        {
            Title = "Prepare an event · Speed Modeling Contest";
            Width = 920;
            Height = 940;
            MinWidth = 640;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Ui.Brush("PageBrush");
            FontFamily = new FontFamily("Segoe UI");

            var col = Ui.Column(
                Ui.Title("Prepare an event", 30),
                Ui.Subtitle("Seals the drawings and answer keys with a password, so nobody can open them from the event folder. A host then sends the exam to every contest PC that joins it."));

            Section(col, "Event");
            name = Field(col, "Event name");
            eventId = Field(col, "Event ID (folder name)");
            target = Hint(col, "");
            name.TextChanged += (s, e) =>
            {
                if (idEdited) return;
                settingId = true;
                eventId.Text = EventConfig.IdFrom(name.Text);
                settingId = false;
            };
            eventId.TextChanged += (s, e) =>
            {
                if (!settingId) idEdited = eventId.Text.Length > 0;
                target.Text = "Writes " + EventPreparer.DefaultEventsFolder + "\\" + eventId.Text.Trim(); // text only: the ID may not be a valid name yet
            };
            col.Children.Add(Ui.Row(12, Ui.Action("Load settings from an event.json...", LoadFromFile, false)));

            part1 = new PartFields(col, 1);
            twoParts = Check(col, "Two parts: Part 2 changes Part 1's model and unlocks once Part 1 passes", false);
            part2 = new PartFields(col, 2);
            part2.SetEnabled(false);
            twoParts.Checked += (s, e) => part2.SetEnabled(true);
            twoParts.Unchecked += (s, e) => part2.SetEnabled(false);

            Section(col, "Rules");
            timeLimit = Field(col, "Time limit in minutes (0 = none)", "30");
            brainstorm = Field(col, "Brainstorm before Part 1 in seconds (0 = none; Model Mania uses 120)", "120");
            t1 = Field(col, "Tier 1 limit: mass and volume error up to (%)", "0.01");
            t2 = Field(col, "Tier 2 limit (%)", "1");
            recordProcess = Check(col, "Record process shots and a video of each build", true);

            Section(col, "SolidWorks on the contest PCs");
            Hint(col, "What each contest PC does to its SolidWorks while the contest runs. Everything it changes is copied first and put back when the station is quit. These three can still be changed later, in the exam's event.json.");
            factorySettings = Check(col, "Start SolidWorks from its factory settings, the same on every PC (at quit, the PC asks whether to put its own settings back)", true);
            personalSettings = Check(col, "Let each person load their own SolidWorks settings before their attempt", true);
            contestAddIns = Check(col, "Switch SolidWorks add-ins off during the contest (3Dconnexion's stays on)", true);

            Section(col, "Optional");
            readme = FileField(col, "Instructions shown to participants (README.TXT; empty = the app's)", "Text files (*.txt)|*.txt");
            template = FileField(col, "Part template (.prtdot; empty = SolidWorks' default)", "Part templates (*.prtdot)|*.prtdot");
            consent = Field(col, "Consent checkbox text (empty = none)");

            Section(col, "Admin password");
            Hint(col, "Staff need it to unlock each station and to quit or abort. It can't be recovered: if it's lost, prepare the event again.");
            password = Password(col, "Password (at least " + SealKeys.MinPasswordLength + " characters)");
            confirm = Password(col, "Type it again");

            Section(col, "Output");
            replace = Check(col, "Replace an existing event with this ID (the old folder is kept, renamed)", false);
            // On by default only where this PC already is a contest station with an exam: on a fresh
            // PC or a host, a ticked box turned the PC into a station (and started SolidWorks) as
            // soon as the window closed, which surprised the person setting up a host.
            var here = StationConfig.Load(EventPreparer.AppFolder);
            var stationNow = here != null && here.Role == StationConfig.StationRole && !string.IsNullOrWhiteSpace(here.Event);
            useHere = Check(col, "Make this PC a contest station for this exam when this window closes (leave off on the host PC)", stationNow);
            askPassword = Check(col, "Ask for the password when a station starts (off: stations open by themselves; staff actions always need it)", false);

            error = new TextBlock { Foreground = Ui.Brush("DangerBrush"), FontSize = 16, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 16, 0, 0) };
            col.Children.Add(error);
            prepare = Ui.Action("Prepare event", () => _ = PrepareAsync());
            col.Children.Add(Ui.Row(16, prepare, Ui.Action("Close", Close, false)));

            log = new TextBox
            {
                IsReadOnly = true,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 140,
                Margin = new Thickness(0, 20, 0, 0),
                BorderBrush = Ui.Brush("LineBrush"),
            };
            AutomationProperties.SetName(log, "Progress");
            col.Children.Add(log);

            Content = Ui.Page(col, 860);
            form = col;
            target.Text = "Writes " + EventPreparer.DefaultEventsFolder + "\\<event ID>";
            if (plainEventFolder != null) Load(plainEventFolder);
            ContentRendered += (s, e) =>
            {
                WindowDocking.FitToWorkArea(this); // the title bar must be reachable on any monitor
                Snapshot("prepare-01-opened.png");
            };
        }

        private readonly StackPanel form;
        private static readonly string? SnapshotDir = Environment.GetEnvironmentVariable("SMC_SNAPSHOTS");

        // Test hook (SMC_SNAPSHOTS=<folder>, as on the station): the whole form as a PNG.
        private void Snapshot(string file)
        {
            if (string.IsNullOrEmpty(SnapshotDir)) return;
            Dispatcher.BeginInvoke(new Action(() => StationWindow.Snapshot(form, Ui.Brush("CardBrush"), Path.Combine(SnapshotDir!, file))),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        /// <summary>Set once an event was prepared and this station now uses it.</summary>
        public bool StationChanged { get; private set; }

        private sealed class PartFields
        {
            private readonly UIElement[] all;

            public PartFields(Panel col, int n)
            {
                var header = Section(col, "Part " + n);
                Title = Field(col, "Title shown to participants", "Part " + n);
                Drawing = FileField(col, "Drawing (PDF)", "PDF drawings (*.pdf)|*.pdf");
                Key = FileField(col, "Answer key (SLDPRT, with its material applied)", "SOLIDWORKS parts (*.sldprt)|*.sldprt");
                Material = Field(col, "Material named on the drawing (a reminder for participants)");
                all = new UIElement[] { header, Title, (UIElement)Drawing.Parent, (UIElement)Key.Parent, Material };
            }

            public TextBox Title { get; }
            public TextBox Drawing { get; }
            public TextBox Key { get; }
            public TextBox Material { get; }

            public void SetEnabled(bool on)
            {
                foreach (var e in all)
                {
                    e.IsEnabled = on;
                    e.Opacity = on ? 1 : 0.5;
                }
            }

            public StageConfig ToStage() => new StageConfig
            {
                Title = Title.Text.Trim(),
                Drawing = Drawing.Text.Trim(),
                Key = Key.Text.Trim(),
                MaterialHint = Material.Text.Trim(),
            };

            public void From(StageConfig s)
            {
                Title.Text = s.Title;
                Drawing.Text = s.Drawing;
                Key.Text = s.Key;
                Material.Text = s.MaterialHint;
            }
        }

        private PrepareRequest? Build(out string? problem)
        {
            problem = null;
            if (!TryNumber(timeLimit.Text, out var minutes) || !TryNumber(brainstorm.Text, out var seconds) || !TryNumber(t1.Text, out var tier1) || !TryNumber(t2.Text, out var tier2))
            {
                problem = "The time limit, brainstorm and tier limits must be numbers.";
                return null;
            }
            if (password.Password != confirm.Password)
            {
                problem = "The two passwords don't match.";
                return null;
            }
            var settings = new EventConfig
            {
                EventId = eventId.Text.Trim(),
                Name = name.Text.Trim(),
                TimeLimitSec = (int)Math.Round(minutes * 60),
                BrainstormSec = (int)Math.Round(seconds),
                RecordProcess = recordProcess.IsChecked == true,
                FactorySettings = factorySettings.IsChecked == true,
                PersonalSettings = personalSettings.IsChecked == true,
                ContestAddIns = contestAddIns.IsChecked == true,
                ConsentText = consent.Text.Trim().Length > 0 ? consent.Text.Trim() : null,
            };
            settings.Tiers.T1ErrPct = tier1;
            settings.Tiers.T2ErrPct = tier2;
            settings.Stages.Add(part1.ToStage());
            if (twoParts.IsChecked == true) settings.Stages.Add(part2.ToStage());
            for (var i = 0; i < settings.Stages.Count; i++)
                if (settings.Stages[i].Title.Length == 0) settings.Stages[i].Title = "Part " + (i + 1);
            return new PrepareRequest
            {
                Settings = settings,
                ReadmePath = readme.Text.Trim().Length > 0 ? readme.Text.Trim() : null,
                TemplatePath = template.Text.Trim().Length > 0 ? template.Text.Trim() : null,
                Password = password.Password,
                EventsFolder = EventPreparer.DefaultEventsFolder,
                Replace = replace.IsChecked == true,
                UseOnThisStation = useHere.IsChecked == true,
                OpenWithoutPassword = askPassword.IsChecked != true,
            };
        }

        private async System.Threading.Tasks.Task PrepareAsync()
        {
            var request = Build(out var problem);
            var problems = request != null ? EventPreparer.Check(request) : new System.Collections.Generic.List<string> { problem! };
            error.Text = string.Join("\n", problems);
            if (problems.Count > 0)
            {
                Snapshot("prepare-02-refused.png");
                return;
            }

            prepare.IsEnabled = false;
            log.Clear();
            try
            {
                await EventPreparer.RunAsync(request!, Append);
                StationChanged = request!.UseOnThisStation;
                password.Clear();
                confirm.Clear();
                MessageBox.Show(this, "The event is sealed and ready:\n" + Path.Combine(request.EventsFolder, request.Settings.EventId) +
                    "\n\n" + EventPreparer.NextStep(request.UseOnThisStation), "Event prepared", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Log.Error("Prepare Event failed", ex);
                Append("FAILED: " + ex.Message);
                error.Text = ex.Message;
            }
            finally
            {
                prepare.IsEnabled = true;
            }
        }

        private void Append(string line)
        {
            Log.Info("Prepare Event: " + line.Trim());
            Dispatcher.Invoke(() =>
            {
                log.AppendText(DateTime.Now.ToString("HH:mm:ss", Inv) + "  " + line + Environment.NewLine);
                log.ScrollToEnd();
            });
        }

        private void LoadFromFile()
        {
            var dialog = new OpenFileDialog { Filter = "Event settings (event.json)|event.json", InitialDirectory = EventPreparer.DefaultEventsFolder };
            if (dialog.ShowDialog(this) == true) Load(Path.GetDirectoryName(dialog.FileName)!);
        }

        private void Load(string folder)
        {
            try
            {
                var plain = EventConfig.Load(folder);
                var r = EventPreparer.FromPlainEvent(plain);
                var s = r.Settings;
                name.Text = s.Name;
                idEdited = true;
                eventId.Text = s.EventId;
                part1.From(s.Stages[0]);
                twoParts.IsChecked = s.Stages.Count > 1;
                if (s.Stages.Count > 1) part2.From(s.Stages[1]);
                timeLimit.Text = (s.TimeLimitSec / 60.0).ToString("0.##", Inv);
                brainstorm.Text = s.BrainstormSec.ToString(Inv);
                t1.Text = s.Tiers.T1ErrPct.ToString("0.####", Inv);
                t2.Text = s.Tiers.T2ErrPct.ToString("0.####", Inv);
                recordProcess.IsChecked = s.RecordProcess;
                factorySettings.IsChecked = s.FactorySettings;
                personalSettings.IsChecked = s.PersonalSettings;
                contestAddIns.IsChecked = s.ContestAddIns;
                readme.Text = r.ReadmePath ?? "";
                template.Text = r.TemplatePath ?? "";
                consent.Text = s.ConsentText ?? "";
                error.Text = plain.IsSealed ? "That event is sealed: its settings were loaded, but choose the drawings and keys again." : "";
            }
            catch (Exception ex)
            {
                error.Text = "Couldn't load " + folder + ": " + ex.Message;
            }
        }

        private static bool TryNumber(string text, out double value) =>
            double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out value) && value >= 0
            || double.TryParse(text.Trim(), NumberStyles.Float, Inv, out value) && value >= 0;

        private static TextBlock Section(Panel col, string text)
        {
            var t = new TextBlock { Text = text, FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Ui.Brush("BrandBrush"), Margin = new Thickness(0, 26, 0, 0) };
            col.Children.Add(t);
            return t;
        }

        private static TextBox Field(Panel col, string label, string value = "")
        {
            var box = Ui.Field(col, label);
            box.FontSize = 17;
            box.Text = value;
            return box;
        }

        private static TextBlock Hint(Panel col, string text)
        {
            var t = new TextBlock { Text = text, Foreground = Ui.Brush("MutedBrush"), FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
            col.Children.Add(t);
            return t;
        }

        private static CheckBox Check(Panel col, string text, bool on)
        {
            var c = new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 16 }, IsChecked = on, Margin = new Thickness(0, 14, 0, 0) };
            AutomationProperties.SetName(c, text);
            col.Children.Add(c);
            return c;
        }

        private static PasswordBox Password(Panel col, string label)
        {
            col.Children.Add(new TextBlock { Text = label, Style = Ui.Style("FieldLabel") });
            var box = new PasswordBox { FontSize = 17, Padding = new Thickness(8, 6, 8, 6), BorderBrush = Ui.Brush("LineBrush") };
            AutomationProperties.SetName(box, label);
            col.Children.Add(box);
            return box;
        }

        private static TextBox FileField(Panel col, string label, string filter)
        {
            col.Children.Add(new TextBlock { Text = label, Style = Ui.Style("FieldLabel") });
            var box = new TextBox { Style = Ui.Style("Field"), FontSize = 15 };
            AutomationProperties.SetName(box, label);
            var browse = new Button { Content = "Browse...", Style = Ui.Style("QuietButton"), Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(8, 0, 0, 0), FontSize = 15 };
            browse.Click += (s, e) =>
            {
                var dialog = new OpenFileDialog { Filter = filter + "|All files (*.*)|*.*" };
                var current = box.Text.Trim();
                if (current.Length > 0 && Directory.Exists(Path.GetDirectoryName(current))) dialog.InitialDirectory = Path.GetDirectoryName(current);
                if (dialog.ShowDialog(Window.GetWindow(box)) == true) box.Text = dialog.FileName;
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(box);
            Grid.SetColumn(browse, 1);
            grid.Children.Add(browse);
            col.Children.Add(grid);
            return box;
        }
    }
}
