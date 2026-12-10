using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Smc.Core;
using SolidWorks.Interop.sldworks;

namespace Smc.SolidWorks
{
    /// <summary>A connection failure with a message staff can act on.</summary>
    public sealed class SwConnectException : Exception
    {
        public SwConnectException(string message, Exception? inner = null) : base(message, inner) { }
    }

    /// <summary>A live SolidWorks connection. Use only on the worker thread.</summary>
    internal sealed class SwConnection
    {
        public SwConnection(ISldWorks app, bool launched, SolidWorksRevision? revision, string revisionText, int processId)
        {
            App = app;
            Launched = launched;
            Revision = revision;
            RevisionText = revisionText;
            ProcessId = processId;
        }

        public ISldWorks App { get; }
        public bool Launched { get; }
        public SolidWorksRevision? Revision { get; }
        public string RevisionText { get; }
        public int ProcessId { get; }
    }

    /// <summary>Attaches to SolidWorks, or starts it (DESIGN.md 6.1).</summary>
    internal static class SwConnector
    {
        private const string ProgId = "SldWorks.Application";
        private const int MK_E_UNAVAILABLE = unchecked((int)0x800401E3);

        public static SwConnection Connect(bool allowLaunch, TimeSpan startupTimeout)
        {
            var app = TryAttach();
            var launched = false;

            if (app == null)
            {
                if (Process.GetProcessesByName("SLDWORKS").Length > 0)
                {
                    throw new SwConnectException(
                        "SolidWorks is running, but this app can't connect to it. That usually means one of " +
                        "them was started as administrator and the other wasn't. Close SolidWorks and let " +
                        "the contest app start it.");
                }
                if (!allowLaunch) throw new SwConnectException("SolidWorks is not running.");

                var type = Type.GetTypeFromProgID(ProgId, false)
                    ?? throw new SwConnectException("SolidWorks is not installed on this PC (no SldWorks.Application registration).");
                // A cold start can outlast Windows' two-minute wait for a COM server ("Server
                // execution failed", seen twice on 2026-11-12 on the first start after a reboot);
                // the next try finds SolidWorks' files already in memory and gets through.
                const int ServerExecFailure = unchecked((int)0x80080005);
                for (var attempt = 1; app == null; attempt++)
                {
                    try
                    {
                        app = (ISldWorks)Activator.CreateInstance(type);
                    }
                    catch (COMException ex) when (ex.ErrorCode == ServerExecFailure && attempt < 3)
                    {
                        Smc.Core.Log.Warn("SolidWorks didn't answer within Windows' start-up wait (try " + attempt + " of 3): trying again");
                        // The SolidWorks that try started is usually still loading. Starting another
                        // would leave two (review 2026-12-10): wait for this one and use it.
                        app = WaitForStarting(startupTimeout);
                    }
                    catch (COMException ex)
                    {
                        throw new SwConnectException("SolidWorks could not be started: " + ex.Message, ex);
                    }
                }
                launched = true;
                app.Visible = true;
                WaitForStartup(app, startupTimeout);
            }

            var text = app.RevisionNumber() ?? "";
            SolidWorksRevision.TryParse(text, out var revision);
            return new SwConnection(app, launched, revision, text, app.GetProcessID());
        }

        /// <summary>
        /// After a start that Windows gave up waiting for: the SolidWorks it began, once that
        /// answers. Null if no SolidWorks process is left, so starting one again is safe.
        /// </summary>
        private static ISldWorks? WaitForStarting(TimeSpan timeout)
        {
            var clock = Stopwatch.StartNew();
            while (Process.GetProcessesByName("SLDWORKS").Length > 0)
            {
                try
                {
                    var app = TryAttach();
                    if (app != null) return app;
                }
                catch (COMException) { } // not ready to answer yet
                if (clock.Elapsed > timeout)
                    throw new SwConnectException("SolidWorks is still starting and doesn't answer yet. Wait until its window is up (or close it), then try again.");
                System.Threading.Thread.Sleep(1000);
            }
            return null;
        }

        private static ISldWorks? TryAttach()
        {
            try
            {
                return (ISldWorks)Marshal.GetActiveObject(ProgId);
            }
            catch (COMException ex) when (ex.HResult == MK_E_UNAVAILABLE)
            {
                return null;
            }
        }

        // StartupProcessCompleted doesn't exist on older versions, so it is
        // called late-bound; if it's missing, carry on.
        private static void WaitForStartup(ISldWorks app, TimeSpan timeout)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < timeout)
            {
                try
                {
                    if ((bool)((dynamic)app).StartupProcessCompleted) return;
                }
                catch (Exception)
                {
                    return;
                }
                Thread.Sleep(500);
            }
        }
    }
}
