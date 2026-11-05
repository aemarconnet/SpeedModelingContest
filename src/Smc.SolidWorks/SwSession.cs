using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Smc.Core;
using Smc.SolidWorks.Fixtures;
using Smc.SolidWorks.Grading;

namespace Smc.SolidWorks
{
    /// <summary>What the UI may know about the connection (plain data, any thread).</summary>
    public sealed class SwConnectionInfo
    {
        public string Display { get; set; } = "";
        public string Revision { get; set; } = "";
        public int Year { get; set; }
        public bool Launched { get; set; }
        public int ProcessId { get; set; }
    }

    /// <summary>
    /// The app's only door to SolidWorks. Every method hops onto the worker
    /// thread; nothing COM-related leaks out.
    /// </summary>
    public sealed partial class SwSession : IDisposable
    {
        private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(3);
        private readonly SwWorker worker = new SwWorker();
        private SwConnection? connection; // worker thread only

        public Task<SwConnectionInfo> ConnectAsync(bool allowLaunch) =>
            worker.Run(() => Info(Connect(allowLaunch)));

        /// <summary>Connects if needed, then runs the M0 smoke test. Never throws: failures are steps.</summary>
        public Task<SmokeTestReport> RunSmokeTestAsync(bool allowLaunch) => worker.Run(() =>
        {
            var report = new SmokeTestReport();
            SwConnection c;
            try
            {
                c = Connect(allowLaunch);
            }
            catch (Exception ex)
            {
                report.Steps.Add(new SmokeStep { Name = "Connect", Detail = ex.Message });
                return report;
            }
            report.Steps.Add(new SmokeStep
            {
                Name = "Connect",
                Ok = true,
                Detail = string.Format("{0} (pid {1}, {2})",
                    c.Revision?.ToString() ?? c.RevisionText, c.ProcessId,
                    c.Launched ? "started by this app" : "attached to running instance"),
            });
            report.Steps.Add(new SmokeStep
            {
                Name = "Version supported",
                Ok = c.Revision?.IsSupported == true,
                Detail = "needs SOLIDWORKS " + SolidWorksRevision.MinimumSupportedYear + " or newer",
            });
            SmokeTest.Run(c, report);
            return report;
        });

        /// <summary>Grades one part file against one key file (the `grade` CLI verb).</summary>
        public Task<GradeReport> GradeFilesAsync(string keyPath, string partPath, GradeOptions options) => worker.Run(() =>
        {
            var c = RequireSupported(Connect(allowLaunch: true));
            var ops = new BodyOps(c.App);
            var key = GradingKey.Load(c.App, keyPath, ops);
            return Grader.GradeFile(c.App, key, partPath, options, ops);
        });

        /// <summary>Builds (if needed) and grades the M1 fixture set (the `test-grading` CLI verb).</summary>
        public Task<FixtureRunReport> TestGradingAsync(string folder, bool rebuild, bool writeOverlays) => worker.Run(() =>
        {
            var c = RequireSupported(Connect(allowLaunch: true));
            return FixtureSuite.Run(c.App, folder, rebuild, writeOverlays, c.Revision?.ToString() ?? c.RevisionText);
        });

        private static SwConnection RequireSupported(SwConnection c)
        {
            if (c.Revision == null || !c.Revision.IsSupported)
            {
                throw new SwConnectException(string.Format("{0} is not supported; the contest app needs SOLIDWORKS {1} or newer.",
                    c.Revision?.ToString() ?? "SolidWorks " + c.RevisionText, SolidWorksRevision.MinimumSupportedYear));
            }
            return c;
        }

        /// <summary>
        /// Closes SolidWorks only if this app started it, never a session the
        /// user opened. ExitApp returns before the process is gone, so this
        /// waits (up to a minute) for the process itself to exit.
        /// </summary>
        public Task<bool> ExitIfLaunchedAsync() => worker.Run(() =>
        {
            var c = connection;
            if (c == null || !c.Launched) return false;
            Process? process = null;
            try { process = Process.GetProcessById(c.ProcessId); }
            catch (ArgumentException) { } // already gone
            c.App.ExitApp();
            Release();
            using (process)
            {
                return process == null || process.WaitForExit(60000);
            }
        });

        public void Dispose()
        {
            try { worker.Run(Release).Wait(TimeSpan.FromSeconds(5)); }
            catch (AggregateException) { }
            worker.Dispose();
        }

        private SwConnection Connect(bool allowLaunch) =>
            connection ??= SwConnector.Connect(allowLaunch, StartupTimeout);

        private void Release()
        {
            if (connection != null)
            {
                Marshal.ReleaseComObject(connection.App);
                connection = null;
            }
        }

        private static SwConnectionInfo Info(SwConnection c) => new SwConnectionInfo
        {
            Display = c.Revision?.ToString() ?? c.RevisionText,
            Revision = c.RevisionText,
            Year = c.Revision?.Year ?? 0,
            Launched = c.Launched,
            ProcessId = c.ProcessId,
        };
    }
}
