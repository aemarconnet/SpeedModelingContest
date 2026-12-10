using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Smc.App.Station;
using Smc.Core;
using Smc.Core.Admin;
using Smc.Core.Attempts;
using Smc.Core.Delivery;
using Smc.Core.Events;
using Smc.Core.Ranking;
using Smc.Core.Timing;

namespace Smc.App.Admin
{
    /// <summary>What the panel works on: a station's own results, or everyone's at the host.</summary>
    internal sealed class AdminContext
    {
        public AdminContext(EventPackage package, AttemptStore store, string where)
        {
            Package = package;
            Store = store;
            Where = where;
        }

        public EventPackage Package { get; }
        public AttemptStore Store { get; }

        /// <summary>Recorded with each decision: the station ID, or the host's.</summary>
        public string Where { get; }

        /// <summary>At the host: decisions go through its store. Null at a station.</summary>
        public HostStore? Host { get; set; }

        /// <summary>At a station: a changed attempt goes out again as a new revision.</summary>
        public Action<Attempt>? Redeliver { get; set; }

        /// <summary>The leaderboard was frozen or revealed (the shared folder's flag follows).</summary>
        public Action<bool>? FreezeChanged { get; set; }

        /// <summary>This PC's station.json, for the Network and settings tab (station and host).</summary>
        public StationConfig? Station { get; set; }

        public string AppFolder { get; set; } = "";

        // What staff asked for, acted on when the panel closes.
        public bool SettingsChanged { get; set; }

        /// <summary>The role or the host's own settings changed: the app starts again with them.</summary>
        public bool RestartRequested { get; set; }

        /// <summary>While this PC serves the browser pages (a host, or a local station): the staff status code (DESIGN.md 11.2), shown only here.</summary>
        public string? ViewCode { get; set; }

        /// <summary>While this PC serves the browser pages: their port.</summary>
        public int WebPort { get; set; }
        public bool SyncUsbRequested { get; set; }

        /// <summary>At a running host: its join code as staff read it out (DESIGN.md 11.3), shown only here.</summary>
        public Func<string>? JoinCode { get; set; }

        /// <summary>At a running host: makes a new join code (the old one stops working) and returns it.</summary>
        public Func<string>? NewJoinCode { get; set; }

        /// <summary>At a station: staff asked to join another host's event; the Join screen opens when the panel closes.</summary>
        public bool JoinRequested { get; set; }
    }

    /// <summary>The admin panel (DESIGN.md 13): Ctrl+Shift+A and the event password, on station and host.</summary>
    internal sealed class AdminWindow : Window
    {
        private readonly AdminContext ctx;
        private readonly ListBox results = new ListBox { MinHeight = 200 };
        private readonly ComboBox filter = new ComboBox { Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly TextBox details = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontSize = 14, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 220, MaxHeight = 300 };
        private readonly Image overlay = new Image { MaxHeight = 180, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        private readonly TextBox noteBox = new TextBox { FontSize = 15, Padding = new Thickness(6, 4, 6, 4) };
        private readonly TextBox creditPart = new TextBox { FontSize = 15, Width = 60, Text = "1", Padding = new Thickness(6, 4, 6, 4) };
        private readonly TextBox creditSeconds = new TextBox { FontSize = 15, Width = 90, Padding = new Thickness(6, 4, 6, 4) };
        private readonly TextBlock message = new TextBlock { FontSize = 15, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        private readonly Button freeze;
        private readonly TextBox exportFolder = new TextBox { FontSize = 15, Padding = new Thickness(6, 4, 6, 4) };
        private readonly TextBox purgeConfirm = new TextBox { FontSize = 15, Width = 180, Padding = new Thickness(6, 4, 6, 4) };
        private readonly ListBox reservations = new ListBox { MinHeight = 160 };
        private string? selected;

        public AdminWindow(AdminContext ctx)
        {
            this.ctx = ctx;
            Title = "Admin panel · " + ctx.Package.Config.Name + " · " + ctx.Where;
            Width = 1100;
            Height = 860;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = Ui.Brush("PageBrush");
            FontFamily = new FontFamily("Segoe UI");
            freeze = Ui.Action("Freeze the leaderboard", ToggleFreeze);

            var tabs = new TabControl { Margin = new Thickness(16, 16, 16, 8), FontSize = 15 };
            tabs.Items.Add(new TabItem { Header = "Results", Content = ResultsTab() });
            tabs.Items.Add(new TabItem { Header = "Leaderboard and data", Content = DataTab() });
            if (ctx.Station != null) tabs.Items.Add(new TabItem { Header = "Network and settings", Content = SettingsTab(ctx.Station) });
            if (ctx.Host != null && ctx.Station != null) tabs.Items.Add(new TabItem { Header = "Stations and exams", Content = StationsTab(ctx.Station) });
            if (ctx.Host != null) tabs.Items.Add(new TabItem { Header = "Reservations", Content = ReservationsTab() });

            var dock = new DockPanel();
            var bottom = new DockPanel { Margin = new Thickness(16, 0, 16, 12) };
            var close = Ui.Action("Close", Close, false);
            DockPanel.SetDock(close, Dock.Right);
            bottom.Children.Add(close);
            bottom.Children.Add(message);
            DockPanel.SetDock(bottom, Dock.Bottom);
            dock.Children.Add(bottom);
            dock.Children.Add(tabs);
            Content = dock;

            ContentRendered += (s, e) => WindowDocking.FitToWorkArea(this);
            UpdateFreezeButton();
            RefreshResults();
        }

        private void Say(string text, bool problem = false)
        {
            message.Text = text;
            message.Foreground = problem ? Ui.Brush("DangerBrush") : Ui.Brush("TextBrush");
        }

        private static T Named<T>(T element, string name) where T : DependencyObject
        {
            AutomationProperties.SetName(element, name);
            return element;
        }

        private static StackPanel Labeled(string label, UIElement field)
        {
            var col = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            col.Children.Add(new TextBlock { Text = label, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            col.Children.Add(field);
            return col;
        }

        // ---------------------------------------------------------------- Results

        private UIElement ResultsTab()
        {
            foreach (var f in new[] { "All results", "Held for review", "Voided" }) filter.Items.Add(f);
            filter.SelectedIndex = 0;
            filter.SelectionChanged += (s, e) => RefreshResults();
            results.SelectionChanged += (s, e) => { selected = (results.SelectedItem as ListBoxItem)?.Tag as string; ShowDetails(); };
            Named(results, "Results");
            Named(details, "Details");
            Named(filter, "Show");
            Named(noteBox, "Note or reason");
            Named(creditPart, "Part");
            Named(creditSeconds, "Seconds to credit");

            var left = new DockPanel { Margin = new Thickness(8) };
            DockPanel.SetDock(filter, Dock.Top);
            left.Children.Add(filter);
            results.Margin = new Thickness(0, 8, 0, 0);
            left.Children.Add(results);

            var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            foreach (var (text, action) in new[]
            {
                ("Approve", AdminAction.Approve), ("Disqualify", AdminAction.ConfirmDQ), ("Void", AdminAction.Void), ("Reinstate", AdminAction.Reinstate), ("Add note", AdminAction.Note),
            })
            {
                var a = action;
                var b = Ui.Action(text, () => Decide(a), a == AdminAction.Approve);
                b.Margin = new Thickness(0, 4, 8, 4);
                b.Padding = new Thickness(14, 6, 14, 6);
                b.FontSize = 15;
                actions.Children.Add(b);
            }
            var credit = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            credit.Children.Add(Labeled("Part", creditPart));
            var secs = Labeled("Seconds to credit", creditSeconds);
            secs.Margin = new Thickness(12, 10, 12, 0);
            credit.Children.Add(secs);
            var give = Ui.Action("Credit time", Credit, false);
            give.VerticalAlignment = VerticalAlignment.Bottom;
            give.Padding = new Thickness(14, 6, 14, 6);
            give.FontSize = 15;
            credit.Children.Add(give);

            var right = new StackPanel { Margin = new Thickness(8) };
            right.Children.Add(details);
            right.Children.Add(overlay);
            right.Children.Add(Labeled("Note or reason (kept with the decision)", noteBox));
            right.Children.Add(actions);
            right.Children.Add(credit);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6, GridUnitType.Star) });
            grid.Children.Add(left);
            var scroll = new ScrollViewer { Content = right, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            Grid.SetColumn(scroll, 1);
            grid.Children.Add(scroll);
            return grid;
        }

        private static bool IsHeld(Attempt a) => a.Status == AttemptStatus.NeedsReview || a.Status == AttemptStatus.DQIntegrity;

        private void RefreshResults()
        {
            var all = ctx.Store.LoadAll().Where(a => a.Status != AttemptStatus.InProgress).OrderByDescending(a => a.StartedUtc).ToList();
            var show = filter.SelectedIndex == 1 ? all.Where(IsHeld) : filter.SelectedIndex == 2 ? all.Where(a => a.Status == AttemptStatus.Voided) : all;
            var keep = selected;
            results.Items.Clear();
            foreach (var a in show)
            {
                var time = a.Final != null ? ContestClock.Format(a.Final.TotalMs) : "-";
                var item = new ListBoxItem { Content = a.Entrant.Name + "  ·  " + Status(a) + "  ·  " + time + "  ·  " + a.StationId, Tag = a.AttemptId, FontSize = 15 };
                results.Items.Add(item);
                if (a.AttemptId == keep) results.SelectedItem = item;
            }
            ShowDetails();
        }

        private static string Status(Attempt a)
        {
            switch (a.Status)
            {
                case AttemptStatus.Graded: return "Tier " + (a.Final?.Tier ?? 0);
                case AttemptStatus.NeedsReview: return "Held for review";
                case AttemptStatus.DQIntegrity: return "Held: integrity";
                case AttemptStatus.Voided: return "Voided";
                case AttemptStatus.Aborted: return "Aborted";
                default: return a.Status.ToString();
            }
        }

        private void ShowDetails()
        {
            overlay.Source = null;
            var a = selected != null ? ctx.Store.Load(selected) : null;
            if (a == null)
            {
                details.Text = "Choose a result.";
                return;
            }
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine(a.Entrant.Name + ", " + a.Entrant.Company + (a.Entrant.Contact.Length > 0 ? ", " + a.Entrant.Contact : " (contact purged)"));
            sb.AppendLine("Station " + a.StationId + ", started " + a.StartedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) + ". Status: " + Status(a));
            if (a.Final != null) sb.AppendLine("Total " + ContestClock.Format(a.Final.TotalMs) + ", " + a.Final.StagesPassed + " of " + a.StageCount + " parts passed, error " + a.Final.ErrorPct.ToString("0.####", inv) + " %");
            foreach (var s in a.Stages)
            {
                sb.AppendLine();
                sb.AppendLine(s.Title + ": Tier " + s.Tier + ", " + ContestClock.Format(s.ElapsedMs) + (s.CreditedMs > 0 ? " (" + ContestClock.Format(s.CreditedMs) + " credited)" : "") +
                              ", error " + s.ErrorPct.ToString("0.####", inv) + " %" + (s.OverlapPct.HasValue ? ", shape " + s.OverlapPct.Value.ToString("0.##", inv) + " %" : ""));
                foreach (var f in s.IntegrityHard) sb.AppendLine("  HARD: " + f);
                foreach (var f in s.IntegritySoft) sb.AppendLine("  soft: " + f);
                if (s.Reason.Length > 0) sb.AppendLine("  " + s.Reason);
                var own = s.Features.Where(x => !x.Template).Select(x => x.Name).ToList();
                if (own.Count > 0) sb.AppendLine("  features: " + string.Join(", ", own));
            }
            if (a.AdminNotes.Count + a.AdminHistory.Count > 0)
            {
                sb.AppendLine();
                foreach (var n in a.AdminNotes) sb.AppendLine(n);
                foreach (var x in a.AdminHistory) sb.AppendLine(ResultsCsv.Describe(x));
            }
            details.Text = sb.ToString();

            var last = a.Stages.LastOrDefault(s => AtRest.Exists(s.OverlayImage));
            if (last == null) return;
            try
            {
                var bytes = AtRest.Read(ctx.Package, ctx.Store.FolderFor(a.AttemptId), a.AttemptId, last.OverlayImage);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = new MemoryStream(bytes);
                image.EndInit();
                overlay.Source = image;
            }
            catch (Exception ex) when (ex is IOException || ex is NotSupportedException || ex is Smc.Core.Sealing.SealException)
            {
                Log.Warn("Showing the overlay of " + a.AttemptId + ": " + ex.Message);
            }
        }

        private void Decide(string action, int stage = -1, long ms = 0)
        {
            if (selected == null)
            {
                Say("Choose a result first.", true);
                return;
            }
            try
            {
                if (ctx.Host != null)
                {
                    ctx.Host.Decide(selected, action, ctx.Where, noteBox.Text.Trim(), stage, ms);
                }
                else
                {
                    var a = ctx.Store.Load(selected) ?? throw new InvalidOperationException("That result is gone.");
                    AdminActions.Apply(a, action, ctx.Where, noteBox.Text.Trim(), stage, ms);
                    ctx.Store.Save(a);
                    ctx.Redeliver?.Invoke(a);
                }
                Log.Info("Admin: " + action + " on " + selected + " at " + ctx.Where);
                Say(action == AdminAction.Note ? "Note saved." : "Done: " + action + ".");
                noteBox.Text = "";
                RefreshResults();
            }
            catch (InvalidOperationException ex)
            {
                Say(ex.Message, true);
            }
        }

        private void Credit()
        {
            if (!int.TryParse(creditPart.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var part) || part < 1
                || !double.TryParse(creditSeconds.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0)
            {
                Say("Give the part number and the seconds to credit.", true);
                return;
            }
            Decide(AdminAction.CreditTime, part - 1, (long)Math.Round(seconds * 1000));
        }

        // ---------------------------------------------------------------- Leaderboard and data

        private UIElement DataTab()
        {
            exportFolder.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SMC export", ctx.Package.Config.EventId);
            Named(exportFolder, "Export folder");
            Named(purgeConfirm, "Type PURGE to confirm");
            var col = new StackPanel { Margin = new Thickness(16) };
            col.Children.Add(new TextBlock { Text = "Leaderboard", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Ui.Brush("BrandBrush") });
            col.Children.Add(Ui.Body("Frozen boards say \"Results revealed at the awards\", and participants see their tier and time but no rank." + (ctx.Host != null ? " Stations follow this host." : "")));
            col.Children.Add(Ui.Row(10, freeze));
            col.Children.Add(new TextBlock { Text = "Export", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Ui.Brush("BrandBrush"), Margin = new Thickness(0, 22, 0, 0) });
            col.Children.Add(Labeled("Export folder (a USB stick is fine)", exportFolder));
            col.Children.Add(Ui.Row(10, Ui.Action("Export results (CSV)", ExportCsv, false), Ui.Action("Export submissions", () => _ = ExportSubmissionsAsync(), false), Ui.Action("Open the data folder", OpenData, false)));
            col.Children.Add(Ui.Body("Submissions are the parts and process videos, named for the grading macro: \"First Last - Event Part 1.SLDPRT\"."));
            col.Children.Add(new TextBlock { Text = "USB", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Ui.Brush("BrandBrush"), Margin = new Thickness(0, 22, 0, 0) });
            col.Children.Add(Ui.Row(10, Ui.Action("Sync with a USB stick", () => { ctx.SyncUsbRequested = true; Close(); }, false)));
            col.Children.Add(new TextBlock { Text = "After the event", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Ui.Brush("BrandBrush"), Margin = new Thickness(0, 22, 0, 0) });
            col.Children.Add(Ui.Body("Purge deletes every email and cell number here. Results stay, and a purged person still can't enter again. It can't be undone: export first if you need the contacts."));
            col.Children.Add(Labeled("Type PURGE to confirm", purgeConfirm));
            col.Children.Add(Ui.Row(10, Ui.Action("Purge contact details", Purge, false)));
            return new ScrollViewer { Content = col, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        private void UpdateFreezeButton() =>
            freeze.Content = AdminState.Load(ctx.Store.Root).Frozen ? "Reveal the leaderboard" : "Freeze the leaderboard";

        private void ToggleFreeze()
        {
            var state = AdminState.Load(ctx.Store.Root);
            state.Frozen = !state.Frozen;
            state.Save(ctx.Store.Root);
            ctx.FreezeChanged?.Invoke(state.Frozen);
            Log.Info("Admin: leaderboard " + (state.Frozen ? "frozen" : "revealed") + " at " + ctx.Where);
            Say(state.Frozen ? "The leaderboard is frozen." : "The leaderboard is revealed.");
            UpdateFreezeButton();
        }

        private void ExportCsv()
        {
            try
            {
                var all = ctx.Store.LoadAll();
                var path = Path.Combine(exportFolder.Text.Trim(), ctx.Package.Config.EventId + " results.csv");
                ResultsCsv.Write(path, all, Leaderboard.Rank(all));
                Log.Info("Admin: results exported to " + path);
                Say(all.Count + " result(s) written to " + path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                Say("Couldn't write the CSV: " + ex.Message, true);
            }
        }

        private async Task ExportSubmissionsAsync()
        {
            Say("Exporting...");
            var folder = exportFolder.Text.Trim();
            try
            {
                var n = await Task.Run(() => AtRest.ExportSubmissions(ctx.Package, ctx.Store, folder));
                Log.Info("Admin: " + n + " submission file(s) exported to " + folder);
                Say(n + " file(s) written to " + folder);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is Smc.Core.Sealing.SealException)
            {
                Say("Couldn't export: " + ex.Message, true);
            }
        }

        private void OpenData()
        {
            try { Process.Start("explorer.exe", "\"" + ctx.Store.Root + "\""); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is IOException) { Say(ex.Message, true); }
        }

        private void Purge()
        {
            if (purgeConfirm.Text.Trim() != "PURGE")
            {
                Say("Type PURGE first.", true);
                return;
            }
            int n;
            if (ctx.Host != null)
            {
                n = ctx.Host.PurgeContacts();
            }
            else
            {
                var state = AdminState.Load(ctx.Store.Root);
                state.ContactsPurged = true;
                state.Save(ctx.Store.Root);
                n = 0;
                foreach (var a in ctx.Store.LoadAll())
                {
                    if (!ContactPurge.Purge(a, ctx.Package)) continue;
                    ctx.Store.Save(a);
                    ctx.Redeliver?.Invoke(a);
                    n++;
                }
            }
            Log.Info("Admin: contacts purged on " + n + " record(s) at " + ctx.Where);
            purgeConfirm.Text = "";
            Say("Contact details purged from " + n + " record(s).");
            RefreshResults();
        }

        // ---------------------------------------------------------------- Network and settings

        private static TextBox Input(string name, string text, double width = double.NaN) =>
            Named(new TextBox { Text = text, FontSize = 15, Width = width, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 90, Padding = new Thickness(6, 4, 6, 4) }, name);

        private static GroupBox Box(string header, UIElement content) =>
            new GroupBox
            {
                Header = new TextBlock { Text = header, FontSize = 16, FontWeight = FontWeights.SemiBold },
                Content = content,
                Padding = new Thickness(10, 4, 10, 10),
                Margin = new Thickness(0, 14, 0, 0),
            };

        // Whether the app asks for the event password at start (agreed 2026-11-11: by default it
        // doesn't; the event folder holds an unlock file). Staff actions always ask for it.
        private UIElement PasswordAtStartBox()
        {
            var state = new TextBlock { FontSize = 15, TextWrapping = TextWrapping.Wrap };
            Button? toggle = null;
            void Show()
            {
                var open = ctx.Package.HasUnlockFile;
                state.Text = open
                    ? "The app opens this event without the password: its folder holds an unlock file (event.unlock), and so does every copy of it. The admin panel, quit, abort and recovery still ask for the password."
                    : "The app asks for the event password when it starts.";
                toggle!.Content = open ? "Ask for the password at start" : "Open without the password";
            }
            toggle = Ui.Action("Open without the password", () =>
            {
                try
                {
                    if (ctx.Package.HasUnlockFile)
                    {
                        ctx.Package.DeleteUnlockFile();
                        Log.Info("Admin: unlock file removed: the password is asked at start");
                        Say("From the next start, this folder asks for the password. Copies made earlier still open without it: delete event.unlock from them too.");
                    }
                    else
                    {
                        ctx.Package.SaveUnlockFile();
                        Log.Info("Admin: unlock file written: no password at start");
                        Say("From the next start, this folder opens without the password, and so does any copy made from it now.");
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Say("Couldn't change it: " + ex.Message, true);
                }
                Show();
            }, false);
            Show();
            var col = new StackPanel();
            col.Children.Add(state);
            col.Children.Add(Ui.Row(10, toggle));
            return Box("Password at start", col);
        }

        private UIElement SettingsTab(StationConfig s)
        {
            var wasHost = s.IsHost;

            // This PC's role.
            var asStation = Named(new RadioButton { Content = "A contest station", GroupName = "role", IsChecked = !wasHost, FontSize = 15, Margin = new Thickness(0, 4, 24, 0) }, "This PC is a contest station");
            var asHost = Named(new RadioButton { Content = "The host: collects every station's results and shows the audience leaderboard", GroupName = "role", IsChecked = wasHost, FontSize = 15, Margin = new Thickness(0, 4, 0, 0) }, "This PC is the host");
            var id = Input("Station ID", s.StationIdIsAuto ? "" : s.StationIdSetting.Trim(), 220);

            // The host: its addresses, for the stations.
            var port = Input("Host port", s.Host.HttpPort.ToString(CultureInfo.InvariantCulture), 110);
            port.VerticalAlignment = VerticalAlignment.Center;
            // No fixed names: screen readers (and tests) read the addresses themselves.
            var addressList = new TextBlock { FontSize = 15, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas, Segoe UI") };
            var stationsUse = new TextBlock { FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
            void ShowAddresses()
            {
                var mine = HostDiscovery.LocalAddresses();
                var p = int.TryParse(port.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : s.Host.HttpPort;
                addressList.Text = mine.Count == 0
                    ? "No network connection found. Connect this PC to the venue's network, then press Refresh."
                    : string.Join("\n", mine.Select(a => a.Address + "   " + a.Adapter + (a.HasGateway ? "" : "  (no gateway)")));
                var shown = !string.IsNullOrWhiteSpace(s.Host.ListenAddress) ? s.Host.ListenAddress.Trim() : mine.Count > 0 ? mine[0].Address.ToString() : "";
                stationsUse.Text = shown.Length == 0 ? "" : "Stations connect to:  http://" + shown + ":" + p;
            }
            ShowAddresses();
            port.TextChanged += (o, e) => ShowAddresses();
            var hostCol = new StackPanel();
            hostCol.Children.Add(Labeled("This PC's network addresses", addressList));
            hostCol.Children.Add(stationsUse);
            hostCol.Children.Add(Ui.Body("While this host runs and is unlocked, stations find it with Search the network. Or type the address above into each station.", 8));
            // Browser pages (DESIGN.md 11.2), served by a host or by a station that keeps its results
            // here. The code is staff-only: never on the audience screen.
            UIElement? webLinks = null;
            if (ctx.ViewCode != null)
            {
                var web = HostDiscovery.LocalAddresses().FirstOrDefault()?.Address.ToString() ?? "this-pc";
                if (!string.IsNullOrWhiteSpace(s.Host.ListenAddress)) web = s.Host.ListenAddress.Trim();
                var baseUrl = "http://" + web + ":" + ctx.WebPort;
                webLinks = Labeled(wasHost ? "In a browser on the same network (phone, tablet, laptop)" : "This station's pages, in a browser on the same network (phone, tablet, laptop)",
                    new TextBlock { FontSize = 15, TextWrapping = TextWrapping.Wrap, Text =
                        "Live leaderboard, for anyone:  " + baseUrl + "/\n" +
                        "Staff status, read-only:  " + baseUrl + "/status   code  " + ctx.ViewCode + "\n" +
                        "The code is new each time the app starts. Changes to results stay here, in this panel." +
                        (wasHost ? "" : "\nA station serves these pages only while its results stay on this PC (local).") });
                if (wasHost) hostCol.Children.Add(webLinks);
            }
            hostCol.Children.Add(Ui.Row(10, port, Ui.Action("Refresh addresses", ShowAddresses, false)));
            ((StackPanel)hostCol.Children[hostCol.Children.Count - 1]).Children.Insert(0, new TextBlock { Text = "Port", FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            var hostBox = Box("This PC as the host", hostCol);

            // A station: how it reaches the others.
            var mode = Named(new ComboBox { Width = 240, HorizontalAlignment = HorizontalAlignment.Left, FontSize = 15 }, "Delivery");
            var modes = new[]
            {
                (DeliveryConfig.Server, "server: a host on the network"),
                (DeliveryConfig.SharedFolderMode, "sharedFolder: a folder every PC reaches"),
                (DeliveryConfig.Usb, "usb: a stick staff carry"),
                (DeliveryConfig.Local, "local: this PC only"),
            };
            foreach (var (value, text) in modes) mode.Items.Add(new ComboBoxItem { Content = text, Tag = value });
            mode.SelectedItem = mode.Items.Cast<ComboBoxItem>().FirstOrDefault(i => s.Delivery.Is((string)i.Tag)) ?? mode.Items[3];
            string Mode() => (string)((ComboBoxItem)mode.SelectedItem).Tag;
            var url = Input("Host address", s.Delivery.ServerUrl, 420);
            var found = Named(new ListBox { MinHeight = 90, MaxHeight = 200, FontSize = 15, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed }, "Hosts found");
            Button? search = null;
            void UseSelected()
            {
                if (!(found.SelectedItem is ListBoxItem item) || !(item.Tag is FoundHost h)) { Say("Choose a host from the list.", true); return; }
                if (!h.SameEvent)
                {
                    Say(h.EventId == ctx.Package.Config.EventId
                        ? "That host's event has the same ID but was prepared separately, so its results can't be read here. Copy the same event folder to every PC."
                        : "That host runs another event (" + h.EventName + "). Choose the host for " + ctx.Package.Config.Name + ".", true);
                    return;
                }
                url.Text = h.Url;
                mode.SelectedItem = mode.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == DeliveryConfig.Server);
                Say("This station will send to " + h.Url + " (" + h.PcName + "). Press Save settings.");
            }
            found.MouseDoubleClick += (o, e) => UseSelected();
            search = Ui.Action("Search the network", async () =>
            {
                search!.IsEnabled = false;
                found.Items.Clear();
                found.Visibility = Visibility.Collapsed;
                Say("Searching the network for hosts...");
                try
                {
                    var hosts = await HostDiscovery.SearchAsync(ctx.Package.NetworkKey, s.Host.DiscoveryPort > 0 ? s.Host.DiscoveryPort : HostDiscovery.DefaultPort, TimeSpan.FromSeconds(2.5), s.Delivery.SearchAddress);
                    foreach (var h in hosts)
                        found.Items.Add(new ListBoxItem
                        {
                            Tag = h,
                            Content = (h.SameEvent ? "✓ " : "✗ ") + h.EventName + "  ·  PC " + h.PcName + "  ·  " + h.Url + (h.SameEvent ? "" : "  ·  another event"),
                            Foreground = h.SameEvent ? Ui.Brush("TextBrush") : Ui.Brush("MutedBrush"),
                        });
                    if (hosts.Count == 0)
                    {
                        Say("No host answered. Check that the host is running and unlocked, on the same network, and that Windows let it on the network. Or type the address the host's settings show.", true);
                        return;
                    }
                    found.Visibility = Visibility.Visible;
                    var mine = hosts.Where(h => h.SameEvent).ToList();
                    found.SelectedIndex = 0;
                    if (mine.Count == 1) UseSelected();
                    else Say(mine.Count == 0 ? "Found " + hosts.Count + " host(s), none for this event." : "Found " + mine.Count + " hosts for this event: choose one, then Use this host.", mine.Count == 0);
                }
                finally
                {
                    search.IsEnabled = true;
                }
            });
            var check = Ui.Action("Test the address", async () =>
            {
                if (url.Text.Trim().Length == 0) { Say("Blank: this station finds the host by itself. Press Search the network to see which host it would find."); return; }
                if (!Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out _)) { Say("Type the host's address, like http://192.168.1.50:8765, or leave it blank.", true); return; }
                Say("Asking " + url.Text.Trim() + "...");
                try
                {
                    using (var client = new ServerClient(url.Text.Trim(), ctx.Package.NetworkKey, id.Text.Trim()))
                    {
                        var eventId = await client.HealthEventIdAsync();
                        if (eventId == ctx.Package.Config.EventId) Say("The host answered and runs this event.");
                        else Say("That host runs event '" + eventId + "', not '" + ctx.Package.Config.EventId + "'.", true);
                    }
                }
                catch (Exception ex) // unreachable, refused, timed out, not an SMC host: all mean "no"
                {
                    Log.Warn("Admin: testing host " + url.Text.Trim() + ": " + ex.Message);
                    Say("No answer from " + url.Text.Trim() + ": is the host running, and on the same network?", true);
                }
            }, false);
            var stationCol = new StackPanel();
            stationCol.Children.Add(Labeled("Results travel by", mode));
            stationCol.Children.Add(Labeled("Host address, for server: leave blank and this station finds the host by itself", url));
            stationCol.Children.Add(Ui.Row(8, search, check, Ui.Action("Use this host", UseSelected, false)));
            stationCol.Children.Add(found);
            if (!wasHost)
            {
                stationCol.Children.Add(Ui.Body("To move this station to another exam or another host: the host sends its active exam to a PC that gives its join code.", 12));
                stationCol.Children.Add(Ui.Row(6, Ui.Action("Join another event...", () =>
                {
                    ctx.JoinRequested = true;
                    Close();
                }, false)));
            }
            var stationBox = Box("How this station reaches the host", stationCol);

            // Both roles.
            var share = Input("Shared folder", s.Delivery.SharedFolder, 420);
            var width = Input("Drawing panel width (%)", s.DrawingWidthPct.ToString(CultureInfo.InvariantCulture), 90);

            void ApplyRole()
            {
                var host = asHost.IsChecked == true;
                hostBox.IsEnabled = host;
                stationBox.IsEnabled = !host;
                width.IsEnabled = !host;
            }
            asHost.Checked += (o, e) => ApplyRole();
            asStation.Checked += (o, e) => ApplyRole();
            ApplyRole();

            var col = new StackPanel { Margin = new Thickness(16) };
            col.Children.Add(new TextBlock { Text = "This PC is", FontSize = 14, FontWeight = FontWeights.SemiBold });
            col.Children.Add(new WrapPanel { Children = { asStation, asHost } });
            col.Children.Add(Labeled("Its ID: leave blank to use this PC's name (" + StationConfig.ThisPc + "), so a copied folder works on any PC. Type one only if two PCs share a name.", id));
            col.Children.Add(hostBox);
            col.Children.Add(stationBox);
            if (!wasHost && webLinks != null) col.Children.Add(webLinks);
            if (ctx.Package.IsSealed) col.Children.Add(PasswordAtStartBox());
            col.Children.Add(Labeled("Shared folder (optional): stations set to sharedFolder deliver here, and a host takes results in from it", share));
            col.Children.Add(Labeled("Drawing panel width (%), on a station", width));
            col.Children.Add(Ui.Row(14, Ui.Action("Save settings", () =>
            {
                var host = asHost.IsChecked == true;
                var newId = id.Text.Trim();
                if (!int.TryParse(width.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pct) || pct < 25 || pct > 60) { Say("The drawing panel width must be 25 to 60.", true); return; }
                if (!int.TryParse(port.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var httpPort) || httpPort < 1024 || httpPort > 65535) { Say("The host port must be 1024 to 65535.", true); return; }
                if (!host && Mode() == DeliveryConfig.Server && url.Text.Trim().Length > 0 &&
                    !(Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
                {
                    Say("That isn't an address like http://192.168.1.50:8765. Leave it blank to find the host automatically.", true);
                    return;
                }
                if (!host && Mode() == DeliveryConfig.SharedFolderMode && share.Text.Trim().Length == 0) { Say("Give the shared folder.", true); return; }

                var oldId = s.StationId;
                s.SetStationId(newId);
                var hostChanged = host != wasHost || (host && (httpPort != s.Host.HttpPort || share.Text.Trim() != s.Delivery.SharedFolder || s.StationId != oldId));
                s.Role = host ? StationConfig.HostRole : StationConfig.StationRole;
                s.Host.HttpPort = httpPort;
                if (!host)
                {
                    s.Delivery.Mode = Mode();
                    s.Delivery.ServerUrl = url.Text.Trim();
                    s.DrawingWidthPct = pct;
                }
                s.Delivery.SharedFolder = share.Text.Trim();
                s.Save(ctx.AppFolder);
                Log.Info("Admin: settings saved (" + s.Role + " " + s.StationId + (s.StationIdIsAuto ? " (this PC's name)" : "") + (host ? ", port " + httpPort : ", " + s.Delivery.Mode + " " + (s.Delivery.FindsHost ? "(finds the host)" : s.Delivery.ServerUrl)) + ")");
                if (hostChanged)
                {
                    ctx.RestartRequested = true;
                    Say(host != wasHost
                        ? "Saved. When this panel closes the app restarts as " + (host ? "the host" : "a contest station") + "; unlock it again with the event password."
                        : "Saved. When this panel closes the host restarts with them; unlock it again with the event password.");
                }
                else
                {
                    ctx.SettingsChanged = true;
                    Say("Settings saved; they apply when this panel closes.");
                }
            })));
            return new ScrollViewer { Content = col, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        // ---------------------------------------------------------------- Stations and exams (host; DESIGN.md 11.3-11.5)

        private UIElement StationsTab(StationConfig s)
        {
            var col = new StackPanel { Margin = new Thickness(16) };

            // The join code: for a PC that has only the exe.
            if (ctx.JoinCode != null)
            {
                var code = new TextBlock { Text = ctx.JoinCode(), FontSize = 30, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Consolas, Segoe UI"), Margin = new Thickness(0, 4, 0, 4) }; // no fixed name: screen readers (and tests) read the code itself
                var join = new StackPanel();
                join.Children.Add(Ui.Body("A PC that has only the app (no event folder) starts it, picks this host and types this code and the event password. It is then sent the active exam and runs as a station. The code is also shown under the leaderboard; the password keeps the exam safe."));
                join.Children.Add(code);
                join.Children.Add(Ui.Row(6, Ui.Action("Make a new code", () =>
                {
                    code.Text = ctx.NewJoinCode!();
                    Say("New join code made. The old one no longer works; PCs that already joined are not affected.");
                }, false)));
                col.Children.Add(Box("Join code", join));
                ((GroupBox)col.Children[0]).Margin = new Thickness(0);
            }

            // Heartbeats: what every station is doing now.
            var list = Named(new ListBox { MinHeight = 80, MaxHeight = 220, FontSize = 15 }, "Stations");
            void ShowStations()
            {
                list.Items.Clear();
                var now = DateTime.UtcNow;
                var mine = ctx.Package.Config.EventId;
                foreach (var b in ctx.Host!.Stations)
                {
                    var fresh = b.IsFresh(now);
                    var age = (int)(now - b.SeenUtc).TotalSeconds;
                    list.Items.Add(new ListBoxItem
                    {
                        Content = (fresh ? "● " : "○ ") + b.StationId + "  ·  " + (fresh ? b.Describe() : "NO HEARTBEAT for " + (age < 120 ? age + " s" : age / 60 + " min") + " (was: " + b.Describe() + ")") +
                                  (b.AppVersion.Length > 0 && b.AppVersion != AppInfo.Version ? "  ·  app " + b.AppVersion + " (this host: " + AppInfo.Version + ")" : "") + "  ·  " + b.Address,
                        Foreground = fresh ? Ui.Brush("TextBrush") : Ui.Brush("DangerBrush"),
                    });
                }
                if (list.Items.Count == 0)
                    list.Items.Add(new ListBoxItem { Content = "No station has sent a heartbeat yet. Stations on version 0.5.0 or later send one every 10 seconds.", Foreground = Ui.Brush("MutedBrush"), IsEnabled = false });
            }
            ShowStations();
            var refresh = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            refresh.Tick += (o, e) => ShowStations();
            refresh.Start();
            Closed += (o, e) => refresh.Stop();
            col.Children.Add(Box("Stations now", list));

            // The exams in this host's events folder, and which one runs.
            var exams = Named(new ListBox { MinHeight = 70, MaxHeight = 200, FontSize = 15 }, "Exams");
            void ShowExams()
            {
                exams.Items.Clear();
                foreach (var e in ExamCatalog.List(ctx.AppFolder, s.Event))
                    exams.Items.Add(new ListBoxItem { Content = e.Describe(), Tag = e, FontWeight = e.IsActive ? FontWeights.SemiBold : FontWeights.Normal });
            }
            ShowExams();
            string? warnedFor = null; // the exam staff were warned about: pressing again switches anyway
            var examCol = new StackPanel();
            examCol.Children.Add(Ui.Body("Every exam folder under events\\ beside the app. One is active: stations get it when they join, and its results and leaderboard are kept apart from the others'. Prepare or copy more exams into events\\ ahead of time."));
            exams.Margin = new Thickness(0, 8, 0, 0);
            examCol.Children.Add(exams);
            examCol.Children.Add(Ui.Row(10,
                Ui.Action("Make this the active exam", () =>
                {
                    if (!(exams.SelectedItem is ListBoxItem item) || !(item.Tag is ExamEntry exam)) { Say("Choose an exam from the list.", true); return; }
                    if (exam.IsActive) { Say(exam.Name + " is already the active exam."); return; }
                    var now = DateTime.UtcNow;
                    var busy = ctx.Host!.MidAttempt(now);
                    if (busy.Count > 0)
                    {
                        Say("Not now: " + string.Join(", ", busy.Select(b => b.StationId + " (" + b.Describe() + ")")) + ". Switch when nobody is in the middle of an attempt.", true);
                        return;
                    }
                    // Out of touch in the middle of an attempt, or holding results this host hasn't received:
                    // those results belong to the exam that runs now and have nowhere to go after the switch.
                    var atRisk = ctx.Host.Stations.Where(b => (b.MidAttempt && !b.IsFresh(now)) || b.Waiting > 0).ToList();
                    if (atRisk.Count > 0 && warnedFor != exam.Folder)
                    {
                        warnedFor = exam.Folder;
                        Log.Warn("Admin: switching exam would leave results behind at " + string.Join(", ", atRisk.Select(b => b.StationId)));
                        Say("Check first: " + string.Join(", ", atRisk.Select(b => b.StationId + " (" + (b.IsFresh(now) ? "" : "no heartbeat; was ") + b.Describe() + ")")) +
                            ". Results they still hold are for the exam that runs now and won't arrive after the switch. Get them in first, or press the button again to switch anyway.", true);
                        return;
                    }
                    s.Event = exam.Folder;
                    s.Save(ctx.AppFolder);
                    ctx.RestartRequested = true;
                    Log.Info("Admin: active exam set to " + exam.EventId + " (" + exam.Folder + ")");
                    Say("Saved. When this panel closes the host restarts with " + exam.Name + (exam.OpensWithoutPassword ? "" : " and asks for that exam's password") +
                        ". Stations then show that the host changed exam; staff join them to it with the join code.");
                    ShowExams();
                }, false),
                Ui.Action("Refresh", ShowExams, false)));
            col.Children.Add(Box("Exams", examCol));
            return new ScrollViewer { Content = col, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        // ---------------------------------------------------------------- Reservations (host)

        private UIElement ReservationsTab()
        {
            Named(reservations, "Reservations");
            var col = new StackPanel { Margin = new Thickness(16) };
            col.Children.Add(Ui.Body("People registered with no result yet: competing now, or their station stopped before Start. Release one only if nobody is competing under it: that person can then register again."));
            reservations.Margin = new Thickness(0, 10, 0, 0);
            col.Children.Add(reservations);
            col.Children.Add(Ui.Row(10,
                Ui.Action("Release", () =>
                {
                    if (!(reservations.SelectedItem is ListBoxItem item)) { Say("Choose a reservation.", true); return; }
                    ctx.Host!.Release((string)item.Tag);
                    Log.Info("Admin: reservation " + item.Tag + " released");
                    Say("Released.");
                    RefreshReservations();
                }, false),
                Ui.Action("Refresh", RefreshReservations, false)));
            RefreshReservations();
            return col;
        }

        private void RefreshReservations()
        {
            reservations.Items.Clear();
            foreach (var r in ctx.Host!.OpenReservations())
                reservations.Items.Add(new ListBoxItem { Content = r.Name + "  ·  " + r.Company + "  ·  station " + r.StationId + "  ·  " + r.ReservedUtc.ToLocalTime().ToString("t", CultureInfo.CurrentCulture), Tag = r.AttemptId, FontSize = 15 });
        }
    }
}
