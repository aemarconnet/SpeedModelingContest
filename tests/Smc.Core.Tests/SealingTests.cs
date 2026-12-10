using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Smc.Core.Attempts;
using Smc.Core.Events;
using Smc.Core.Sealing;
using Xunit;

namespace Smc.Core.Tests
{
    public sealed class SealingTests : IDisposable
    {
        private const string Password = "correct horse battery";
        private const int FastIterations = SealKeys.MinIterations; // keeps the tests quick
        private readonly string dir = Path.Combine(Path.GetTempPath(), "smc-seal-tests-" + Guid.NewGuid().ToString("N"));

        public SealingTests() => Directory.CreateDirectory(dir);

        public void Dispose()
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }

        private static SealKeys Keys(string password = Password) => SealKeys.Derive(password, new byte[16], FastIterations);

        [Fact]
        public void SealedBytesRoundTrip()
        {
            var plain = Encoding.UTF8.GetBytes("%PDF-1.7 the drawing");
            var sealedBytes = Seal.Close(Keys(), "expo/drawing/1", plain);
            Assert.Equal("SMCSEAL1", Encoding.ASCII.GetString(sealedBytes, 0, 8));
            Assert.Equal(plain, Seal.Open(Keys(), "expo/drawing/1", sealedBytes));
            Assert.NotEqual(Seal.Close(Keys(), "expo/drawing/1", plain), sealedBytes); // fresh IV every time
        }

        [Theory]
        [InlineData(0)]    // magic
        [InlineData(10)]   // IV
        [InlineData(30)]   // ciphertext
        [InlineData(-1)]   // tag
        public void AnyChangedByteIsDetected(int offset)
        {
            var sealedBytes = Seal.Close(Keys(), "expo/key/1", new byte[100]);
            sealedBytes[offset >= 0 ? offset : sealedBytes.Length - 1] ^= 1;
            Assert.Throws<SealException>(() => Seal.Open(Keys(), "expo/key/1", sealedBytes));
        }

        [Fact]
        public void TheWrongPasswordOrLabelIsRefused()
        {
            var sealedBytes = Seal.Close(Keys(), "expo/key/1", new byte[100]);
            Assert.Throws<SealException>(() => Seal.Open(Keys("wrong password"), "expo/key/1", sealedBytes));
            Assert.Throws<SealException>(() => Seal.Open(Keys(), "expo/key/2", sealedBytes)); // Part 2's key slot
            Assert.Throws<SealException>(() => Seal.Open(Keys(), "other/key/1", sealedBytes)); // another event
        }

        [Fact]
        public void PasswordCheckMatchesOnlyItsPassword()
        {
            var check = Keys().Check;
            Assert.True(Keys().Matches(check));
            Assert.False(Keys("Correct horse battery").Matches(check));
            Assert.False(Keys().Matches("not base64!"));
        }

        private SealRequest Request(int stages = 2)
        {
            var settings = new EventConfig
            {
                EventId = "expo-2026",
                Name = "Expo",
                TimeLimitSec = 600,
                BrainstormSec = 120,
                Stages = Enumerable.Range(1, stages).Select(i => new StageConfig { Title = "Part " + i, MaterialHint = "6061 Alloy" }).ToList(),
            };
            return new SealRequest
            {
                Settings = settings,
                Drawings = Enumerable.Range(1, stages).Select(i => Encoding.ASCII.GetBytes("%PDF drawing " + i)).ToList(),
                Keys = Enumerable.Range(1, stages).Select(i => Encoding.ASCII.GetBytes("SLDPRT key " + i)).ToList(),
                Metrics = Enumerable.Range(1, stages).Select(i => new KeyMetrics { MassG = 100 * i, VolumeMm3 = 37000 * i, Material = "6061 Alloy" }).ToList(),
                Password = Password,
                Iterations = FastIterations,
                PreparedWith = "tests",
            };
        }

        [Fact]
        public void SealedEventUnlocksOnlyWithItsPasswordAndReadsBack()
        {
            var folder = EventSealer.Write(dir, Request(), replace: false);
            Assert.Equal(Path.Combine(dir, "expo-2026"), folder);
            Assert.False(Directory.Exists(folder + ".preparing"));

            var json = File.ReadAllText(Path.Combine(folder, EventConfig.FileName));
            Assert.Contains("stage1.pdf.sealed", json);
            Assert.DoesNotContain("%PDF", string.Concat(Directory.GetFiles(folder).Select(File.ReadAllText))); // nothing in clear

            var package = EventPackage.Load(folder);
            Assert.True(package.IsSealed);
            Assert.False(package.IsUnlocked);
            Assert.Throws<InvalidOperationException>(() => package.ReadDrawing(0));
            Assert.False(package.Unlock("not the password"));
            Assert.True(package.Unlock(Password));
            Assert.Equal("%PDF drawing 2", Encoding.ASCII.GetString(package.ReadDrawing(1)));
            Assert.Equal("SLDPRT key 1", Encoding.ASCII.GetString(package.ReadKey(0)));
            Assert.Equal(200, package.Secrets!.Stages[1].MassG);
            Assert.Equal(32, Convert.FromBase64String(package.Secrets.NetworkKey).Length);
            Assert.True(package.CheckPassword(Password));
            Assert.False(package.CheckPassword(Password.ToUpperInvariant()));
        }

        [Fact]
        public void EditingTheRulesAfterSealingIsCaught()
        {
            var folder = EventSealer.Write(dir, Request(), replace: false);
            var config = EventConfig.Load(folder);
            config.TimeLimitSec = 0;
            config.Tiers.T2ErrPct = 5;
            config.Save(folder);

            var ex = Assert.Throws<SealException>(() => EventPackage.Load(folder).Unlock(Password));
            Assert.Contains("TimeLimitSec", ex.Message);
            Assert.Contains("Tiers", ex.Message);
        }

        [Fact]
        public void SwappedPartFilesAreCaught()
        {
            var folder = EventSealer.Write(dir, Request(), replace: false);
            var k1 = Path.Combine(folder, "stage1.key.sealed");
            var k2 = Path.Combine(folder, "stage2.key.sealed");
            var one = File.ReadAllBytes(k1);
            File.WriteAllBytes(k1, File.ReadAllBytes(k2));
            File.WriteAllBytes(k2, one);
            Assert.Throws<SealException>(() => EventPackage.Load(folder).Unlock(Password));
        }

        [Fact]
        public void AnEventFolderIsReplacedOnlyWhenAskedAndNeverDeleted()
        {
            EventSealer.Write(dir, Request(), replace: false);
            Assert.Throws<IOException>(() => EventSealer.Write(dir, Request(1), replace: false));
            var folder = EventSealer.Write(dir, Request(1), replace: true);
            Assert.Single(EventConfig.Load(folder).Stages);
            Assert.Single(Directory.GetDirectories(dir, "expo-2026" + EventSealer.ReplacedSuffix + "*"));
        }

        [Fact]
        public void ShortPasswordsAreRefused()
        {
            var r = Request();
            r.Password = "short";
            Assert.Throws<ArgumentException>(() => EventSealer.Write(dir, r, replace: false));
            Assert.False(Directory.Exists(Path.Combine(dir, "expo-2026")));
        }

        [Fact]
        public void SettingsAddedByANewerAppDontBreakAnOlderSeal()
        {
            const string sealedSettings = "{\"TimeLimitSec\":600,\"Tiers\":{\"T1ErrPct\":0.01}}";
            Assert.Empty(EventPackage.SettingsChanges(sealedSettings, "{\"TimeLimitSec\":600,\"NewThing\":true,\"Tiers\":{\"T1ErrPct\":0.01,\"T3\":1}}"));
            Assert.Equal(new[] { "Tiers" }, EventPackage.SettingsChanges(sealedSettings, "{\"TimeLimitSec\":600,\"Tiers\":{\"T1ErrPct\":0.5}}"));
        }

        [Fact]
        public void StaffCanTurnStationOptionsOffInASealedExam()
        {
            // The staff guide tells staff to change these three in event.json; that mustn't read as tampering (review 2026-12-10).
            var folder = EventSealer.Write(dir, Request(), replace: false);
            var file = Path.Combine(folder, EventConfig.FileName);
            var json = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(file));
            json["PersonalSettings"] = false;
            json["SettingsSetupSec"] = 0;
            json["ContestAddIns"] = false;
            json["FactorySettings"] = false;
            File.WriteAllText(file, json.ToString());
            var edited = EventPackage.Load(folder);
            Assert.True(edited.Unlock(Password));
            Assert.False(edited.Config.PersonalSettings);
            Assert.Equal(0, edited.Config.SettingsSetupSec);
            Assert.False(edited.Config.ContestAddIns);
            Assert.False(edited.Config.FactorySettings);
            Assert.True(new EventConfig().FactorySettings); // on unless an event turns it off

            // Anything that changes a score is still refused.
            json["TimeLimitSec"] = 99999;
            File.WriteAllText(file, json.ToString());
            var ex = Assert.Throws<SealException>(() => EventPackage.Load(folder).Unlock(Password));
            Assert.Contains("TimeLimitSec", ex.Message);
        }

        [Fact]
        public void DecryptedKeysExistOnlyUntilDisposed()
        {
            var package = EventPackage.Load(EventSealer.Write(dir, Request(), replace: false));
            package.Unlock(Password);
            string folder;
            using (var keys = TempKeyFiles.Write(package))
            {
                Assert.Equal(2, keys.Paths.Count);
                Assert.Equal("SLDPRT key 2", File.ReadAllText(keys.Paths[1]));
                Assert.True(TempKeyFiles.IsKeyPath(keys.Paths[0]));
                Assert.DoesNotContain("key", Path.GetFileName(keys.Paths[0])); // random names
                folder = Path.GetDirectoryName(keys.Paths[0])!;
            }
            Assert.False(Directory.Exists(folder));
        }

        [Fact]
        public void PlainEventsReadTheirFilesDirectly()
        {
            File.WriteAllText(Path.Combine(dir, "part1.pdf"), "%PDF plain");
            File.WriteAllText(Path.Combine(dir, "key1.SLDPRT"), "k");
            new EventConfig { EventId = "plain", Stages = { new StageConfig { Drawing = "part1.pdf", Key = "key1.SLDPRT" } } }.Save(dir);
            var package = EventPackage.Load(dir);
            Assert.False(package.IsSealed);
            Assert.True(package.IsUnlocked);
            Assert.True(package.CheckPassword("anything"));
            Assert.Equal("%PDF plain", Encoding.ASCII.GetString(package.ReadDrawing(0)));
            using (var keys = TempKeyFiles.Write(package))
                Assert.Equal(Path.Combine(Path.GetFullPath(dir), "key1.SLDPRT"), keys.Paths[0]);
            Assert.True(File.Exists(Path.Combine(dir, "key1.SLDPRT"))); // a plain key is never deleted
        }

        [Fact]
        public void KeyMetricsCompareWithinATenthOfTierOne()
        {
            var prepared = new KeyMetrics { MassG = 100, VolumeMm3 = 37000, Material = "6061 Alloy" };
            Assert.Empty(KeyMetrics.Compare(prepared, new KeyMetrics { MassG = 100.0005, VolumeMm3 = 37000.1, Material = "6061 alloy" }));
            var problems = KeyMetrics.Compare(prepared, new KeyMetrics { MassG = 100, VolumeMm3 = 37010, Material = "1060 Alloy" });
            Assert.Equal(2, problems.Count);
        }

        [Fact]
        public void EventIdsComeFromNames()
        {
            Assert.Equal("expo-2026", EventConfig.IdFrom("  Expo 2026! "));
            Assert.Equal("model-mania-day-2", EventConfig.IdFrom("Model Mania -- Day 2"));
        }
    }

    public sealed class IntegrityCheckTests
    {
        private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

        [Fact]
        public void FeaturesDatedBeforeTheStartAreFlaggedButTheTemplateIsNot()
        {
            var start = new DateTime(2026, 11, 20, 15, 2, 11, 204);
            var features = new List<FeatureEntry>
            {
                new FeatureEntry { Name = "Front Plane", Type = "RefPlane", Created = "1/5/2019 9:00:00 AM", Template = true },
                new FeatureEntry { Name = "Sketch1", Type = "ProfileFeature", Created = "11/20/2026 3:02:11 PM" },      // same second
                new FeatureEntry { Name = "Boss-Extrude1", Type = "Extrusion", Created = "11/20/2026 3:05:40 PM" },
                new FeatureEntry { Name = "Cut-Extrude1", Type = "ICE", Created = "11/19/2026 8:15:00 PM" },             // the night before
                new FeatureEntry { Name = "Fillet1", Type = "Fillet", Created = "not a date" },
            };
            var flags = IntegrityChecks.CreatedBeforeStart(features, start, Us, out var unreadable);
            Assert.Single(flags);
            Assert.Contains("Cut-Extrude1", flags[0]);
            Assert.Equal(1, unreadable);
        }

        [Fact]
        public void DatesAreReadInThePcsOwnFormat()
        {
            var de = CultureInfo.GetCultureInfo("de-DE");
            var start = new DateTime(2026, 11, 20, 15, 0, 0);
            var features = new[] { new FeatureEntry { Name = "Sketch1", Created = "19.11.2026 14:00:00" } };
            Assert.Single(IntegrityChecks.CreatedBeforeStart(features, start, de, out var unreadable));
            Assert.Equal(0, unreadable);
        }

        [Fact]
        public void OpeningContestFilesIsHardAndAnythingElseSoft()
        {
            var app = Path.Combine(Path.GetTempPath(), "smc-app");
            var (hard, soft) = IntegrityChecks.OpenedDocuments(new[]
            {
                Path.Combine(app, "data", "expo", "submissions", "Jane Doe - Expo Part 1.SLDPRT"),
                Path.Combine(Path.GetTempPath(), TempKeyFiles.Prefix + "ab12", "c0ffee.SLDPRT"),
                @"E:\my stuff\bracket.SLDPRT",
                @"e:\MY STUFF\bracket.SLDPRT", // same file
            }, app);
            Assert.Equal(2, hard.Count);
            Assert.Single(soft);
        }
    }
}
