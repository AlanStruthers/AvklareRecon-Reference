using System.Text;
using Avklare.Recon.Core;

namespace Avklare.Recon.Application;

public enum StatementEligibilityStatus { Eligible, InvalidEvidence, BalanceNotAgreed, InsufficientHistory }

public static class StatementEligibility
{
    private static readonly UnicodeEncoding StrictUnicode = new(false, false, true);

    public static void Validate(StatementRequest request)
    {
        var period = request.Period;
        var network = request.Scope.AccountAsset.Account.Network;
        if (request.OperationId == Guid.Empty || request.ReconciliationId == Guid.Empty ||
            request.Classification is not (StatementClassification.Verified or StatementClassification.Demonstration))
            throw new ArgumentException("Statement identity and classification are required.", nameof(request));
        if (period.Start.Offset != TimeSpan.Zero || period.End.Offset != TimeSpan.Zero ||
            period.Start >= period.End || period.StartEvidence.Network != network || period.EndEvidence.Network != network)
            throw new ArgumentException("Provide ordered UTC period boundaries and boundary evidence for the capture network.", nameof(request));
        var rendering = request.Rendering;
        if (rendering.Version != 1 || rendering.DecimalPlaces is < 0 or > ExactQuantity.MaxScale)
            throw new ArgumentException("Unsupported statement rendering inputs.", nameof(request));
        RequireText(rendering.AccountName);
        RequireText(rendering.AccountCode);
        RequireText(rendering.AssetCode);
        RequireText(period.StartEvidence.Value);
        RequireText(period.EndEvidence.Value);
        if (request.PredecessorId is { } predecessor)
        {
            if (predecessor == Guid.Empty || predecessor == request.OperationId)
                throw new ArgumentException("Invalid predecessor identity.", nameof(request));
            RequireText(request.ReplacementReason);
        }
        else if (request.ReplacementReason is not null)
            throw new ArgumentException("A replacement reason requires a predecessor.", nameof(request));

        static void RequireText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 256)
                throw new ArgumentException("Statement metadata must contain 1 to 256 UTF-16 code units.");
            StrictUnicode.GetByteCount(text);
        }
    }

    public static void ValidateEvidence(StatementRequest request, ReconciliationResult persisted)
    {
        switch (EvaluateEvidence(request, persisted))
        {
            case StatementEligibilityStatus.Eligible:
                return;
            case StatementEligibilityStatus.InsufficientHistory:
                throw new InvalidOperationException("History evidence is insufficient for the requested classification.");
            default:
                throw new InvalidOperationException("Statement requires successful capture and exact agreement with matching observations.");
        }
    }

    public static StatementEligibilityStatus EvaluateEvidence(StatementRequest request, ReconciliationResult persisted) =>
        EvaluateEvidence(request.Scope, request.Classification, persisted);

    public static StatementEligibilityStatus EvaluateEvidence(ReconciliationScope scope, StatementClassification classification,
        ReconciliationResult persisted)
    {
        var capture = persisted.Capture;
        var coverage = capture.Coverage;
        var calculated = Reconciliation.Calculate(capture, persisted.Balance.Opening, persisted.Balance.ObservedClosing);
        if (scope != capture.Scope || calculated.Balance != persisted.Balance ||
            calculated.Coverage != persisted.Coverage ||
            coverage is not { DurableCapture: VerificationStatus.Verified, PagesExhausted: true })
            return StatementEligibilityStatus.InvalidEvidence;
        if (calculated.Balance.Status != BalanceStatus.Agree)
            return StatementEligibilityStatus.BalanceNotAgreed;

        var eligible = calculated.Coverage.Status == CoverageStatus.Complete ||
            (classification == StatementClassification.Demonstration &&
             calculated.Coverage.Reasons == CoverageReason.SourceRecordSetUnverified &&
             coverage.RecordSetBasis is null && coverage.SourceRecordSet == VerificationStatus.Unknown);
        return eligible ? StatementEligibilityStatus.Eligible : StatementEligibilityStatus.InsufficientHistory;
    }
}
