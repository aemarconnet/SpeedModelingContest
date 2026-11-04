using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Smc.Core
{
    /// <summary>
    /// Minimal append-only log: logs\smc-YYYYMMDD.log beside the exe
    /// (DESIGN.md 15). Never throws: logging must not take the app down.
    /// </summary>
    public static class Log
    {
        private static readonly object Gate = new object();
        private static string? folder;

        /// <summary>Defaults to a "logs" folder beside the executable.</summary>
        public static string Folder
        {
            get => folder ??= Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
            set => folder = value;
        }

        public static void Info(string message) => Write("INFO ", message);
        public static void Warn(string message) => Write("WARN ", message);
        public static void Error(string message, Exception? ex = null) =>
            Write("ERROR", ex == null ? message : message + Environment.NewLine + ex);

        private static void Write(string level, string message)
        {
            try
            {
                var now = DateTime.Now;
                var line = string.Format(CultureInfo.InvariantCulture, "{0:yyyy-MM-dd HH:mm:ss.fff} {1} [{2}] {3}{4}",
                    now, level, Thread.CurrentThread.ManagedThreadId, message, Environment.NewLine);
                lock (Gate)
                {
                    Directory.CreateDirectory(Folder);
                    File.AppendAllText(Path.Combine(Folder, "smc-" + now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log"),
                        line, Encoding.UTF8);
                }
            }
            catch
            {
                // Logging is best-effort.
            }
        }
    }
}
