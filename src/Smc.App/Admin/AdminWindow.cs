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

        /// <summary>At a station: its settings can be edited.</summary>
        public StationConfig? Station { get; set; }

        public string AppFolder { get; set; } = "";

        // What staff asked for, acted on when the panel closes.
        public bool SettingsChanged { get; set; }
        public bool SyncUsbRequested { get; set; }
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
            if (ctx.Station != null) tabs.Items.Add(new TabItem { Header = "Station settings", Content = SettingsTab(ctx.Station) });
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

        // ---------------------------------------------------------------- Station settings

        private UIElement SettingsTab(StationConfig s)
        {
            var id = Named(new TextBox { Text = s.StationId, FontSize = 15, Padding = new Thickness(6, 4, 6, 4) }, "Station ID");
            var mode = Named(new ComboBox { Width = 220, HorizontalAlignment = HorizontalAlignment.Left, FontSize = 15 }, "Delivery");
            foreach (var m in new[] { DeliveryConfig.Local, DeliveryConfig.Server, DeliveryConfig.SharedFolderMode, DeliveryConfig.Usb }) mode.Items.Add(m);
            mode.SelectedItem = mode.Items.Cast<string>().FirstOrDefault(m => s.Delivery.Is(m)) ?? DeliveryConfig.Local;
            var url = Named(new TextBox { Text = s.Delivery.ServerUrl, FontSize = 15, Padding = new Thickness(6, 4, 6, 4) }, "Host address");
            var share = Named(new TextBox { Text = s.Delivery.SharedFolder, FontSize = 15, Padding = new Thickness(6, 4, 6, 4) }, "Shared folder");
            var width = Named(new TextBox { Text = s.DrawingWidthPct.ToString(CultureInfo.InvariantCulture), FontSize = 15, Width = 90, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(6, 4, 6, 4) }, "Drawing panel width (%)");
            var col = new StackPanel { Margin = new Thickness(16) };
            col.Children.Add(Labeled("Station ID (each station its own: S1, S2...)", id));
            col.Children.Add(Labeled("Delivery: local, server (a host), sharedFolder or usb", mode));
            col.Children.Add(Labeled("Host address, for server: http://192.168.1.50:8765", url));
            col.Children.Add(Labeled("Shared folder, for sharedFolder", share));
            col.Children.Add(Labeled("Drawing panel width (%)", width));
            col.Children.Add(Ui.Row(14, Ui.Action("Save settings", () =>
            {
                if (id.Text.Trim().Length == 0) { Say("Give the station an ID.", true); return; }
                if (!int.TryParse(width.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pct) || pct < 25 || pct > 60) { Say("The drawing panel width must be 25 to 60.", true); return; }
                s.StationId = id.Text.Trim();
                s.Delivery.Mode = (string)mode.SelectedItem;
                s.Delivery.ServerUrl = url.Text.Trim();
                s.Delivery.SharedFolder = share.Text.Trim();
                s.DrawingWidthPct = pct;
                s.Save(ctx.AppFolder);
                ctx.SettingsChanged = true;
                Log.Info("Admin: station settings saved (" + s.StationId + ", " + s.Delivery.Mode + ")");
                Say("Settings saved; they apply when this panel closes.");
            })));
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
