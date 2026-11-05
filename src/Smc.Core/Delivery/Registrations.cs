using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace Smc.Core.Delivery
{
    /// <summary>
    /// "Once per person" across stations (DESIGN.md 10): registering reserves the contact's hash,
    /// cancelling before Start gives it back. The station also checks its own results first; when
    /// the shared registry can't be reached, those are all it goes by (agreed 2026-11-05).
    /// </summary>
    public interface IRegistrations
    {
        Task<Reservation> ReserveAsync(Registration r);

        Task ReleaseAsync(string contactHash, string attemptId);
    }

    /// <summary>One PC on its own (local mode): its own results are the whole registry.</summary>
    public sealed class LocalRegistrations : IRegistrations
    {
        public Task<Reservation> ReserveAsync(Registration r) => Task.FromResult(Reservation.Reserved);

        public Task ReleaseAsync(string contactHash, string attemptId) => Task.CompletedTask;
    }

    /// <summary>
    /// Shared-folder mode: registrations\&lt;hash&gt;.json, created with FileMode.CreateNew, which is
    /// atomic on a Windows share, so two stations can't both reserve one person. The file holds the
    /// attempt ID, station and time; no contact details.
    /// </summary>
    public sealed class SharedFolderRegistrations : IRegistrations
    {
        private readonly string folder;

        public SharedFolderRegistrations(string registrationsFolder)
        {
            folder = registrationsFolder;
        }

        public Task<Reservation> ReserveAsync(Registration r) => Task.Run(() => Reserve(r));

        public Reservation Reserve(Registration r)
        {
            var path = PathFor(r.ContactHash);
            try
            {
                Directory.CreateDirectory(folder);
                var record = new Registration { ContactHash = r.ContactHash, AttemptId = r.AttemptId, StationId = r.StationId, ReservedUtc = DateTime.UtcNow };
                var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(record, Formatting.Indented));
                using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    fs.Write(bytes, 0, bytes.Length);
                return Reservation.Reserved;
            }
            catch (IOException) when (File.Exists(path))
            {
                var holder = ReadHolder(path);
                return holder == r.AttemptId ? Reservation.Reserved : Reservation.Duplicate;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warn("Shared registrations at " + folder + " unreachable: " + ex.Message);
                return Reservation.Unreachable;
            }
        }

        public Task ReleaseAsync(string contactHash, string attemptId) => Task.Run(() =>
        {
            var path = PathFor(contactHash);
            try
            {
                if (File.Exists(path) && ReadHolder(path) == attemptId) File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Warn("Couldn't release a registration at " + folder + ": " + ex.Message);
            }
        });

        private string PathFor(string contactHash) => Path.Combine(folder, contactHash + ".json");

        // Another station may be writing it this instant: a few tries, then assume it's taken.
        private static string? ReadHolder(string path)
        {
            for (var i = 0; i < 5; i++)
            {
                try
                {
                    return JsonConvert.DeserializeObject<Registration>(File.ReadAllText(path))?.AttemptId;
                }
                catch (Exception ex) when (ex is IOException || ex is JsonException)
                {
                    System.Threading.Thread.Sleep(100);
                }
            }
            return null;
        }
    }

    /// <summary>Server mode: the host is the registry.</summary>
    public sealed class ServerRegistrations : IRegistrations
    {
        private readonly ServerClient client;

        public ServerRegistrations(ServerClient client)
        {
            this.client = client;
        }

        public Task<Reservation> ReserveAsync(Registration r) => client.ReserveAsync(r);

        public Task ReleaseAsync(string contactHash, string attemptId) => client.ReleaseAsync(attemptId);
    }

    /// <summary>
    /// USB mode: the contact hashes the host knew at the last sync (registry.json on the stick).
    /// Someone who competed elsewhere since then is caught when the results meet at the host.
    /// </summary>
    public sealed class UsbRegistrations : IRegistrations
    {
        private readonly Func<ISet<string>> known;

        public UsbRegistrations(Func<ISet<string>> knownHashes)
        {
            known = knownHashes;
        }

        public Task<Reservation> ReserveAsync(Registration r) =>
            Task.FromResult(known().Contains(r.ContactHash) ? Reservation.Duplicate : Reservation.Reserved);

        public Task ReleaseAsync(string contactHash, string attemptId) => Task.CompletedTask;
    }
}
