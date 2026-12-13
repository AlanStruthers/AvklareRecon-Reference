using System.Numerics;
using Xunit;

namespace Avklare.Recon.Core.Tests;

public sealed class ExactQuantityTests
{
    [Fact]
    public void NativeQuantityRoundTripsThroughDrops()
    {
        var quantity = ExactQuantity.FromScaledInteger(1, 6);

        Assert.Equal("0.000001", quantity.ToString());
        Assert.Equal(quantity, ExactQuantity.Parse("0.000001"));
        Assert.Equal(BigInteger.One, quantity.ToScaledInteger(6));
        Assert.Throws<OverflowException>(() => ExactQuantity.Parse("0.0000011").ToScaledInteger(6));
    }

    [Theory]
    [InlineData("1e-30", "0.000000000000000000000000000001")]
    [InlineData("-125E-2", "-1.25")]
    [InlineData("1250000000000000000000000000000000000000000000000000000000", "1250000000000000000000000000000000000000000000000000000000")]
    [InlineData("-0.0000", "0")]
    public void DecimalAndExponentTextRoundTripExactly(string text, string expected)
    {
        var quantity = ExactQuantity.Parse(text);

        Assert.Equal(expected, quantity.ToString());
        Assert.Equal(quantity, ExactQuantity.Parse(expected));
    }

    [Fact]
    public void ExactArithmeticRetainsSmallMovementBesideLargeBalance()
    {
        var opening = ExactQuantity.Parse("1e100");
        var movement = ExactQuantity.Parse("1e-128");
        Assert.Equal(movement, opening + movement - opening);
        Assert.Equal(movement, ExactQuantity.Parse("100e-130"));
    }

    [Theory]
    [InlineData("1e-129")]
    [InlineData("1e257")]
    [InlineData("1e-257")]
    [InlineData("1e9999999999")]
    [InlineData("1.1e-128")]
    public void UnsupportedPrecisionOrExponentFailsExplicitly(string text) =>
        Assert.Throws<OverflowException>(() => ExactQuantity.Parse(text));

    [Theory]
    [InlineData("1,25")]
    [InlineData("NaN")]
    [InlineData("1e")]
    [InlineData("1\n")]
    public void InvalidQuantityTextIsRejected(string text) =>
        Assert.Throws<FormatException>(() => ExactQuantity.Parse(text));
}
