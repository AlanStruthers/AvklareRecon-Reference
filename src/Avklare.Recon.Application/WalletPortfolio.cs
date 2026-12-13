namespace Avklare.Recon.Application;

// These are declarations, never independently observed balances or financial eligibility.
public sealed record PortfolioActor(string UserId, string SessionStamp);
public sealed record OpeningDeclaration(string Currency, string? Issuer, string Quantity);
public sealed record WalletCommand(Guid OperationId, string Action, Guid WalletId, long ExpectedVersion,
    string Address, string Label, DateTime OpeningDate, IReadOnlyList<OpeningDeclaration> Balances);
public sealed record PortfolioWallet(Guid WalletId, string Address, string Label, string State,
    long Version, DateTime OpeningDate, string Balances, string BoundaryStatus);
public sealed record OpeningRevision(Guid WalletId, long Version, DateTime OpeningDate, string Balances,
    string ActorId, DateTime OccurredAtUtc, string Action);
public sealed record PortfolioSample(Guid SampleId, string Label, string Description);
public interface IWalletPortfolio
{
    Task<IReadOnlyList<PortfolioWallet>> ReadAsync(PortfolioActor actor, Guid? walletId = null, CancellationToken token = default);
    Task<IReadOnlyList<OpeningRevision>> RevisionsAsync(PortfolioActor actor, Guid walletId, CancellationToken token = default);
    Task<IReadOnlyList<PortfolioSample>> SamplesAsync(PortfolioActor actor, CancellationToken token = default);
    Task<PortfolioWallet> ExecuteAsync(PortfolioActor actor, WalletCommand command, CancellationToken token = default);
}
