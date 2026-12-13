namespace Avklare.Recon.Application;

public sealed record ManagedOperation(Guid OperationId, Guid WalletId, string State, string? Address,
    long? Version, string? Receipt, string? Observation, string? DeliveredDrops, string? FeeDrops, bool HasRetired, bool Live);

public sealed record ManagedJob(Guid OperationId, Guid WalletId, string OwnerId, string Kind,
    long Fence, string? Address, string? Generation, long? AnchorIndex, string? AnchorHash,
    string? AmountDrops, string? AcknowledgedHash);

public sealed record ManagedKeyContext(string OwnerId, Guid WalletId, string Address);

public interface IManagedKeyProtector
{
    byte[] Seal(ManagedKeyContext context, ReadOnlySpan<byte> seed);
    byte[] Open(ManagedKeyContext context, ReadOnlySpan<byte> envelope);
}

public interface IManagedWalletGenerator
{
    Task<(string Address, byte[] Seed)> GenerateAsync(CancellationToken token);
}

public sealed record FundingAnchor(string Generation, long Index, string Hash, string? Evidence = null);
public sealed record FundingReceipt(string Outcome, string? TransactionHash, string? Evidence = null);
public sealed record FundingObservation(string Outcome, string? TransactionHash = null, string? LedgerHash = null,
    long? LedgerIndex = null, string? Destination = null, string? Sender = null,
    string? DeliveredDrops = null, string? FeeDrops = null, string? Evidence = null);

public interface IManagedFundingTransport
{
    Task<FundingAnchor> PinAsync(string generation, string address, string amountDrops, CancellationToken token);
    Task<FundingReceipt> FundAsync(string address, string amountDrops, CancellationToken token);
}

public interface IManagedFundingObserver
{
    Task<FundingObservation> ObserveAsync(string address, FundingAnchor anchor, string? acknowledgedHash, CancellationToken token);
}
