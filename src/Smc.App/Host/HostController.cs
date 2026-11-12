using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Smc.App.Station;
using Smc.Core;
using Smc.Core.Attempts;
using Smc.Core.Delivery;
using Smc.Core.Events;
using Smc.Core.Ranking;
using Smc.Core.Timing;

namespace Smc.App.Host
{
    /// <summary>
    /// The host (DESIGN.md 10-12): takes in results from the stations (HTTP, a shared folder's
    /// inbox, USB sticks) and shows the combined leaderboard on the audience screen. It needs no
    /// SolidWorks. It runs in the station's window shell, so unlock, the staff password and the
    /// staff keys work the same way: Ctrl+Shift+U imports a USB stick, Ctrl+Shift+Q quits.
    /// </summary>
    internal sealed class HostController
    {
        private static readonly string AppFolder = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly TimeSpan BannerTime = TimeSpan.FromSeconds(10);

        private readonly StationWindow window;
        private readonly DispatcherTimer inboxPoll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        private readonly DispatcherTimer statusTick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        private readonly DispatcherTimer scrollTick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        private readonly DispatcherTimer bannerTimer = new DispatcherTimer();
        private StationConfig station = new StationConfig();
        private EventPackage? package;
        private HostStore? store;
        private HostServer? server;
        private HostApi? api;
        private bool askKeepJoinCode;
        private UIElement? joinPrompt;
        private HostBeacon? beacon;               // answers stations' "Search the network"
        private WebPortal? portal;                // the browser pages: live board and staff status
        private Inbox? inbox;
        private bool polling;
        private bool shuttingDown;
        private string serverProblem = "";
        private string searchProblem = "";
        private DateTime? lastResultUtc;

        private UIElement? boardScreen;
        private ScrollViewer? scroller;
        private Border? banner;
        private TextBlock? bannerText;
        private TextBlock? statusText;
        private string? highlight;
        private DateTime scrollPauseUntil;

        public HostController(StationWindow window)
        {
            this.window = window;
            window.StaffKey += OnStaffKey;
            window.CanClose = CanClose;
            window.Closed += (s, e) => Shutdown();
            inboxPoll.Tick += (s, e) => _ = PollInboxAsync();
            statusTick.Tick += (s, e) => UpdateStatus();
            scrollTick.Tick += (s, e) => AutoScroll();
            bannerTimer.Tick += (s, e) => HideBanner();
        }

        private EventConfig Event => package?.Config ?? throw new InvalidOperationException("No event loaded.");
        private bool IsFrozen => store != null && Smc.Core.Admin.AdminState.Load(store.Store.Root).Frozen;

        public async Task StartAsync()
        {
            window.Show(Screens.Message("Starting the host", "Loading the event..."));
            try
            {
                station = StationConfig.Load(AppFolder)
                    ?? throw new InvalidDataException("No " + StationConfig.FileName + " beside the app: the host needs one naming the event.");
                if (package == null) package = EventPackage.Load(station.EventFolder(AppFolder));
                window.Title = "Speed Modeling Contest host · " + Event.Name;
                // An event with its unlock file opens without the password; staff actions still ask for it.
                if (!package.IsUnlocked && package.HasUnlockFile)
                {
                    var p = package;
                    if (await Task.Run(() => p.UnlockWithFile())) Log.Info("Event opened with its unlock file: no password at start");
                }
                if (!package.IsUnlocked)
                {
                    ShowUnlock();
                    return;
                }
                await Task.Run(() => Run());
            }
            catch (Exception ex)
            {
                Log.Error("Host startup failed", ex);
                window.Show(Screens.Message("The host isn't ready", ex.Message,
                    ("Try again", () => _ = StartAsync(), true), ("Quit", () => window.Close(), false)));
                return;
            }
            ShowBoard();
            statusTick.Start();
            scrollTick.Start();
            if (inbox != null) inboxPoll.Start();
            if (askKeepJoinCode) AskKeepJoinCode();
        }

        private void ShowUnlock()
        {
            window.Show(Screens.Unlock(Event.Name,
                "Results from the stations are sealed with the event password. The host opens them once it is unlocked.",
                async typed =>
                {
                    var p = package!;
                    try
                    {
                        if (!await Task.Run(() => p.Unlock(typed))) return "That isn't this event's password.";
                    }
                    catch (Exception ex) when (ex is Smc.Core.Sealing.SealException || ex is IOException || ex is InvalidDataException || ex is Newtonsoft.Json.JsonException)
                    {
                        Log.Error("Unlocking the event failed", ex);
                        return ex.Message;
                    }
                    Log.Info("Host: event unlocked");
                    _ = StartAsync();
                    return null;
                },
                () => window.Close()));
        }

        // Off the UI thread: opening the store reads every result so far.
        private void Run()
        {
            var p = package!;
            store = new HostStore(new AttemptStore(Path.Combine(AppFolder, "data", p.Config.EventId)), p);
            api = new HostApi(p, store);
            portal = api.Portal;
            SetUpJoin(p);
            api.Ingested += o => window.Dispatcher.BeginInvoke(new Action(() => OnIngested(o)));
            var port = station.Host.HttpPort;
            try
            {
                server = new HostServer(port, api.Handle, station.Host.ListenAddress);
                server.Start();
                Log.Info("Host for " + p.Config.EventId + " listening on port " + server.Port + " (" + string.Join(", ", Addresses()) + ")");
            }
            catch (SocketException ex)
            {
                server = null;
                serverProblem = "Port " + port + " is taken (" + ex.Message + "): is another host running? Stations can't reach this one.";
                Log.Error(serverProblem);
            }
            if (server != null && station.Host.DiscoveryPort > 0)
            {
                try
                {
                    beacon = new HostBeacon(station.Host.DiscoveryPort, station.Host.ListenAddress, p.NetworkKey, p.Config.EventId, p.Config.Name, server.Port);
                    beacon.Start();
                    Log.Info("Host answers stations' searches on UDP port " + beacon.Port);
                }
                catch (SocketException ex)
                {
                    beacon = null;
                    searchProblem = "Search the network won't find this host (UDP port " + station.Host.DiscoveryPort + ": " + ex.Message + "); stations can still type its address.";
                    Log.Warn(searchProblem);
                }
            }
            var share = station.Delivery.SharedFolder;
            if (!string.IsNullOrWhiteSpace(share))
            {
                inbox = new Inbox(Path.Combine(DeliveryPaths.EventRoot(share, DeliveryPaths.DefaultFolderName, p.Config.EventId), DeliveryPaths.InboxFolder), p);
                Log.Info("Host watches the shared inbox " + inbox.Folder);
            }
        }

        // ---------------------------------------------------------------- the join code (DESIGN.md 11.3)

        private static string DataFolder => Path.Combine(AppFolder, "data");

        // A PC with only the exe joins with this code and is sent the active exam. The code is kept
        // on disk, so a host that crashed comes back with the code staff already have; staff are
        // then asked whether to keep it (agreed 2026-11-12). Results flow either way.
        private void SetUpJoin(EventPackage p)
        {
            var saved = JoinCodeFile.Load(DataFolder);
            askKeepJoinCode = saved != null && !saved.KeepOnce;
            var file = saved ?? new JoinCodeFile { Code = JoinCodeFile.NewCode() };
            file.KeepOnce = false;
            UseJoinCode(p, file);
            Log.Info("Host: PCs can join with the join code (" + (saved != null ? "kept from the last run" : "new") + "); it is shown under the leaderboard and in the admin panel");
        }

        private void UseJoinCode(EventPackage p, JoinCodeFile file)
        {
            try { file.Save(DataFolder); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log.Warn("Couldn't save the join code: " + ex.Message); }
            var service = new JoinService(p, file.Code);
            service.JoinedBy += who => Log.Info("Host: the exam was sent to a joining PC at " + who);
            api!.Join = service;
        }

        private string NewJoinCode()
        {
            UseJoinCode(package!, new JoinCodeFile { Code = JoinCodeFile.NewCode() });
            Log.Info("Host: new join code made; the old one no longer works");
            return api!.Join!.CodeShown;
        }

        /// <summary>The app is about to restart itself: the next start keeps the code without asking.</summary>
        private void KeepJoinCodeOnce()
        {
            var code = api?.Join?.Code;
            if (code == null) return;
            try { new JoinCodeFile { Code = code, KeepOnce = true }.Save(DataFolder); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log.Warn("Couldn't save the join code: " + ex.Message); }
        }

        private void AskKeepJoinCode()
        {
            askKeepJoinCode = false;
            joinPrompt = Screens.Message("This host was running before",
                "It still has its join code from last time, and it is already taking results again. " +
                "Keep the code if staff may still need it to add PCs. Make a new one if it may have leaked. " +
                "PCs that already joined keep working either way, and nobody's attempt is interrupted.",
                ("Keep the join code", () => { joinPrompt = null; Log.Info("Host: join code kept"); ShowBoard(); }, true),
                ("Make a new code", () => { joinPrompt = null; NewJoinCode(); ShowBoard(); }, false));
            window.Show(joinPrompt);
        }

        // ---------------------------------------------------------------- taking results in

        private void OnIngested(IngestOutcome o)
        {
            lastResultUtc = DateTime.UtcNow;
            if (joinPrompt != null && ReferenceEquals(window.Current, joinPrompt)) return; // the board is drawn when staff answer
            var a = o.Attempt;
            if (o.Result == IngestResult.New && a != null && Leaderboard.IsRanked(a) && !IsFrozen)
            {
                highlight = a.AttemptId;
                ShowBoard();
                ShowBanner(a);
            }
            else if (ReferenceEquals(window.Current, boardScreen))
            {
                ShowBoard();
            }
        }

        private async Task PollInboxAsync()
        {
            if (polling || inbox == null || store == null) return;
            polling = true;
            try
            {
                var i = inbox;
                var s = store;
                var outcomes = await Task.Run(() =>
                {
                    var list = new List<IngestOutcome>();
                    foreach (var (id, path) in i.Changed())
                    {
                        try
                        {
                            var outcome = s.Ingest(id, File.ReadAllBytes(path), "shared folder");
                            if (outcome.Result == IngestResult.Busy) i.TryAgain(path);
                            list.Add(outcome);
                        }
                        catch (IOException ex)
                        {
                            i.TryAgain(path); // still being written, or the share dropped for a moment
                            Log.Warn("Reading " + path + ": " + ex.Message);
                        }
                    }
                    return list;
                });
                foreach (var o in outcomes.Where(x => x.Result == IngestResult.New || x.Result == IngestResult.Updated)) OnIngested(o);
            }
            finally
            {
                polling = false;
            }
        }

        private async Task SyncUsbAsync()
        {
            var root = UsbSync.FindRoot(station.Delivery);
            if (root == null)
            {
                window.Show(Screens.Message("No USB stick", "Plug in the stick from the stations, then press Ctrl+Shift+U again.", ("OK", ShowBoard, true)));
                return;
            }
            window.Show(Screens.Message("Syncing with the USB stick", "Taking in the results on " + root + "..."));
            try
            {
                var s = store!;
                var r = await Task.Run(() => UsbSync.HostSync(root, station.Delivery, Event.EventId, s));
                var fresh = r.Outcomes.Where(o => o.Result == IngestResult.New || o.Result == IngestResult.Updated).ToList();
                if (fresh.Count > 0) lastResultUtc = DateTime.UtcNow;
                var newest = fresh.Select(o => o.Attempt).Where(a => a != null && Leaderboard.IsRanked(a!)).OrderBy(a => a!.FinishedUtc).LastOrDefault();
                var refused = r.Count(IngestResult.Rejected);
                var busy = r.Count(IngestResult.Busy);
                window.Show(Screens.Message("USB sync done",
                    r.Count(IngestResult.New) + " new result(s), " + r.Count(IngestResult.Updated) + " updated, " + (r.Count(IngestResult.Same) + r.Count(IngestResult.Older)) + " already here" +
                    (refused > 0 ? ", " + refused + " refused (see the log)" : "") + (busy > 0 ? ", " + busy + " not stored yet: sync again" : "") + ". The stick now carries this leaderboard back to the stations.",
                    ("OK", () => { highlight = newest?.AttemptId; ShowBoard(); if (newest != null) ShowBanner(newest); }, true)));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Error("USB sync failed", ex);
                window.Show(Screens.Message("USB sync failed", ex.Message, ("OK", ShowBoard, true)));
            }
        }

        // ---------------------------------------------------------------- the audience screen (DESIGN.md 12)

        private void ShowBoard()
        {
            if (store == null) return;
            var rows = store.Leaderboard();
            var frozen = IsFrozen;
            var head = new Grid { Margin = new Thickness(32, 24, 32, 8) };
            head.Children.Add(Ui.Column(Ui.Title(Event.Name + " · Leaderboard"),
                Ui.Subtitle(frozen ? "Model it fast, model it right: accuracy first, then time." : rows.Count + " ranked " + (rows.Count == 1 ? "entry" : "entries") + ". Model it fast, model it right: accuracy first, then time.")));

            bannerText = new TextBlock { Foreground = Brushes.White, FontSize = 28, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            banner = new Border
            {
                Background = Ui.Brush("BrandBrush"),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(24, 14, 24, 14),
                Margin = new Thickness(32, 4, 32, 4),
                Child = bannerText,
                Visibility = Visibility.Collapsed,
            };
            AutomationPropertiesName(banner, "Latest finisher");
            statusText = new TextBlock { FontSize = 14, Foreground = Ui.Brush("MutedBrush"), Margin = new Thickness(32, 6, 32, 10), TextWrapping = TextWrapping.Wrap };

            var board = frozen ? ResultScreens.Frozen() : ResultScreens.Board(rows, highlight, Event.Stages.Count);
            scroller = board as ScrollViewer;
            if (scroller != null) scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
            scrollPauseUntil = DateTime.UtcNow + TimeSpan.FromSeconds(highlight != null ? 10 : 5);
            restingAtBottom = false;

            var dock = new DockPanel();
            foreach (var top in new UIElement[] { head, banner })
            {
                DockPanel.SetDock(top, Dock.Top);
                dock.Children.Add(top);
            }
            DockPanel.SetDock(statusText, Dock.Bottom);
            dock.Children.Add(statusText);
            dock.Children.Add(board);
            boardScreen = dock;
            window.Show(dock);
            UpdateStatus();
            if (bannerTimer.IsEnabled && lastBanner != null) ShowBanner(lastBanner, restart: false);
        }

        private Attempt? lastBanner;

        private void ShowBanner(Attempt a, bool restart = true)
        {
            lastBanner = a;
            if (banner == null || bannerText == null) return;
            var f = a.Final!;
            var tier = f.Tier == 1 ? "Tier 1 · Accurate" : f.Tier == 2 ? "Tier 2 · within 1%" : "Tier 3";
            bannerText.Text = "Latest finisher: " + a.Entrant.Name + (a.Entrant.Company.Length > 0 ? " (" + a.Entrant.Company + ")" : "") + "  ·  " + tier + "  ·  " + ContestClock.Format(f.TotalMs);
            banner.Visibility = Visibility.Visible;
            if (!restart) return;
            bannerTimer.Stop();
            bannerTimer.Interval = BannerTime;
            bannerTimer.Start();
        }

        private void HideBanner()
        {
            bannerTimer.Stop();
            lastBanner = null;
            if (banner != null) banner.Visibility = Visibility.Collapsed;
        }

        // A slow crawl for boards taller than the screen: wait at the top, scroll down, wait, back to the top.
        private void AutoScroll()
        {
            var s = scroller;
            if (s == null || !ReferenceEquals(window.Current, boardScreen) || s.ScrollableHeight < 1 || DateTime.UtcNow < scrollPauseUntil) return;
            var atBottom = s.VerticalOffset >= s.ScrollableHeight - 0.5;
            if (atBottom && !restingAtBottom)
            {
                restingAtBottom = true; // let the last rows be read
                scrollPauseUntil = DateTime.UtcNow + TimeSpan.FromSeconds(6);
            }
            else if (atBottom)
            {
                restingAtBottom = false;
                s.ScrollToTop();
                scrollPauseUntil = DateTime.UtcNow + TimeSpan.FromSeconds(6);
            }
            else
            {
                s.ScrollToVerticalOffset(s.VerticalOffset + 1.5);
            }
        }

        private bool restingAtBottom;

        private void UpdateStatus()
        {
            if (statusText == null || store == null) return;
            var parts = new List<string>();
            if (portal != null) portal.LastResultUtc = lastResultUtc;
            var shown = string.IsNullOrWhiteSpace(station.Host.ListenAddress) ? Addresses().FirstOrDefault() ?? "this-pc" : station.Host.ListenAddress.Trim();
            if (server != null)
            {
                parts.Add("Live board on your phone: http://" + shown + ":" + server.Port + "/");
                parts.Add("Stations send to http://" + shown + ":" + server.Port);
                // On the board so staff setting up a PC can read it from the host's screen (asked 2026-11-12).
                if (api?.Join != null) parts.Add("Join code: " + api.Join.CodeShown);
            }
            if (serverProblem.Length > 0) parts.Add(serverProblem);
            if (searchProblem.Length > 0) parts.Add(searchProblem);
            if (inbox != null) parts.Add("watching " + inbox.Folder);
            parts.Add("USB: Ctrl+Shift+U");
            var now = DateTime.UtcNow;
            var beats = store.Stations.ToDictionary(b => b.StationId, StringComparer.OrdinalIgnoreCase);
            // A station with a heartbeat shows as on or away; older stations by when they were last heard.
            var seen = store.StationsSeen.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                .Select(p => p.Key + " " + (beats.TryGetValue(p.Key, out var b) ? (b.IsFresh(now) ? (b.MidAttempt ? "competing" : "ready") : "AWAY, last heard " + Ago(b.SeenUtc)) : Ago(p.Value))).ToList();
            parts.Add(seen.Count == 0 ? "no station heard from yet" : "stations: " + string.Join(", ", seen));
            if (lastResultUtc != null) parts.Add("last result " + Ago(lastResultUtc.Value));
            statusText.Text = string.Join("   ·   ", parts);
            statusText.Foreground = serverProblem.Length > 0 ? Ui.Brush("DangerBrush") : Ui.Brush("MutedBrush");
        }

        private static string Ago(DateTime utc)
        {
            var span = DateTime.UtcNow - utc;
            if (span < TimeSpan.FromSeconds(60)) return "just now";
            if (span < TimeSpan.FromHours(1)) return ((int)span.TotalMinutes).ToString(CultureInfo.InvariantCulture) + " min ago";
            return utc.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
        }

        /// <summary>This PC's LAN addresses, for setting up the stations.</summary>
        private static List<string> Addresses()
        {
            return HostDiscovery.LocalAddresses().Select(a => a.Address.ToString()).ToList();
        }

        private static void AutomationPropertiesName(DependencyObject element, string name) =>
            System.Windows.Automation.AutomationProperties.SetName(element, name);

        // ---------------------------------------------------------------- staff keys and shutdown

        private Task<bool> StaffAsync(string title, string okText)
        {
            var p = package;
            if (p == null || !p.IsSealed || !p.IsUnlocked) return Task.FromResult(true);
            return window.AskPasswordAsync(title, "Staff only: enter the event password.", okText, typed => Task.Run(() => p.CheckPassword(typed)));
        }

        private async void OnStaffKey(Key key)
        {
            if (window.IsAskingPassword || store == null) return;
            switch (key)
            {
                case Key.Q:
                    window.Close(); // CanClose asks for the password
                    break;
                case Key.U:
                    if (await StaffAsync("Sync results from a USB stick", "Sync")) await SyncUsbAsync();
                    break;
                case Key.A:
                    if (await StaffAsync("Open the admin panel", "Open")) await OpenAdminAsync();
                    break;
            }
        }

        private async Task OpenAdminAsync()
        {
            var ctx = new Admin.AdminContext(package!, store!.Store, station.StationId)
            {
                Host = store,
                Station = station,
                ViewCode = server != null ? portal?.ViewCodeShown : null,
                WebPort = server?.Port ?? 0,
                AppFolder = AppFolder,
                JoinCode = server != null && api?.Join != null ? () => api.Join!.CodeShown : (Func<string>?)null,
                NewJoinCode = NewJoinCode,
                FreezeChanged = frozen =>
                {
                    // Stations reading a shared folder follow its flag; server stations ask this host.
                    var share = station.Delivery.SharedFolder;
                    if (string.IsNullOrWhiteSpace(share)) return;
                    var flag = Path.Combine(DeliveryPaths.EventRoot(share, DeliveryPaths.DefaultFolderName, Event.EventId), DeliveryPaths.FrozenFlagFile);
                    try
                    {
                        if (frozen) DeliveryPaths.WriteAtomic(flag, new byte[0]);
                        else if (File.Exists(flag)) File.Delete(flag);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log.Warn("Shared folder's freeze flag: " + ex.Message); }
                },
            };
            new Admin.AdminWindow(ctx) { Owner = window }.ShowDialog();
            if (ctx.RestartRequested)
            {
                Log.Info("Admin: host settings changed; closing to start again");
                Program.RestartWhenClosed = true;
                KeepJoinCodeOnce();
                shuttingDown = true; // staff gave the password to open the panel
                window.Close();
                return;
            }
            if (ctx.SyncUsbRequested) await SyncUsbAsync();
            else ShowBoard();
        }

        private bool CanClose()
        {
            if (shuttingDown) return true;
            if (package != null && package.IsSealed && package.IsUnlocked)
            {
                if (!window.IsAskingPassword) _ = QuitWithPasswordAsync();
                return false;
            }
            shuttingDown = true;
            return true;
        }

        private async Task QuitWithPasswordAsync()
        {
            if (!await StaffAsync("Quit the host", "Quit")) return;
            shuttingDown = true;
            window.Close();
        }

        private void Shutdown()
        {
            inboxPoll.Stop();
            statusTick.Stop();
            scrollTick.Stop();
            bannerTimer.Stop();
            server?.Dispose();
            beacon?.Dispose();
            Log.Info("Host closed");
        }
    }
}
