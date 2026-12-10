using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Smc.Core;
using Smc.Core.Delivery;
using Smc.Core.Events;

namespace Smc.App.Station
{
    // Joining a host (DESIGN.md 11.3, agreed 2026-11-12): a PC with only the app and no event
    // shows the Join screen. Staff pick the host and type its join code; the host sends the
    // active exam, this PC keeps it under events\ and runs as a station that finds the host by
    // itself. Later starts go straight to the contest. And the heartbeat (11.4): every 10 s a
    // station tells its host what it is doing.
    internal sealed partial class StationController
    {
        private static readonly TimeSpan BeatEvery = TimeSpan.FromSeconds(10);
        private readonly DispatcherTimer beatTimer = new DispatcherTimer { Interval = BeatEvery };
        private bool beatWired;
        private bool beating;
        private string hostVersionNote = "";
        private FoundHost? otherExamHost;   // a host answered, but for another exam than this station's
        private bool otherExamHostIsOurs;   // ... and it is the PC this station's own host was on

        // ---------------------------------------------------------------- heartbeat

        private void SetUpHeartbeat()
        {
            if (!beatWired)
            {
                beatTimer.Tick += (o, e) => _ = SendBeatAsync();
                beatWired = true;
            }
            hostVersionNote = "";
            if (hostClient == null) { beatTimer.Stop(); return; }
            beatTimer.Start();
            _ = SendBeatAsync();
        }

        private StationBeat CurrentBeat()
        {
            var a = attempt;
            var state = a == null ? (pending != null ? StationBeat.Registering : StationBeat.Idle)
                : inBrainstorm ? StationBeat.Brainstorm
                : submitting ? StationBeat.Grading
                : clock.IsRunning ? StationBeat.Modeling
                : StationBeat.Paused;
            return new StationBeat
            {
                StationId = station.StationId,
                Pc = StationConfig.ThisPc,
                State = state,
                Entrant = a?.Entrant.Name ?? "",
                Part = a == null ? 0 : stageIndex + 1,
                Parts = package?.Config.Stages.Count ?? 0,
                ClockMs = a == null ? 0 : (long)clock.Elapsed.TotalMilliseconds,
                Waiting = delivery?.Pending ?? 0,
                AppVersion = AppInfo.Version,
            };
        }

        private async Task SendBeatAsync()
        {
            var client = hostClient;
            if (beating || client == null) return;
            beating = true;
            try
            {
                var answer = await client.BeatAsync(CurrentBeat());
                if (answer == null || !ReferenceEquals(client, hostClient)) return;
                var note = answer.AppVersion.Length > 0 && answer.AppVersion != AppInfo.Version
                    ? "The host runs app version " + answer.AppVersion + ", this station " + AppInfo.Version + ": use the same version on every PC"
                    : "";
                if (note == hostVersionNote) return;
                hostVersionNote = note;
                if (note.Length > 0) Log.Warn(note);
                RefreshStaffStatus();
            }
            finally
            {
                beating = false;
            }
        }

        // ---------------------------------------------------------------- first start: what is this PC?

        /// <summary>
        /// A PC with no event chosen yet: one screen with the three ways to run, so nobody has to
        /// start as a station first to become the host (asked for on 2026-11-12).
        /// </summary>
        private void ShowSetup()
        {
            idleReturn.Stop();
            window.Title = "Speed Modeling Contest · set up this PC";
            var exams = ExamCatalog.List(AppFolder, null);
            var have = exams.Count == 0
                ? "No exam is on this PC yet (nothing under events\\)."
                : exams.Count == 1 ? "Exam on this PC: " + exams[0].Name + "." : exams.Count + " exams are on this PC.";
            var col = Ui.Column(
                Ui.Title("Set up this PC", 30),
                Ui.Subtitle("Staff: choose what this PC does. You can change it later in the admin panel (Ctrl+Shift+A)."));

            void Choice(string button, string text, Action onClick, bool enabled = true)
            {
                var b = Ui.Action(button, onClick);
                b.IsEnabled = enabled;
                b.MinWidth = 250;
                var t = Ui.Body(text);
                t.Margin = new Thickness(18, 0, 0, 0);
                t.VerticalAlignment = VerticalAlignment.Center;
                t.MaxWidth = 440;
                col.Children.Add(Ui.Row(22, b, t));
            }

            Choice("Join a contest", "A host is already running on another PC. This PC gets the exam from it and becomes a contest station. You need the host's join code and the event password.", ShowJoin);
            Choice("Host a contest", "This PC collects every station's results and shows the audience leaderboard. It needs no SolidWorks. " + have, () => PickExam(true), exams.Count > 0);
            Choice("Run on this PC only", "One contest station by itself, with its own leaderboard and no host. " + have, () => PickExam(false), exams.Count > 0);
            col.Children.Add(Ui.Row(28, Ui.Action("Prepare an exam on this PC", () => { OpenPrepare(); var c = StationConfig.Load(AppFolder); if (c == null || string.IsNullOrWhiteSpace(c.Event)) ShowSetup(); }, false), Ui.Action("Look again", ShowSetup, false), Ui.Action("Quit", () => window.Close(), false)));
            if (exams.Count == 0)
                col.Children.Add(Ui.Body("To host or run alone, first put a prepared exam folder under events\\ beside the app (or prepare one here), then press Look again.", 14));
            window.Show(Ui.Page(col, 780));
        }

        private void PickExam(bool asHost)
        {
            var exams = ExamCatalog.List(AppFolder, null);
            if (exams.Count == 0) { ShowSetup(); return; }
            void Use(ExamEntry exam)
            {
                var s = StationConfig.Load(AppFolder) ?? new StationConfig();
                s.Role = asHost ? StationConfig.HostRole : StationConfig.StationRole;
                s.Event = exam.Folder;
                if (!asHost) s.Delivery.Mode = DeliveryConfig.Local;
                s.Save(AppFolder);
                Log.Info("Set up as " + (asHost ? "the host" : "a station on its own") + " for " + exam.EventId + " (" + exam.Folder + ")");
                if (!asHost) { _ = StartAsync(); return; }
                Program.RestartWhenClosed = true; // the host is another start-up path
                shuttingDown = true;
                window.Close();
            }
            if (exams.Count == 1) { Use(exams[0]); return; }
            var col = Ui.Column(Ui.Title(asHost ? "Which exam does this host run?" : "Which exam does this PC run?", 30),
                Ui.Subtitle(asHost ? "You can switch to another one later: admin panel, Stations and exams." : "Everyone at this PC takes this exam."));
            var list = new ListBox { MinHeight = 90, MaxHeight = 260, FontSize = 17, Margin = new Thickness(0, 14, 0, 0) };
            AutomationProperties.SetName(list, "Exams");
            foreach (var e in exams) list.Items.Add(new ListBoxItem { Content = e.Describe(), Tag = e });
            list.SelectedIndex = 0;
            col.Children.Add(list);
            col.Children.Add(Ui.Row(20, Ui.Action("Use this exam", () => { if ((list.SelectedItem as ListBoxItem)?.Tag is ExamEntry e) Use(e); }), Ui.Action("Back", ShowSetup, false)));
            window.Show(Ui.Page(col, 780));
        }

        // ---------------------------------------------------------------- the Join screen

        private DispatcherTimer? joinSearch;

        /// <summary>For a PC with no event yet, and for "Join another event" in the admin panel.</summary>
        private void ShowJoin()
        {
            idleReturn.Stop();
            var running = package != null; // joining another event from a running station
            var col = Ui.Column(
                Ui.Title("Join a contest", 30),
                Ui.Subtitle("Staff: pick the host, then type its join code and the event password."),
                Ui.Body("The host sends this PC the exam, and it becomes a contest station. The join code is on the host's screen, under its leaderboard. The event password is asked for this once, not at later starts.", 12));

            col.Children.Add(new TextBlock { Text = "Hosts on this network", Style = Ui.Style("FieldLabel") });
            var hosts = new ListBox { MinHeight = 84, MaxHeight = 190, FontSize = 17 };
            AutomationProperties.SetName(hosts, "Hosts found");
            col.Children.Add(hosts);
            var searchNote = new TextBlock { FontSize = 14, Foreground = Ui.Brush("MutedBrush"), Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
            col.Children.Add(searchNote);

            var address = Ui.Field(col, "Host address (only if the host isn't in the list)", "Like http://192.168.1.50:8765: the host shows it under its leaderboard.");
            var code = Ui.Field(col, "Join code");
            code.FontSize = 22;
            code.MaxLength = 16;
            code.CharacterCasing = CharacterCasing.Upper;
            col.Children.Add(new TextBlock { Text = "Event password", Style = Ui.Style("FieldLabel") });
            var password = new PasswordBox { FontSize = 20, Padding = new Thickness(8, 6, 8, 6), BorderBrush = Ui.Brush("LineBrush") };
            AutomationProperties.SetName(password, "Event password");
            col.Children.Add(password);
            var status = new TextBlock { FontSize = 17, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
            col.Children.Add(status);

            var searching = false;
            var busy = false;
            var warnedWaiting = false;
            UIElement? page = null;
            var port = station.Host.DiscoveryPort > 0 ? station.Host.DiscoveryPort : HostDiscovery.DefaultPort;
            var searches = 0;

            async Task SearchAsync()
            {
                if (searching || busy) return;
                searching = true;
                try
                {
                    if (hosts.Items.Count == 0) searchNote.Text = "Looking for hosts...";
                    // No event yet, so no key to check a host's proof with: the join code proves the host instead.
                    var found = await HostDiscovery.SearchAsync(new byte[32], port, TimeSpan.FromSeconds(2.5), station.Delivery.SearchAddress, quiet: searches++ > 0);
                    var chosen = (hosts.SelectedItem as ListBoxItem)?.Tag as FoundHost;
                    hosts.Items.Clear();
                    foreach (var h in found)
                    {
                        var item = new ListBoxItem { Tag = h, Content = h.EventName + "  ·  host PC " + h.PcName + "  ·  " + h.Url + (h.AppVersion.Length > 0 && h.AppVersion != AppInfo.Version ? "  ·  app " + h.AppVersion : "") };
                        hosts.Items.Add(item);
                        if (chosen != null && chosen.Url == h.Url) hosts.SelectedItem = item;
                    }
                    if (hosts.SelectedItem == null && hosts.Items.Count == 1) hosts.SelectedIndex = 0;
                    searchNote.Text = found.Count == 0
                        ? "No host found yet. Is the host running, and is this PC on the same network? Still looking; or type the host's address below."
                        : found.Count == 1 ? "Found the host." : "Found " + found.Count + " hosts: choose one.";
                }
                finally
                {
                    searching = false;
                }
            }

            void Stop()
            {
                joinSearch?.Stop();
                joinSearch = null;
            }

            Button? go = null;
            async void Submit()
            {
                if (busy) return;
                var typed = address.Text.Trim();
                string url;
                if (typed.Length > 0)
                {
                    if (!typed.Contains("://")) typed = "http://" + typed;
                    if (!Uri.TryCreate(typed, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https")) { Problem("That isn't an address like http://192.168.1.50:8765."); return; }
                    url = typed;
                }
                else if ((hosts.SelectedItem as ListBoxItem)?.Tag is FoundHost h) url = h.Url;
                else { Problem(hosts.Items.Count == 0 ? "No host found yet. Wait for it to appear in the list, or type its address." : "Choose the host in the list."); return; }
                if (JoinProtocol.Normalize(code.Text).Length < 8) { Problem("Type the host's join code: 8 letters and digits."); code.Focus(); return; }
                // Results the host hasn't received belong to the exam this station runs now: they stay behind when it moves.
                var waiting = running ? delivery?.Pending ?? 0 : 0;
                if (waiting > 0 && !warnedWaiting)
                {
                    warnedWaiting = true;
                    Log.Warn("Join another event: " + waiting + " result(s) of this station's exam haven't reached the host yet");
                    Problem("This station still holds " + waiting + (waiting == 1 ? " result" : " results") + " its host hasn't received. " + (waiting == 1 ? "It belongs" : "They belong") +
                            " to the exam it runs now and won't be sent after it joins another. Get " + (waiting == 1 ? "it" : "them") +
                            " to the host first (Cancel, then wait for the host or use Ctrl+Shift+U with the USB stick). To join anyway, press Join again.");
                    return;
                }

                busy = true;
                go!.IsEnabled = false;
                status.Foreground = Ui.Brush("MutedBrush");
                status.Text = "Joining " + url + " and fetching the exam...";
                try
                {
                    var typedCode = code.Text;
                    var typedPassword = password.Password;
                    var events = Path.Combine(AppFolder, ExamCatalog.EventsFolder);
                    var joined = await Task.Run(() => JoinClient.JoinHostAsync(url, typedCode, typedPassword, events));
                    if (!ReferenceEquals(window.Current, page))
                    {
                        // Staff left this screen (Back, Cancel, a staff key) while the exam was on its way: this PC stays as it was.
                        Log.Warn("Joined " + url + " after the Join screen was left: exam " + joined.EventId + " is in " + joined.EventFolder + ", but this PC wasn't changed to it");
                        Problem("Joining was interrupted, so this PC wasn't changed. Press Join to try again.");
                        return;
                    }
                    var s = StationConfig.Load(AppFolder) ?? new StationConfig();
                    s.Role = StationConfig.StationRole;
                    s.Event = ExamCatalog.EventsFolder + "\\" + joined.EventId;
                    s.Delivery.Mode = DeliveryConfig.Server;
                    s.Delivery.ServerUrl = address.Text.Trim().Length > 0 ? url : ""; // blank: it finds the host by itself, also after the host moves
                    s.Save(AppFolder);
                    Log.Info("Joined " + url + ": exam " + joined.EventId + " (" + joined.EventName + ") is in " + joined.EventFolder + "; this PC is station " + s.StationId +
                             (joined.HostAppVersion != AppInfo.Version ? "; the host runs app " + joined.HostAppVersion + ", this PC " + AppInfo.Version : ""));
                    Stop();
                    if (running)
                    {
                        // A clean start with the new exam: SolidWorks' keys, the store and delivery all change.
                        Program.RestartWhenClosed = true;
                        shuttingDown = true;
                        window.Close();
                        return;
                    }
                    _ = StartAsync();
                }
                catch (JoinException ex)
                {
                    Log.Warn("Joining " + url + " failed: " + ex.Message);
                    Problem(ex.Message);
                    if (ex.WrongCode) { if (password.Password.Length == 0) password.Focus(); else { code.SelectAll(); code.Focus(); } }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException || ex is Smc.Core.Sealing.SealException)
                {
                    Log.Error("Joining " + url + " failed", ex);
                    Problem("The exam arrived but couldn't be kept on this PC: " + ex.Message);
                }
                finally
                {
                    busy = false;
                    if (go != null) go.IsEnabled = true;
                }
            }

            void Problem(string text)
            {
                status.Foreground = Ui.Brush("DangerBrush");
                status.Text = text;
            }

            go = Ui.Action("Join", Submit);
            var buttons = Ui.Row(20, go, Ui.Action("Search again", () => _ = SearchAsync(), false));
            if (running) buttons.Children.Add(Ui.Action("Cancel", () => { Stop(); ShowIdle(); }, false));
            else
            {
                buttons.Children.Add(Ui.Action("Back", () => { Stop(); ShowSetup(); }, false));
            }
            col.Children.Add(buttons);
            code.KeyDown += (o, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; if (password.Password.Length == 0) password.Focus(); else Submit(); }
            };
            password.KeyDown += (o, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; Submit(); }
            };
            col.Loaded += (o, e) => code.Focus();

            Stop();
            joinSearch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            joinSearch.Tick += (o, e) => _ = SearchAsync();
            joinSearch.Start();
            window.Title = running ? window.Title : "Speed Modeling Contest · join a contest";
            page = Ui.Page(col, 760);
            window.Show(page);
            _ = SearchAsync();
        }
    }
}
