using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Avklare.Recon.Core;

/// <summary>A signed base-ten quantity with up to 128 fractional places and arbitrary integer magnitude.</summary>
public readonly partial struct ExactQuantity : IEquatable<ExactQuantity>
{
    public const int MaxScale = 128;
    public const int MaxInputExponent = 256;

    private static readonly BigInteger ScaleFactor = BigInteger.Pow(10, MaxScale);
    private readonly BigInteger _units;

    private ExactQuantity(BigInteger units) => _units = units;

    /// <summary>Parses invariant decimal and exponent notation. Unrepresentable values throw OverflowException.</summary>
    public static ExactQuantity Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var match = QuantityPattern().Match(text);
        if (!match.Success)
            throw new FormatException("Expected a signed decimal quantity with an optional base-ten exponent.");

        var fraction = match.Groups["fraction"].Value;
        var exponent = 0;
        var exponentGroup = match.Groups["exponent"];
        if (exponentGroup.Success &&
            (!int.TryParse(exponentGroup.ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent) ||
                exponent is < -MaxInputExponent or > MaxInputExponent))
            throw new OverflowException("The quantity exponent is outside the supported range.");

        var digits = match.Groups["integer"].Value + fraction;
        var significand = BigInteger.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
        if (match.Groups["sign"].Value == "-")
            significand = -significand;

        var shift = (long)MaxScale + exponent - fraction.Length;
        if (shift >= 0)
            return new ExactQuantity(significand * BigInteger.Pow(10, (int)shift));

        if (significand.IsZero)
            return default;

        // Remove only provably insignificant zeros. This also bounds work for very long fractions
        // without constructing a divisor proportional to the unsupported precision.
        var discarded = -shift;
        var significantEnd = digits.TrimEnd('0').Length;
        if (discarded > digits.Length - significantEnd)
            throw new OverflowException("The quantity requires more than 128 fractional places.");

        return new ExactQuantity(significand / BigInteger.Pow(10, (int)discarded));
    }

    public static ExactQuantity FromScaledInteger(BigInteger value, int scale)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(scale);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(scale, MaxScale);
        return new ExactQuantity(value * BigInteger.Pow(10, MaxScale - scale));
    }

    public BigInteger ToScaledInteger(int scale)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(scale);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(scale, MaxScale);
        var value = BigInteger.DivRem(_units, BigInteger.Pow(10, MaxScale - scale), out var remainder);
        if (!remainder.IsZero)
            throw new OverflowException("The requested unit cannot represent this quantity exactly.");

        return value;
    }

    public static ExactQuantity operator +(ExactQuantity left, ExactQuantity right) => new(left._units + right._units);
    public static ExactQuantity operator -(ExactQuantity left, ExactQuantity right) => new(left._units - right._units);
    public static bool operator ==(ExactQuantity left, ExactQuantity right) => left.Equals(right);
    public static bool operator !=(ExactQuantity left, ExactQuantity right) => !left.Equals(right);
    public bool Equals(ExactQuantity other) => _units.Equals(other._units);
    public override bool Equals(object? obj) => obj is ExactQuantity other && Equals(other);
    public override int GetHashCode() => _units.GetHashCode();

    public override string ToString()
    {
        var whole = BigInteger.DivRem(BigInteger.Abs(_units), ScaleFactor, out var fraction);
        var text = whole.ToString(CultureInfo.InvariantCulture);
        if (!fraction.IsZero)
            text += "." + fraction.ToString(CultureInfo.InvariantCulture).PadLeft(MaxScale, '0').TrimEnd('0');

        return _units.Sign < 0 ? "-" + text : text;
    }

    [GeneratedRegex(@"\A(?<sign>[+-]?)(?<integer>[0-9]+)(?:\.(?<fraction>[0-9]+))?(?:[eE](?<exponent>[+-]?[0-9]+))?\z", RegexOptions.NonBacktracking)]
    private static partial Regex QuantityPattern();
}
