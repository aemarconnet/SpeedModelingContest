using System;
using System.Linq;
using System.Net.Sockets;
using Smc.Core;
using Smc.Core.Delivery;
using Smc.Core.Events;

namespace Smc.App.Station
{
    // The browser pages on a stand-alone station (DESIGN.md 11.2): when this PC keeps its results
    // to itself (delivery mode local), it serves the same read-only leaderboard and staff status as
    // a host, so a one-PC contest can still be followed from a phone. Stations that send to a host
    // don't: the host serves the pages for everyone.
    internal sealed partial class StationController
    {
        private HostServer? webServer;
        private WebPortal? webPortal;
        private string webProblem = "";

        /// <summary>The staff status page's code while this station serves the pages, for the admin panel.</summary>
        private string? WebViewCode => webServer != null ? webPortal?.ViewCodeShown : null;
        private int WebPort => webServer?.Port ?? 0;

        private void SetUpWeb()
        {
            TearDownWeb();
            if (!DeliverySettings.Is(DeliveryConfig.Local) || !station.Host.StationWebPages || station.Host.HttpPort <= 0) return;
            var p = package!;
            try
            {
                var hostView = new HostStore(Store, p);
                var portal = new WebPortal(p, hostView);
                var me = station.StationId;
                webServer = new HostServer(station.Host.HttpPort, r =>
                {
                    hostView.Seen(me, DateTime.UtcNow); // answering at all means this station is alive
                    return portal.Handle(r) ?? HttpResponseData.Json(404, new { error = "not found" });
                }, station.Host.ListenAddress);
                webServer.Start();
                webPortal = portal;
                Log.Info("Browser pages on port " + webServer.Port + " (" + string.Join(", ", WebAddresses()) + ")");
            }
            catch (SocketException ex)
            {
                TearDownWeb();
                webProblem = "Browser pages off: port " + station.Host.HttpPort + " is taken (" + ex.Message + ")";
                Log.Warn(webProblem);
            }
        }

        private void TearDownWeb()
        {
            webServer?.Dispose();
            webServer = null;
            webPortal = null;
            webProblem = "";
        }

        /// <summary>The live board's address, for the staff line under the board (the code never shows there).</summary>
        private string? WebBoardUrl()
        {
            if (webServer == null) return null;
            var shown = string.IsNullOrWhiteSpace(station.Host.ListenAddress) ? WebAddresses().FirstOrDefault() ?? "this-pc" : station.Host.ListenAddress.Trim();
            return "http://" + shown + ":" + webServer.Port + "/";
        }

        private static System.Collections.Generic.List<string> WebAddresses() =>
            HostDiscovery.LocalAddresses().Select(a => a.Address.ToString()).ToList();
    }
}
