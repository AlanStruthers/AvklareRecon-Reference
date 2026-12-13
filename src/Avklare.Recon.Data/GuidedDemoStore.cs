using Avklare.Recon.Application;

namespace Avklare.Recon.Data;

internal sealed record DemoFundingSnapshot(string FundingInputs, byte[] FundingHash, bool AlreadySealed);

internal sealed record DemoCaptureRow(Guid RunId, Guid FundingA, Guid FundingB, string FundingInputs,
    byte[] FundingHash, string Capture, byte[] CaptureHash, DateTime RecordedUtc);

internal interface IGuidedDemoStore
{
    Task<IReadOnlyList<DemoCaptureRow>> ReadDemoAsync(PortfolioActor actor, Guid? run, CancellationToken token);
    Task<DemoFundingSnapshot> PrepareDemoAsync(PortfolioActor actor, Guid run, Guid fundingA, Guid fundingB, Guid epoch,
        CancellationToken token);
    Task SealDemoAsync(PortfolioActor actor, Guid run, Guid fundingA, Guid fundingB, Guid epoch, byte[] fundingHash,
        string capture, CancellationToken token);
}

internal interface IManagedWalletOperations
{
    Task<IReadOnlyList<ManagedOperation>> ReadAsync(PortfolioActor actor, Guid? wallet, CancellationToken token);
    Task ReserveAsync(PortfolioActor actor, string action, Guid operation, Guid wallet, long? version, string? label,
        Guid? epoch, CancellationToken token, bool live = false);
}
