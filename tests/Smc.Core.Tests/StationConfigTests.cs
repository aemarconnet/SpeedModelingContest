using System;
using System.IO;
using Newtonsoft.Json.Linq;
using Smc.Core.Events;
using Xunit;

namespace Smc.Core.Tests
{
    /// <summary>One folder copied to every PC (agreed 2026-11-11): IDs follow the PC, stations find the host.</summary>
    public sealed class StationConfigTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "smc-station-config-" + Guid.NewGuid().ToString("N"));
        private readonly string? pcBefore = Environment.GetEnvironmentVariable("SMC_PC_NAME");

        public StationConfigTests()
        {
            Directory.CreateDirectory(dir);
            OnPc("PC-ONE");
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("SMC_PC_NAME", pcBefore);
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }

        private static void OnPc(string name) => Environment.SetEnvironmentVariable("SMC_PC_NAME", name);

        private StationConfig Reload() => StationConfig.Load(dir)!;

        [Fact]
        public void ANewStationIsNamedAfterItsPc()
        {
            new StationConfig { Event = "events\\x" }.Save(dir);
            Assert.Equal("PC-ONE", Reload().StationId);
            Assert.True(Reload().StationIdIsAuto);
            Assert.Equal("", (string)JObject.Parse(File.ReadAllText(Path.Combine(dir, StationConfig.FileName)))["StationId"]!);

            OnPc("PC-TWO"); // the same folder, copied
            Assert.Equal("PC-TWO", Reload().StationId);
        }

        [Fact]
        public void ATypedIdStaysOnItsPcOnly()
        {
            var s = new StationConfig();
            s.SetStationId("Front desk");
            s.Save(dir);
            Assert.Equal("Front desk", Reload().StationId);
            Assert.False(Reload().StationIdIsAuto);

            OnPc("PC-TWO"); // copied: the typed ID was for PC-ONE
            Assert.Equal("PC-TWO", Reload().StationId);
            Assert.True(Reload().IsThisStation("Front desk")); // its own earlier results still count as its own
        }

        [Fact]
        public void BlankOrThePcsOwnNameMeansAutomatic()
        {
            var s = new StationConfig();
            s.SetStationId("pc-one");
            Assert.True(s.StationIdIsAuto);
            s.SetStationId("  ");
            Assert.True(s.StationIdIsAuto);
            Assert.Equal("PC-ONE", s.StationId);
        }

        [Fact]
        public void OldFilesWithS1OrHostFollowThePc()
        {
            File.WriteAllText(Path.Combine(dir, StationConfig.FileName), "{ \"Role\": \"station\", \"StationId\": \"S1\", \"Event\": \"events\\\\x\" }");
            Assert.Equal("PC-ONE", Reload().StationId);
            Assert.True(Reload().IsThisStation("S1"));
            File.WriteAllText(Path.Combine(dir, StationConfig.FileName), "{ \"Role\": \"host\", \"StationId\": \"HOST\" }");
            Assert.Equal("PC-ONE", Reload().StationId);
        }

        [Fact]
        public void ServerModeWithNoAddressFindsTheHost()
        {
            var s = new StationConfig();
            Assert.False(s.Delivery.FindsHost); // local by default
            s.Delivery.Mode = DeliveryConfig.Server;
            Assert.True(s.Delivery.FindsHost);
            s.Delivery.ServerUrl = "http://10.0.0.5:8765";
            Assert.False(s.Delivery.FindsHost);
        }
    }
}
