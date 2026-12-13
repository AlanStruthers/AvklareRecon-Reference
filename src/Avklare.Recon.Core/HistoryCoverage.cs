using System.Collections.Immutable;

namespace Avklare.Recon.Core;

public enum CoverageStatus
{
    Unknown,
    Incomplete,
    Complete
}

public enum VerificationStatus
{
    Unknown,
    Failed,
    Verified
}

/// <summary>References an independently established expected record set for the scope, such as a fixture manifest.
/// The reference must identify evidence for a record-set comparison beyond the advertised range and paged response.</summary>
public sealed record RecordSetVerificationBasis(ReconciliationScope Scope, EvidenceId Reference)
{
    public ReconciliationScope Scope { get; } = Scope ?? throw new ArgumentNullException(nameof(Scope));
    public EvidenceId Reference { get; } = Reference ?? throw new ArgumentNullException(nameof(Reference));
}

/// <summary>Findings and their provenance for one requested range. Page exhaustion and advertised range
/// cannot substitute for verification of the source record set or durable capture.</summary>
public sealed class CoverageEvidence
{
    public CoverageEvidence(
        ReconciliationScope scope,
        EvidenceId reference,
        SequenceInterval? advertisedInterval,
        bool pagesExhausted,
        VerificationStatus sourceRecordSet,
        VerificationStatus durableCapture,
        IEnumerable<SequenceInterval> knownGaps,
        RecordSetVerificationBasis? recordSetBasis = null)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        Reference = reference ?? throw new ArgumentNullException(nameof(reference));
        if (recordSetBasis is not null &&
            (recordSetBasis.Scope != scope || recordSetBasis.Reference.Network != scope.AccountAsset.Account.Network ||
                recordSetBasis.Reference == reference))
            throw new ArgumentException("The record-set basis must identify separate evidence for the same scope.", nameof(recordSetBasis));

        AdvertisedInterval = advertisedInterval;
        PagesExhausted = pagesExhausted;
        SourceRecordSet = sourceRecordSet == VerificationStatus.Verified && recordSetBasis is null
            ? VerificationStatus.Unknown
            : sourceRecordSet;
        RecordSetBasis = recordSetBasis;
        DurableCapture = durableCapture;
        KnownGaps = [.. knownGaps];
    }

    public ReconciliationScope Scope { get; }
    public EvidenceId Reference { get; }
    public SequenceInterval? AdvertisedInterval { get; }
    public bool PagesExhausted { get; }
    /// <summary>A positive record-set finding without a basis is represented as unknown.</summary>
    public VerificationStatus SourceRecordSet { get; }
    public RecordSetVerificationBasis? RecordSetBasis { get; }
    public VerificationStatus DurableCapture { get; }
    public ImmutableArray<SequenceInterval> KnownGaps { get; }
}

[Flags]
public enum CoverageReason
{
    None = 0,
    MissingEvidence = 1,
    MissingAdvertisedInterval = 2,
    AdvertisedIntervalDoesNotCoverRequest = 4,
    PageExhaustionUnconfirmed = 8,
    KnownHistoryGap = 16,
    SourceRecordSetUnverified = 32,
    SourceRecordsMissing = 64,
    DurableCaptureUnverified = 128,
    DurableCaptureIncomplete = 256
}

public sealed record CoverageAssessment(ReconciliationScope Scope, CoverageStatus Status, CoverageReason Reasons);

internal static class HistoryCoverage
{
    internal static CoverageAssessment Assess(CapturedHistory history)
    {
        var scope = history.Scope;
        var evidence = history.Coverage;
        if (evidence is null)
            return new(scope, CoverageStatus.Unknown, CoverageReason.MissingEvidence);

        var reasons = evidence.AdvertisedInterval switch
        {
            null => CoverageReason.MissingAdvertisedInterval,
            var interval when !interval.Contains(scope.Interval) => CoverageReason.AdvertisedIntervalDoesNotCoverRequest,
            _ => CoverageReason.None
        };
        if (!evidence.PagesExhausted)
            reasons |= CoverageReason.PageExhaustionUnconfirmed;
        if (!evidence.KnownGaps.IsEmpty)
            reasons |= CoverageReason.KnownHistoryGap;

        reasons |= evidence.SourceRecordSet switch
        {
            VerificationStatus.Verified => CoverageReason.None,
            VerificationStatus.Failed => CoverageReason.SourceRecordsMissing,
            _ => CoverageReason.SourceRecordSetUnverified
        };
        reasons |= evidence.DurableCapture switch
        {
            VerificationStatus.Verified => CoverageReason.None,
            VerificationStatus.Failed => CoverageReason.DurableCaptureIncomplete,
            _ => CoverageReason.DurableCaptureUnverified
        };

        const CoverageReason failures = CoverageReason.KnownHistoryGap | CoverageReason.SourceRecordsMissing |
            CoverageReason.DurableCaptureIncomplete;
        var status = reasons switch
        {
            CoverageReason.None => CoverageStatus.Complete,
            _ when (reasons & failures) != 0 => CoverageStatus.Incomplete,
            _ => CoverageStatus.Unknown
        };
        return new(scope, status, reasons);
    }
}
