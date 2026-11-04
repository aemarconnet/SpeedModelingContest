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
                try
                {
                    app = (ISldWorks)Activator.CreateInstance(type);
                }
                catch (COMException ex)
                {
                    throw new SwConnectException("SolidWorks could not be started: " + ex.Message, ex);
                }
                launched = true;
                app.Visible = true;
                WaitForStartup(app, startupTimeout);
            }

            var text = app.RevisionNumber() ?? "";
            SolidWorksRevision.TryParse(text, out var revision);
            return new SwConnection(app, launched, revision, text, app.GetProcessID());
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
