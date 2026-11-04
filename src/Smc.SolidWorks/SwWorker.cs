using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Smc.SolidWorks
{
    /// <summary>
    /// The one STA thread that owns every SolidWorks COM object (DESIGN.md 2.2).
    /// SolidWorks calls block until its UI thread is free, and grading takes
    /// seconds, so they never run on the app's UI thread. The worker runs its
    /// own message pump, which COM needs to deliver SolidWorks events.
    /// </summary>
    public sealed class SwWorker : IDisposable
    {
        private readonly Thread thread;
        private readonly Dispatcher dispatcher;

        public SwWorker()
        {
            Dispatcher? created = null;
            using (var ready = new ManualResetEventSlim())
            {
                thread = new Thread(() =>
                {
                    created = Dispatcher.CurrentDispatcher;
                    ready.Set();
                    Dispatcher.Run();
                })
                {
                    IsBackground = true,
                    Name = "SolidWorks worker",
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                ready.Wait();
            }
            dispatcher = created!;
        }

        /// <summary>Queues work onto the worker thread; exceptions surface in the task.</summary>
        public Task<T> Run<T>(Func<T> work)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (dispatcher.HasShutdownStarted)
            {
                tcs.SetException(new ObjectDisposedException(nameof(SwWorker)));
                return tcs.Task;
            }
            dispatcher.BeginInvoke(new Action(() =>
            {
                try { tcs.SetResult(work()); }
                catch (Exception ex) { tcs.SetException(ex); }
            }));
            return tcs.Task;
        }

        public Task Run(Action work) => Run(() => { work(); return true; });

        public void Dispose()
        {
            if (!dispatcher.HasShutdownStarted) dispatcher.InvokeShutdown();
            thread.Join(TimeSpan.FromSeconds(5));
        }
    }
}
