using System;
using System.IO;
using System.Linq;
using System.Text;
using Smc.Core.Settings;
using Xunit;

namespace Smc.Core.Tests
{
    /// <summary>DESIGN.md 5.5: a participant's SolidWorks settings file is a stranger's file.</summary>
    public sealed class SldRegFileTests
    {
        private const string K = "[HKEY_CURRENT_USER\\Software\\SolidWorks\\SOLIDWORKS 2024\\";

        private static string File(params string[] lines) => "Windows Registry Editor Version 5.00\r\n\r\n" + string.Join("\r\n", lines) + "\r\n";

        [Fact]
        public void SettingsAreReadAndPointedAtThisStationsVersion()
        {
            var r = SldRegFile.Parse(File(
                "[HKEY_CURRENT_USER\\Software\\SolidWorks\\SOLIDWORKS 2024]",
                "\"Whole\"=dword:00000001",
                K + "User Interface\\Custom Accelerators]",
                "\"Sketch\\\\Line \\\"L\\\"\"=\"76\"",
                "@=\"default\"",
                "\"Flag\"=dword:ffffffff",
                "\"Blob\"=hex:01,02,\\",
                "  03,ff",
                "\"Path\"=hex(2):25,00,54,00,25,00,00,00",
                "\"Many\"=hex(7):61,00,00,00,62,00,00,00,00,00",
                "\"Big\"=hex(b):01,00,00,00,00,00,00,00",
                "; a comment",
                K + "Toolbars]",
                "\"Dir\"=\"C:\\\\Temp\\\\\""), 2026);

            Assert.Equal(2024, r.FileYear);
            Assert.All(r.Entries, e => Assert.StartsWith("Software\\SolidWorks\\SOLIDWORKS 2026\\", e.Key));
            var ui = r.Entries.Where(e => e.Key.EndsWith("Custom Accelerators")).ToDictionary(e => e.Name);
            Assert.Equal("76", ui["Sketch\\Line \"L\""].Data);
            Assert.Equal("default", ui[""].Data);
            Assert.Equal(-1, ui["Flag"].Data);
            Assert.Equal(RegKind.DWord, ui["Flag"].Kind);
            Assert.Equal(new byte[] { 1, 2, 3, 255 }, (byte[])ui["Blob"].Data);
            Assert.Equal(RegKind.ExpandString, ui["Path"].Kind);
            Assert.Equal("%T%", ui["Path"].Data);
            Assert.Equal(new[] { "a", "b" }, (string[])ui["Many"].Data);
            Assert.Equal(1L, ui["Big"].Data);
            Assert.Equal("C:\\Temp\\", r.Entries.Single(e => e.Name == "Dir").Data); // a string ending in a backslash isn't a continuation
            Assert.DoesNotContain(r.Entries, e => e.Name == "Whole"); // nothing directly on the version key
        }

        [Fact]
        public void OnlySolidWorksOwnSettingsAreTaken()
        {
            var r = SldRegFile.Parse(File(
                K + "Toolbars]", "\"Keep\"=dword:00000001",
                "[HKEY_CURRENT_USER\\Software\\Microsoft\\Windows\\CurrentVersion\\Run]", "\"Evil\"=\"calc.exe\"",
                "[HKEY_LOCAL_MACHINE\\SOFTWARE\\SolidWorks\\SOLIDWORKS 2024\\Toolbars]", "\"Machine\"=dword:00000001",
                "[HKEY_CURRENT_USER\\Software\\SolidWorks\\AddInsStartup\\{11111111-1111-1111-1111-111111111111}]", "@=dword:00000001",
                "[HKEY_CURRENT_USER\\Software\\SolidWorks\\SOLIDWORKS 2024\\..\\..\\Microsoft]", "\"Up\"=\"x\"",
                "[-HKEY_CURRENT_USER\\Software\\SolidWorks\\SOLIDWORKS 2024\\Toolbars]",
                K + "Toolbars]", "\"Gone\"=-", "\"Odd\"=hex(6):00"), 2026);
            Assert.Equal(new[] { "Keep" }, r.Entries.Select(e => e.Name));
            Assert.True(r.Skipped >= 5);
        }

        [Theory]
        [InlineData("Document Templates")]
        [InlineData("ExtReferences")]
        [InlineData("Recent File List")]
        [InlineData("User Defined Macros")]
        [InlineData("Security")]
        public void WhatCouldReachOutsideTheContestIsLeftOut(string sub)
        {
            var r = SldRegFile.Parse(File(K + "General]", "\"Ok\"=dword:00000001", K + sub + "]", "\"X\"=\"y\"", K + sub + "\\Deeper]", "\"X\"=\"y\""), 2026);
            Assert.Equal("Ok", Assert.Single(r.Entries).Name);
            Assert.Equal(2, r.Skipped);
        }

        [Fact]
        public void FilesThatCantBeUsedSaySo()
        {
            Assert.Contains("isn't a SolidWorks settings file", Assert.Throws<InvalidDataException>(() => SldRegFile.Parse("MZ\0\0binary", 2026)).Message);
            Assert.Contains("newer than this station's", Assert.Throws<InvalidDataException>(() => SldRegFile.Parse(File(K.Replace("2024", "2027") + "General]", "\"A\"=dword:00000001"), 2026)).Message);
            Assert.Contains("no SolidWorks settings", Assert.Throws<InvalidDataException>(() => SldRegFile.Parse(File("[HKEY_CURRENT_USER\\Software\\Other]", "\"A\"=\"b\""), 2026)).Message);
            Assert.Contains("no settings this station can load", Assert.Throws<InvalidDataException>(() => SldRegFile.Parse(File(K + "Security]", "\"A\"=\"b\""), 2026)).Message);
        }

        [Fact]
        public void TheWizardsUtf16FilesLoad()
        {
            var path = Path.Combine(Path.GetTempPath(), "smc-sldreg-" + Guid.NewGuid().ToString("N") + ".sldreg");
            try
            {
                System.IO.File.WriteAllText(path, File(K + "General]", "\"Größe\"=\"ü\""), Encoding.Unicode);
                var e = Assert.Single(SldRegFile.Load(path, 2024).Entries);
                Assert.Equal("Größe", e.Name);
                Assert.Equal("ü", e.Data);
            }
            finally
            {
                System.IO.File.Delete(path);
            }
        }
    }
}
