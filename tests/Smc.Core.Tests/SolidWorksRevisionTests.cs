using Smc.Core;
using Xunit;

namespace Smc.Core.Tests
{
    public class SolidWorksRevisionTests
    {
        [Theory]
        [InlineData("34.3.2", 2026, 3, 2, "SOLIDWORKS 2026 SP3.2")]
        [InlineData("28.0.0", 2020, 0, 0, "SOLIDWORKS 2020 SP0.0")]
        [InlineData("32.5.0", 2024, 5, 0, "SOLIDWORKS 2024 SP5.0")]
        [InlineData("30", 2022, 0, 0, "SOLIDWORKS 2022 SP0.0")]
        public void Parses(string text, int year, int sp, int minor, string display)
        {
            Assert.True(SolidWorksRevision.TryParse(text, out var rev));
            Assert.NotNull(rev);
            Assert.Equal(year, rev!.Year);
            Assert.Equal(sp, rev.ServicePack);
            Assert.Equal(minor, rev.Minor);
            Assert.Equal(display, rev.ToString());
        }

        [Theory]
        [InlineData("29.5.0", false)] // 2021
        [InlineData("30.0.0", true)]  // 2022
        [InlineData("34.3.2", true)]  // 2026
        public void SupportsSolidWorks2022AndNewer(string text, bool supported)
        {
            Assert.True(SolidWorksRevision.TryParse(text, out var rev));
            Assert.Equal(supported, rev!.IsSupported);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("abc")]
        [InlineData("34.x.2")]
        [InlineData("-1.0.0")]
        [InlineData("0.1.0")]
        public void RejectsGarbage(string? text)
        {
            Assert.False(SolidWorksRevision.TryParse(text, out var rev));
            Assert.Null(rev);
        }
    }
}
