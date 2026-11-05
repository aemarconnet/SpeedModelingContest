using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Smc.Core.Delivery
{
    /// <summary>
    /// The station's outbox (DESIGN.md 10): each finished attempt's package waits in
    /// data\&lt;event&gt;\outbox\ until the transport takes it, then moves to outbox\sent\. A background
    /// thread retries with backoff (2 s doubling to 60 s), so a missing host or share never holds up
    /// the next participant. USB mode has no transport: staff carry the outbox on a stick.
    /// </summary>
    public sealed class DeliveryService : IDisposable
    {
        public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(2);
        public static readonly TimeSpan MaxRetry = TimeSpan.FromSeconds(60);

        private readonly string outbox;
        private readonly TimeSpan firstRetry;
        private readonly Func<string, byte[], DeliveryOutcome>? send;
        private readonly Dictionary<string, (DateTime Due, TimeSpan Wait)> backoff = new Dictionary<string, (DateTime, TimeSpan)>(StringComparer.OrdinalIgnoreCase);
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private readonly Thread? thread;
        private volatile bool stopping;
        private int pending;

        /// <param name="send">Delivers one package (attempt ID, bytes); null when staff carry it (USB).</param>
        /// <param name="firstRetry">The first wait after a failure (default 2 s; tests use less).</param>
        public DeliveryService(string outboxFolder, Func<string, byte[], DeliveryOutcome>? send, string transportName, TimeSpan? firstRetry = null)
        {
            outbox = outboxFolder;
            this.firstRetry = firstRetry ?? FirstRetry;
            this.send = send;
            Transport = transportName;
            Directory.CreateDirectory(outbox);
            pending = PendingFiles().Count;
            if (send == null) return;
            thread = new Thread(Run) { IsBackground = true, Name = "Delivery", Priority = ThreadPriority.BelowNormal };
            thread.Start();
        }

        public string Transport { get; }
        public string SentFolder => Path.Combine(outbox, "sent");
        public string RejectedFolder => Path.Combine(outbox, "rejected");

        /// <summary>Packages not yet delivered (shown to staff, DESIGN.md 15).</summary>
        public int Pending => Volatile.Read(ref pending);

        /// <summary>Raised on the delivery thread when <see cref="Pending"/> changes.</summary>
        public event Action? Changed;

        /// <summary>Puts a package in the outbox (replacing an older revision) and wakes the sender.</summary>
        public void Enqueue(string attemptId, byte[] package)
        {
            DeliveryPaths.WriteAtomic(Path.Combine(outbox, AttemptPackage.FileName(attemptId)), package);
            lock (backoff) backoff.Remove(attemptId);
            Recount();
            wake.Set();
        }

        public List<string> PendingFiles() =>
            Directory.Exists(outbox) ? Directory.GetFiles(outbox, "*" + AttemptPackage.Extension).Where(f => DeliveryPaths.AttemptIdOf(f) != null).OrderBy(File.GetLastWriteTimeUtc).ToList() : new List<string>();

        /// <summary>Marks packages delivered by other means (copied to a USB stick).</summary>
        public void MarkSent(IEnumerable<string> files)
        {
            foreach (var f in files) MoveTo(f, SentFolder);
            Recount();
        }

        /// <summary>The wait after <paramref name="failures"/> failed tries: 2, 4, 8 ... 60 s.</summary>
        public static TimeSpan Backoff(int failures)
        {
            var seconds = FirstRetry.TotalSeconds * Math.Pow(2, Math.Max(0, failures - 1));
            return TimeSpan.FromSeconds(Math.Min(seconds, MaxRetry.TotalSeconds));
        }

        private void Run()
        {
            while (!stopping)
            {
                var next = TimeSpan.FromSeconds(5);
                foreach (var file in PendingFiles())
                {
                    if (stopping) return;
                    var id = DeliveryPaths.AttemptIdOf(file)!;
                    (DateTime Due, TimeSpan Wait) state;
                    lock (backoff) backoff.TryGetValue(id, out state);
                    if (state.Due > DateTime.UtcNow)
                    {
                        var left = state.Due - DateTime.UtcNow;
                        if (left < next) next = left;
                        continue;
                    }
                    DeliveryOutcome outcome;
                    try
                    {
                        outcome = send!(id, File.ReadAllBytes(file));
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("Delivering " + id + " by " + Transport + ": " + ex.Message);
                        outcome = DeliveryOutcome.Retry;
                    }
                    switch (outcome)
                    {
                        case DeliveryOutcome.Delivered:
                            MoveTo(file, SentFolder);
                            lock (backoff) backoff.Remove(id);
                            Log.Info("Result " + id + " delivered by " + Transport);
                            break;
                        case DeliveryOutcome.Rejected:
                            MoveTo(file, RejectedFolder);
                            lock (backoff) backoff.Remove(id);
                            break;
                        default:
                            var wait = state.Wait == TimeSpan.Zero ? firstRetry : TimeSpan.FromSeconds(Math.Min(state.Wait.TotalSeconds * 2, MaxRetry.TotalSeconds));
                            lock (backoff) backoff[id] = (DateTime.UtcNow + wait, wait);
                            if (wait < next) next = wait;
                            break;
                    }
                    Recount();
                }
                wake.WaitOne(next < TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200) : next);
            }
        }

        private void MoveTo(string file, string folder)
        {
            try
            {
                Directory.CreateDirectory(folder);
                var target = Path.Combine(folder, Path.GetFileName(file));
                if (File.Exists(target)) File.Delete(target);
                File.Move(file, target);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warn("Moving " + file + " to " + folder + ": " + ex.Message);
            }
        }

        private void Recount()
        {
            var now = PendingFiles().Count;
            if (Interlocked.Exchange(ref pending, now) != now) Changed?.Invoke();
        }

        public void Dispose()
        {
            stopping = true;
            wake.Set();
            thread?.Join(TimeSpan.FromSeconds(5));
        }
    }
}
