using Smc.Core;
using Xunit;

namespace Smc.Core.Tests
{
    public class ContactKeyTests
    {
        [Theory]
        [InlineData("jane@example.com", "email:jane@example.com")]
        [InlineData("  Jane.Doe@Example.COM ", "email:jane.doe@example.com")]
        [InlineData("(555) 123-4567", "phone:5551234567")]
        [InlineData("+1 555 123 4567", "phone:5551234567")]
        [InlineData("1-555-123-4567", "phone:5551234567")]
        [InlineData("555.123.4567", "phone:5551234567")]
        [InlineData("+44 7700 900123", "phone:447700900123")]
        public void Normalizes(string input, string expected)
        {
            Assert.True(ContactKey.TryNormalize(input, out var key, out var error), error);
            Assert.Equal(expected, key);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("jane@")]
        [InlineData("jane@example")]
        [InlineData("jane doe@example.com")]
        [InlineData("12345")]
        [InlineData("555-CALL-NOW")]
        [InlineData("1234567890123456")]
        public void Rejects(string? input)
        {
            Assert.False(ContactKey.TryNormalize(input, out var key, out var error));
            Assert.Equal("", key);
            Assert.NotEqual("", error);
        }

        [Fact]
        public void SameNumberTypedTwoWaysGivesSameKey()
        {
            ContactKey.TryNormalize("(555) 123-4567", out var a, out _);
            ContactKey.TryNormalize("+15551234567", out var b, out _);
            Assert.Equal(a, b);
        }

        [Fact]
        public void HashIsStableHexAndSaltDependent()
        {
            var h1 = ContactKey.Hash("email:jane@example.com", "event-a");
            var h2 = ContactKey.Hash("email:jane@example.com", "event-a");
            var h3 = ContactKey.Hash("email:jane@example.com", "event-b");

            Assert.Equal(h1, h2);
            Assert.NotEqual(h1, h3);
            Assert.Equal(64, h1.Length);
            Assert.Matches("^[0-9a-f]{64}$", h1);
        }
    }
}
