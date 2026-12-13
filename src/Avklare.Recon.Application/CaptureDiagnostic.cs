using Avklare.Recon.Core;

namespace Avklare.Recon.Application;

// Read-only projection of existing sealed evidence. No synthetic observations are filled in.
public sealed record DiagnosticRaw(string Raw);
public sealed record DiagnosticCapturedRecord(string Id, long Ledger, string Raw);
public sealed record DiagnosticObservation(Guid ObservationId, long Ledger, string Quantity, string EvidenceId);
public sealed record DiagnosticBalanceSnapshot(string Status, int Reasons, string MovementTotal,
    string? CalculatedClosing, string? Difference)
{
    public static DiagnosticBalanceSnapshot From(BalanceAssessment balance) => new(balance.Status.ToString(),
        (int)balance.Reasons, balance.CapturedMovementTotal.ToString(), balance.CalculatedClosing?.ToString(),
        balance.Difference?.ToString());
}
public sealed record DiagnosticCaptureInput(Guid ReconciliationId, Guid RunId, string Source, string Network,
    string Account, string Currency, string? Issuer, long First, long Last, int State,
    DiagnosticObservation? Opening, DiagnosticObservation? Closing, string? OpeningPayload, string? ClosingPayload,
    DiagnosticRaw[] Pages, DiagnosticCapturedRecord[] Records, BindingMovement[] Movements,
    DiagnosticBalanceSnapshot? ReconciliationBalance = null);
public sealed record DiagnosticAsset(Guid ReconciliationId, Guid RunId, string Currency, string? Issuer,
    DiagnosticObservation? Opening, DiagnosticObservation? Closing, string Membership, string Movements,
    string Balance, string BalanceAnchors, string MovementTotal, string? CalculatedClosing, string? Difference,
    bool OpeningUsable, bool ClosingUsable, string BalanceEvidence, int BalanceReasons);
public sealed record DiagnosticFinancialMovement(string RecordId, string Currency, string? Issuer,
    string Component, string Quantity);
public sealed record CaptureDiagnostic(int Version, string Kind, string Network, string Account, long First, long Last,
    BindingHeader[] Headers, BindingRecord[] Records, DiagnosticFinancialMovement[] Movements,
    DiagnosticAsset[] Assets, string FinancialBinding, string HistoryCompleteness, string SourceTrust,
    string TransactionRoots, string BalanceCorroboration, string[] Unresolved, string DecoderSha256,
    string Model, string DependencyLock)
{
    public const string Contract = "capture-diagnostic-v3";
}
