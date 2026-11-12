using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Newtonsoft.Json;
using Smc.Core;
using Smc.Core.Admin;
using Smc.Core.Attempts;
using Smc.Core.Delivery;
using Smc.Core.Events;
using Smc.Core.Ranking;

namespace Smc.App.Station
{
    // Results between PCs (DESIGN.md 10, M4): set up per station.json, registrations that keep
    // "once per person" across stations, the outbox after each attempt, the leaderboard per mode,
    // the staff corner (DESIGN.md 15) and USB sync. None of it can stop the contest: if the host or
    // share is away, the station goes by its own records and keeps the results until it is back.
    internal sealed partial class StationController
    {
        private DeliveryService? delivery;
        private IRegistrations registrations = new LocalRegistrations();
        private ServerClient? hostClient;
        private Inbox? sharedInbox;
        private string deliveryProblem = "";      // a set-up problem, shown in the staff corner
        private string? pendingAttemptId;         // reserved at registration, used at Start
        private string? reservedHash;
        private List<LeaderboardRow>? remoteRows; // the host's board (server) or the inbox's (shared folder)
        private string? remoteEtag;
        private bool remoteUnreachable;
        private bool refreshingBoard;
        private readonly DispatcherTimer boardRefresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        private UIElement? idleScreen;
        private UIElement? boardScreen;           // the idle or leaderboard screen showing, for the staff corner

        private DeliveryConfig DeliverySettings => station.Delivery;
        private string UsbSnapshotFolder => Path.Combine(Store.Root, "usb");

        // Once the event is loaded and unlocked (again after "Try again").
        private void SetUpDelivery()
        {
            TearDownDelivery();
            deliveryProblem = "";
            var d = DeliverySettings;
            try
            {
                if (d.Is(DeliveryConfig.Server) && HostUrl == null)
                {
                    // No address: results wait in the outbox until the search finds the host.
                    delivery = new DeliveryService(Store.OutboxFolder, null, "the host, once found");
                }
                else if (d.Is(DeliveryConfig.Server))
                {
                    hostClient = new ServerClient(HostUrl!, package!.NetworkKey, station.StationId);
                    delivery = new DeliveryService(Store.OutboxFolder, hostClient.PutAttempt, "the host at " + hostClient.BaseUri);
                    registrations = new ServerRegistrations(hostClient);
                    _ = CheckHostAsync(hostClient);
                }
                else if (d.Is(DeliveryConfig.SharedFolderMode))
                {
                    if (string.IsNullOrWhiteSpace(d.SharedFolder))
                        throw new InvalidDataException(StationConfig.FileName + " sets delivery to sharedFolder but names no sharedFolder.");
                    var root = DeliveryPaths.EventRoot(d.SharedFolder, DeliveryPaths.DefaultFolderName, Event.EventId);
                    sharedInbox = new Inbox(Path.Combine(root, DeliveryPaths.InboxFolder), package!);
                    delivery = new DeliveryService(Store.OutboxFolder, sharedInbox.Deliver, "the shared folder " + root);
                    registrations = new SharedFolderRegistrations(Path.Combine(root, DeliveryPaths.RegistrationsFolder));
                }
                else if (d.Is(DeliveryConfig.Usb))
                {
                    delivery = new DeliveryService(Store.OutboxFolder, null, "USB stick");
                    registrations = new UsbRegistrations(() => UsbSync.Snapshot.Load(UsbSnapshotFolder).ContactHashes);
                }
                else if (!d.Is(DeliveryConfig.Local))
                {
                    throw new InvalidDataException(StationConfig.FileName + " delivery mode '" + d.Mode + "' isn't local, server, sharedFolder or usb.");
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidDataException || ex is IOException || ex is UnauthorizedAccessException)
            {
                // The contest still runs on this PC; staff see why results go nowhere.
                Log.Error("Result delivery isn't set up", ex);
                TearDownDelivery();
                deliveryProblem = "Results stay on this PC: " + ex.Message;
            }
            if (delivery != null) delivery.Changed += () => window.Dispatcher.BeginInvoke(new Action(RefreshStaffStatus));
            Log.Info("Results: " + (delivery != null ? "delivered to " + delivery.Transport + " (" + delivery.Pending + " waiting)" : "kept on this PC"));
            if (hostClient != null || sharedInbox != null)
            {
                boardRefresh.Start();
                _ = RefreshBoardAsync();
            }
            SetUpWeb();
            SetUpHostSearch();
            SetUpHeartbeat();
        }

        private void TearDownDelivery()
        {
            TearDownWeb();
            beatTimer.Stop();
            boardRefresh.Stop();
            delivery?.Dispose();
            delivery = null;
            hostClient?.Dispose();
            hostClient = null;
            sharedInbox = null;
            registrations = new LocalRegistrations();
            remoteRows = null;
            remoteEtag = null;
            remoteUnreachable = false;
            remoteFrozen = false;
        }

        private async Task CheckHostAsync(ServerClient client)
        {
            try
            {
                var id = await client.HealthEventIdAsync();
                if (id != Event.EventId)
                {
                    deliveryProblem = "The host at " + client.BaseUri + " runs event '" + id + "', not '" + Event.EventId + "'.";
                    Log.Error(deliveryProblem);
                }
                else
                {
                    Log.Info("Host " + client.BaseUri + " runs this event");
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Host " + client.BaseUri + " not reachable yet: " + ex.Message);
            }
            RefreshStaffStatus();
        }

        // ---------------------------------------------------------------- registration

        private async Task<string?> RegisterAsync(string name, string contact, string company, bool consent)
        {
            if (name.Length < 2) return "Please enter your name.";
            if (!ContactKey.TryNormalize(contact, out var key, out var contactError)) return contactError;
            if (company.Length == 0) return "Please enter your company (or school).";
            if (!string.IsNullOrWhiteSpace(Event.ConsentText) && !consent) return "Please tick the box to continue.";
            const string AlreadyCompeted = "That email or cell number has already competed. One entry per person; please ask a staff member.";
            var hash = package!.ContactHash(key);
            if (Store.ContactUsed(key, ContactPurge.HashPrefix + hash)) return AlreadyCompeted;

            // Reserve the person across stations (DESIGN.md 10). Unreachable: this station's records only (agreed 2026-11-05).
            var screen = window.Current;
            var attemptId = Guid.NewGuid().ToString("N");
            var reservation = await registrations.ReserveAsync(new Registration { ContactHash = hash, AttemptId = attemptId, StationId = station.StationId, Name = name, Company = company });
            if (!ReferenceEquals(window.Current, screen))
            {
                if (reservation == Reservation.Reserved) _ = registrations.ReleaseAsync(hash, attemptId); // they left meanwhile
                return null;
            }
            if (reservation == Reservation.Duplicate)
            {
                Log.Info("Registration refused: " + name + "'s contact already competed (" + DeliverySettings.Mode + ")");
                return AlreadyCompeted;
            }
            if (reservation == Reservation.Unreachable) Log.Warn("Registration of " + name + " checked against this station's records only");

            ReleaseReservation(); // a leftover, if any
            pendingAttemptId = attemptId;
            reservedHash = reservation == Reservation.Reserved ? hash : null;
            pending = new Entrant { Name = name, Contact = contact, ContactKey = key, Company = company, Consent = consent };
            AfterRegistration(name);
            return null;
        }

        private void CancelRegistration()
        {
            ReleaseReservation();
            ShowIdle();
        }

        // Before Start only: once Start is pressed the reservation is permanent (DESIGN.md 10).
        private void ReleaseReservation()
        {
            if (reservedHash != null && pendingAttemptId != null) _ = registrations.ReleaseAsync(reservedHash, pendingAttemptId);
            reservedHash = null;
            pendingAttemptId = null;
        }

        // ---------------------------------------------------------------- the outbox

        // The finished attempt's package goes to the outbox once its process video is made
        // (DESIGN.md 10). Runs off the UI thread so the station can close while it finishes.
        private async Task DeliverWhenReadyAsync(Attempt a, Task video)
        {
            try { await video.ConfigureAwait(false); }
            catch (Exception) { /* logged by the video; the result still goes */ }
            await QueueDelivery(a).ConfigureAwait(false);
            await SealAtRest(a).ConfigureAwait(false);
        }

        // The rest of the attempt's files, now the video and package are made (DESIGN.md 8).
        private Task SealAtRest(Attempt a)
        {
            var p = package;
            if (p == null || !p.IsSealed) return Task.CompletedTask;
            var folder = Store.FolderFor(a.AttemptId);
            return Task.Run(() =>
            {
                try { Log.Info("Attempt " + a.AttemptId + ": " + AtRest.SealFolder(p, folder, a.AttemptId) + " file(s) sealed at rest"); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log.Error("Sealing attempt " + a.AttemptId + " at rest", ex); }
            });
        }

        // ---------------------------------------------------------------- freeze (DESIGN.md 12)

        private bool remoteFrozen;

        /// <summary>Frozen here, or by the host's board, the shared folder's flag or the stick's snapshot.</summary>
        private bool IsFrozen()
        {
            if (AdminState.Load(Store.Root).Frozen || remoteFrozen) return true;
            if (DeliverySettings.Is(DeliveryConfig.Usb)) return UsbSync.Snapshot.Load(UsbSnapshotFolder).Frozen;
            return false;
        }

        private string? ShareFrozenFlag =>
            sharedInbox == null ? null : Path.Combine(Path.GetDirectoryName(sharedInbox.Folder)!, DeliveryPaths.FrozenFlagFile);

        private Task QueueDelivery(Attempt a)
        {
            var d = delivery;
            var p = package;
            if (d == null || p == null) return Task.CompletedTask;
            var folder = Store.FolderFor(a.AttemptId);
            return Task.Run(() =>
            {
                try
                {
                    d.Enqueue(a.AttemptId, AttemptPackage.Pack(p, folder, a));
                    Log.Info("Result " + a.AttemptId + " packed for " + d.Transport + " (" + d.Pending + " waiting)");
                }
                catch (Exception ex)
                {
                    Log.Error("Packing result " + a.AttemptId + " for delivery", ex);
                }
            });
        }

        // ---------------------------------------------------------------- the leaderboard

        // Results the host or inbox has come from there (the host may hold one for review); this
        // station's results not yet delivered are added from its own store. USB: the host's last
        // board from the stick plus this station's own results.
        private List<LeaderboardRow> Rank()
        {
            var own = Store.LoadAll();
            if (DeliverySettings.Is(DeliveryConfig.Usb))
                return Leaderboard.Merge(Leaderboard.Rank(own).Concat(UsbSync.Snapshot.Load(UsbSnapshotFolder).Rows));
            if (remoteRows == null || delivery == null) return Leaderboard.Rank(own);
            var delivered = Directory.Exists(delivery.SentFolder)
                ? new HashSet<string>(Directory.GetFiles(delivery.SentFolder, "*" + AttemptPackage.Extension).Select(f => DeliveryPaths.AttemptIdOf(f) ?? ""), StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            return Leaderboard.Merge(Leaderboard.Rank(own.Where(a => !delivered.Contains(a.AttemptId))).Concat(remoteRows));
        }

        private async Task RefreshBoardAsync()
        {
            if (refreshingBoard || attempt != null) return;
            refreshingBoard = true;
            try
            {
                var rows = remoteRows;
                var unreachable = false;
                var frozen = remoteFrozen;
                if (hostClient != null)
                {
                    try
                    {
                        var (fresh, tag) = await hostClient.LeaderboardAsync(remoteEtag);
                        if (fresh != null) { rows = fresh.Rows; frozen = fresh.Frozen; remoteEtag = tag; }
                    }
                    catch (Exception ex) when (!(ex is OutOfMemoryException))
                    {
                        unreachable = true; // keep the last board the host gave
                    }
                }
                else if (sharedInbox != null)
                {
                    var inbox = sharedInbox;
                    var share = DeliverySettings.SharedFolder;
                    var flag = ShareFrozenFlag!;
                    var read = await Task.Run(() => (Reachable: Directory.Exists(share), Records: inbox.Records(), Frozen: File.Exists(flag)));
                    unreachable = !read.Reachable;
                    if (read.Reachable) { rows = Leaderboard.Rank(read.Records); frozen = read.Frozen; }
                }
                var changed = unreachable != remoteUnreachable || frozen != remoteFrozen || JsonConvert.SerializeObject(rows) != JsonConvert.SerializeObject(remoteRows);
                if (unreachable && !remoteUnreachable) Log.Warn("Leaderboard source unreachable: showing the last one known plus this station's results");
                remoteUnreachable = unreachable;
                remoteRows = rows;
                remoteFrozen = frozen;
                if (!changed) return;
                if (idleScreen != null && ReferenceEquals(window.Current, idleScreen)) ShowIdle();
                else RefreshStaffStatus();
            }
            finally
            {
                refreshingBoard = false;
            }
        }

        // ---------------------------------------------------------------- admin panel (DESIGN.md 13)

        private void OpenAdmin()
        {
            var ctx = new Smc.App.Admin.AdminContext(package!, Store, station.StationId)
            {
                Redeliver = a => _ = QueueDelivery(a),
                Station = station,
                AppFolder = AppFolder,
                ViewCode = WebViewCode,
                WebPort = WebPort,
                FreezeChanged = frozen =>
                {
                    var flag = ShareFrozenFlag;
                    if (flag == null) return;
                    try
                    {
                        if (frozen) DeliveryPaths.WriteAtomic(flag, new byte[0]);
                        else if (File.Exists(flag)) File.Delete(flag);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Log.Warn("Shared folder's freeze flag: " + ex.Message); }
                },
            };
            new Smc.App.Admin.AdminWindow(ctx) { Owner = window }.ShowDialog();
            if (ctx.RestartRequested)
            {
                Log.Info("Admin: this PC changes role; closing to start again");
                Program.RestartWhenClosed = true;
                shuttingDown = true; // staff gave the password to open the panel
                window.Close();
                return;
            }
            if (ctx.SettingsChanged) SetUpDelivery();
            if (ctx.JoinRequested) { ShowJoin(); return; }
            if (ctx.SyncUsbRequested) _ = SyncUsbAsync();
            else ShowIdle();
        }

        // ---------------------------------------------------------------- staff corner

        private void ShowBoardScreen(UIElement screen)
        {
            window.Show(screen);
            boardScreen = screen;
            RefreshStaffStatus();
        }

        private void RefreshStaffStatus()
        {
            if (boardScreen == null || !ReferenceEquals(window.Current, boardScreen)) return;
            var parts = new List<string>();
            if (deliveryProblem.Length > 0) parts.Add(deliveryProblem);
            var waiting = delivery?.Pending ?? 0;
            if (waiting > 0)
                parts.Add(DeliverySettings.Is(DeliveryConfig.Usb)
                    ? waiting + " result" + (waiting == 1 ? "" : "s") + " waiting for the USB stick (Ctrl+Shift+U)"
                    : "Results not yet delivered: " + waiting);
            if (remoteUnreachable)
                parts.Add(hostClient != null ? "Host unreachable: this board may be out of date" : "Shared folder unreachable: this board may be out of date");
            if (HostSearchNote() is string searchNote) parts.Add(searchNote);
            if (hostVersionNote.Length > 0) parts.Add(hostVersionNote);
            if (webProblem.Length > 0) parts.Add(webProblem);
            else if (WebBoardUrl() is string board) parts.Add("Live board on your phone: " + board);
            window.SetStaffStatus(parts.Count == 0 ? null : string.Join("   ·   ", parts));
        }

        // ---------------------------------------------------------------- USB (Ctrl+Shift+U)

        private async Task SyncUsbAsync()
        {
            if (delivery == null)
            {
                window.Show(Screens.Message("Nothing to sync", "This station keeps its results to itself (" + StationConfig.FileName + " delivery mode: " + DeliverySettings.Mode + ").",
                    ("OK", ShowIdle, true)));
                return;
            }
            var root = UsbSync.FindRoot(DeliverySettings);
            if (root == null)
            {
                window.Show(Screens.Message("No USB stick", "Plug in the event's USB stick, then press Ctrl+Shift+U again.", ("OK", ShowIdle, true)));
                return;
            }
            window.Show(Screens.Message("Syncing with the USB stick", "Copying this station's results to " + root + "..."));
            var d = delivery;
            try
            {
                var r = await Task.Run(() => UsbSync.StationSync(root, DeliverySettings, Event.EventId, d, UsbSnapshotFolder));
                var board = r.LeaderboardRows == 0 && r.KnownContacts == 0
                    ? "The stick doesn't have the host's leaderboard yet: take it to the host, then back here."
                    : "The host's leaderboard on the stick has " + r.LeaderboardRows + " ranked entr" + (r.LeaderboardRows == 1 ? "y" : "ies") + "; this station now shows it.";
                window.Show(Screens.Message("USB sync done",
                    r.Copied + " result" + (r.Copied == 1 ? "" : "s") + " copied to the stick (" + r.AlreadyThere + " already there). " + board,
                    ("OK", ShowIdle, true)));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Error("USB sync failed", ex);
                window.Show(Screens.Message("USB sync failed", ex.Message, ("OK", ShowIdle, true)));
            }
        }
    }
}
