using System;
using System.IO;
using System.Linq;
using System.Text;
using Smc.Core.Events;
using Smc.Core.Sealing;
using Xunit;

namespace Smc.Core.Tests
{
    /// <summary>
    /// No password at start (agreed 2026-11-11): event.unlock opens a sealed event; staff
    /// actions still need the password.
    /// </summary>
    public sealed class UnlockFileTests : IDisposable
    {
        private const string Password = "correct horse battery";
        private readonly string dir = Path.Combine(Path.GetTempPath(), "smc-unlock-" + Guid.NewGuid().ToString("N"));

        public UnlockFileTests() => Directory.CreateDirectory(dir);

        public void Dispose()
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }

        private string Prepare(bool openWithoutPassword = true, string id = "expo", string folder = "")
        {
            var r = new SealRequest
            {
                Settings = new EventConfig { EventId = id, Name = "Expo", Stages = { new StageConfig { Title = "Part 1" } } },
                Drawings = { Encoding.ASCII.GetBytes("%PDF drawing") },
                Keys = { Encoding.ASCII.GetBytes("SLDPRT key") },
                Metrics = { new KeyMetrics { MassG = 100, VolumeMm3 = 37000, Material = "6061 Alloy" } },
                Password = Password,
                Iterations = SealKeys.MinIterations,
                OpenWithoutPassword = openWithoutPassword,
            };
            return EventSealer.Write(Path.Combine(dir, folder), r, replace: true);
        }

        [Fact]
        public void APreparedEventOpensWithoutThePassword()
        {
            var ev = EventPackage.Load(Prepare());
            Assert.True(ev.HasUnlockFile);
            Assert.False(ev.IsUnlocked);
            Assert.True(ev.UnlockWithFile());
            Assert.True(ev.IsUnlocked);
            Assert.Equal("SLDPRT key", Encoding.ASCII.GetString(ev.ReadKey(0)));
            Assert.Equal("%PDF drawing", Encoding.ASCII.GetString(ev.ReadDrawing(0)));
            Assert.NotEmpty(ev.NetworkKey);
        }

        [Fact]
        public void StaffActionsStillNeedThePassword()
        {
            var folder = Prepare();
            var ev = EventPackage.Load(folder);
            Assert.True(ev.UnlockWithFile());
            Assert.False(ev.CheckPassword(""));
            Assert.False(ev.CheckPassword("wrong password"));
            Assert.True(ev.CheckPassword(Password));
            // The file holds the file keys only: nothing in it matches the password check.
            var text = File.ReadAllText(Path.Combine(folder, EventPackage.UnlockFileName));
            Assert.DoesNotContain(Password, text);
            Assert.DoesNotContain(ev.Config.AdminPasswordCheck, text);
        }

        [Fact]
        public void AskingForThePasswordWritesNoFile()
        {
            var ev = EventPackage.Load(Prepare(openWithoutPassword: false));
            Assert.False(ev.HasUnlockFile);
            Assert.False(ev.UnlockWithFile());
            Assert.True(ev.Unlock(Password));
        }

        [Fact]
        public void TheAdminPanelCanTurnItOnAndOff()
        {
            var folder = Prepare(openWithoutPassword: false);
            var ev = EventPackage.Load(folder);
            Assert.True(ev.Unlock(Password));
            ev.SaveUnlockFile();
            Assert.True(EventPackage.Load(folder).UnlockWithFile());
            ev.DeleteUnlockFile();
            Assert.False(EventPackage.Load(folder).HasUnlockFile);
            Assert.False(EventPackage.Load(folder).UnlockWithFile());
        }

        [Fact]
        public void AnUnlockFileFromAnotherPreparationDoesntOpenIt()
        {
            var first = Prepare(folder: "a");
            var second = Prepare(folder: "b"); // the same event ID, sealed again: other keys
            File.Copy(Path.Combine(first, EventPackage.UnlockFileName), Path.Combine(second, EventPackage.UnlockFileName), overwrite: true);
            var ev = EventPackage.Load(second);
            Assert.False(ev.UnlockWithFile());
            Assert.False(ev.IsUnlocked);
            Assert.True(ev.Unlock(Password));
        }

        [Fact]
        public void ATamperedEventIsStillCaught()
        {
            var folder = Prepare();
            var key = Directory.GetFiles(folder, "*.key.sealed").Single();
            var bytes = File.ReadAllBytes(key);
            bytes[bytes.Length / 2] ^= 0xFF;
            File.WriteAllBytes(key, bytes);
            Assert.Throws<SealException>(() => EventPackage.Load(folder).UnlockWithFile());
        }
    }
}
