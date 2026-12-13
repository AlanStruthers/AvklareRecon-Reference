namespace Avklare.Recon.Core;

public sealed record SourceNetworkId(string Source, string Network)
{
    public string Source { get; } = IdentityText.Require(Source, nameof(Source));
    public string Network { get; } = IdentityText.Require(Network, nameof(Network));
}

public sealed record AccountId(SourceNetworkId Network, string Value)
{
    public SourceNetworkId Network { get; } = Network ?? throw new ArgumentNullException(nameof(Network));
    public string Value { get; } = IdentityText.Require(Value, nameof(Value));
}

public sealed record AssetId
{
    private AssetId(SourceNetworkId network, string currency, string? issuer)
    {
        Network = network ?? throw new ArgumentNullException(nameof(network));
        Currency = IdentityText.Require(currency, nameof(currency));
        Issuer = issuer;
    }

    public SourceNetworkId Network { get; }
    public string Currency { get; }
    public string? Issuer { get; }
    public bool IsNative => Issuer is null;

    public static AssetId Native(SourceNetworkId network, string currency) => new(network, currency, null);

    public static AssetId Issued(SourceNetworkId network, string currency, string issuer) =>
        new(network, currency, IdentityText.Require(issuer, nameof(issuer)));
}

public sealed record AccountAsset
{
    public AccountAsset(AccountId account, AssetId asset)
    {
        Account = account ?? throw new ArgumentNullException(nameof(account));
        Asset = asset ?? throw new ArgumentNullException(nameof(asset));
        if (account.Network != asset.Network)
            throw new ArgumentException("Account and asset must belong to the same source network.", nameof(asset));
    }

    public AccountId Account { get; }
    public AssetId Asset { get; }
}

/// <summary>An inclusive movement range. Balance observations are taken after First - 1 and after Last.</summary>
public sealed record SequenceInterval
{
    public SequenceInterval(long first, long last)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(first, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(last, first);
        First = first;
        Last = last;
    }

    public long First { get; }
    public long Last { get; }
    public long OpeningBoundary => First - 1;
    public bool Contains(long sequence) => First <= sequence && sequence <= Last;
    public bool Contains(SequenceInterval interval) => Contains(interval.First) && Contains(interval.Last);
}

public sealed record ReconciliationScope(AccountAsset AccountAsset, SequenceInterval Interval)
{
    public AccountAsset AccountAsset { get; } = AccountAsset ?? throw new ArgumentNullException(nameof(AccountAsset));
    public SequenceInterval Interval { get; } = Interval ?? throw new ArgumentNullException(nameof(Interval));
}

public sealed record EvidenceId(SourceNetworkId Network, string Value)
{
    public SourceNetworkId Network { get; } = Network ?? throw new ArgumentNullException(nameof(Network));
    public string Value { get; } = IdentityText.Require(Value, nameof(Value));
}

public sealed record MovementId
{
    public MovementId(EvidenceId evidence, AccountAsset accountAsset, string component)
    {
        Evidence = evidence ?? throw new ArgumentNullException(nameof(evidence));
        AccountAsset = accountAsset ?? throw new ArgumentNullException(nameof(accountAsset));
        Component = IdentityText.Require(component, nameof(component));
        if (evidence.Network != accountAsset.Account.Network)
            throw new ArgumentException("Movement evidence must belong to the account's source network.", nameof(evidence));
    }

    public EvidenceId Evidence { get; }
    public AccountAsset AccountAsset { get; }
    public string Component { get; }
}

internal static class IdentityText
{
    internal static string Require(string value, string parameter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameter);
        return value;
    }
}
