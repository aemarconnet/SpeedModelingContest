using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using Smc.Core;
using Smc.Core.Delivery;
using Smc.Core.Events;

namespace Smc.App.Station
{
    // A station in server mode with no host address finds the host by itself (agreed 2026-11-11):
    // copy one folder to every PC and run. It asks the network (HostDiscovery: only this event's
    // host can answer with a valid proof) at start-up, every 15 s until it finds one, and again
    // whenever the host stops answering, so a host that restarts on a new address is found again.
    // Until then results wait in the outbox and registrations go by this station's records.
    internal sealed partial class StationController
    {
        private static readonly TimeSpan HostSearchEvery = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan HostSearchWait = TimeSpan.FromSeconds(2.5);

        private readonly DispatcherTimer hostSearch = new DispatcherTimer { Interval = HostSearchEvery };
        private bool hostSearchWired;
        private bool searchingForHost;
        private string? foundHostUrl;   // this run only: never written to station.json
        private string? foundHostPc;
        private int hostSearches;       // only the first empty search is logged

        /// <summary>The host this station sends to: the typed address, or the one it found.</summary>
        private string? HostUrl => DeliverySettings.FindsHost ? foundHostUrl : DeliverySettings.ServerUrl.Trim();

        private void SetUpHostSearch()
        {
            if (!hostSearchWired)
            {
                hostSearch.Tick += (o, e) => { if (foundHostUrl == null || remoteUnreachable) _ = FindHostAsync(); };
                hostSearchWired = true;
            }
            if (!DeliverySettings.FindsHost)
            {
                hostSearch.Stop();
                foundHostUrl = null;
                foundHostPc = null;
                return;
            }
            hostSearch.Start();
            if (foundHostUrl == null) _ = FindHostAsync();
        }

        private async Task FindHostAsync()
        {
            if (searchingForHost || package == null || !DeliverySettings.FindsHost) return;
            searchingForHost = true;
            try
            {
                var port = station.Host.DiscoveryPort > 0 ? station.Host.DiscoveryPort : HostDiscovery.DefaultPort;
                var hosts = await HostDiscovery.SearchAsync(package.NetworkKey, port, HostSearchWait, DeliverySettings.SearchAddress, quiet: hostSearches++ > 0);
                if (!DeliverySettings.FindsHost) return; // settings changed meanwhile
                var mine = hosts.Where(h => h.SameEvent).ToList();
                // Only the PC this station's own host was on can have "changed exam"; any other host
                // on the network (a second contest, a rehearsal) says nothing about ours.
                var ours = mine.Count > 0 || foundHostUrl == null ? null
                    : hosts.FirstOrDefault(h => h.Url == foundHostUrl || (h.PcName.Length > 0 && string.Equals(h.PcName, foundHostPc, StringComparison.OrdinalIgnoreCase)));
                otherExamHost = mine.Count == 0 ? ours ?? hosts.FirstOrDefault() : null;
                otherExamHostIsOurs = ours != null;
                if (mine.Count == 0)
                {
                    if (hosts.Count > 0) Log.Warn("Host search: " + hosts.Count + " host(s) answered, none for this event (" + string.Join(", ", hosts.Select(h => h.EventName + " at " + h.Url)) + ")");
                    return;
                }
                var pick = mine.FirstOrDefault(h => h.Url == foundHostUrl) ?? mine[0];
                if (mine.Count > 1) Log.Warn("Host search: " + mine.Count + " hosts run this event (" + string.Join(", ", mine.Select(h => h.Url)) + "); using " + pick.Url);
                if (pick.Url == foundHostUrl) return; // the same host: it will answer again
                Log.Info("Host search: found " + pick.Url + " (PC " + pick.PcName + ")" + (foundHostUrl != null ? ", was " + foundHostUrl : ""));
                foundHostUrl = pick.Url;
                foundHostPc = pick.PcName;
                SetUpDelivery(); // connects to it; results waiting in the outbox go now
            }
            catch (Exception ex)
            {
                Log.Warn("Host search failed: " + ex.Message);
            }
            finally
            {
                searchingForHost = false;
                RefreshStaffStatus();
            }
        }

        /// <summary>For the staff line under the board.</summary>
        private string? HostSearchNote()
        {
            if (!DeliverySettings.FindsHost) return null;
            // The host changed exam: this station keeps its own until staff join it to the new one.
            if (otherExamHost != null && otherExamHostIsOurs)
                return "The host (" + otherExamHost.PcName + ") now runs \"" + otherExamHost.EventName + "\", not this station's exam. Staff: Ctrl+Shift+A, Network and settings, Join another event";
            // Another host answered, but not from where this station's host was: say so without sending staff to it.
            if (otherExamHost != null && (foundHostUrl == null || remoteUnreachable))
                return "Looking for this exam's host on the network... (PC " + otherExamHost.PcName + " hosts another exam, \"" + otherExamHost.EventName + "\")";
            if (foundHostUrl == null) return "Looking for the host on the network...";
            return remoteUnreachable ? null : "Host: " + foundHostPc + " (" + foundHostUrl + ")";
        }
    }
}
