namespace Avklare.Recon.Sources.Xrpl;

public sealed record XrplOperatorQualification(string Operator, string Backend, string Provenance);

public sealed record XrplHeaderObservation(string Endpoint, string Session, uint NetworkId,
    IReadOnlyList<XrplExperimentLedger> Headers);

public sealed record XrplHeaderTrustDecision(string Trust, string? Failure);

public static class XrplHeaderTrust
{
    public const string PublicPolicy = "xrpl-testnet-v1";

    // Public directory labels establish attribution. They do not qualify a backend.
    public static XrplOperatorQualification? PublicQualification(string endpoint) => endpoint switch
    {
        XrplTestnetTransport.RippleEndpoint or XrplTestnetTransport.HoneyclusterEndpoint or
            XrplTestnetTransport.LabsEndpoint => null,
        _ => throw new ArgumentException("Unexpected Testnet endpoint.", nameof(endpoint))
    };

    public static XrplHeaderTrustDecision Assess(uint first, uint last, IReadOnlyList<XrplHeaderObservation> observations,
        Func<string, XrplOperatorQualification?> qualify)
    {
        if (first < 2 || last < first || last - first >= XrplTestnetSession.MaxLedgers ||
            observations.Count is < 1 or > 2)
            return new("uncorroborated", "Invalid corroboration scope.");
        foreach (var observation in observations)
        {
            if (!observation.Session.StartsWith("testnet-1-session-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(observation.Session.AsSpan("testnet-1-session-".Length), "N", out _) ||
                observation.NetworkId != 1)
                return new("uncorroborated", "Wrong retained network or session.");
            if (observation.Headers.Count != last - first + 2)
                return new("uncorroborated", "A retained header range is incomplete.");
            for (var i = 0; i < observation.Headers.Count; i++)
                if (observation.Headers[i].Ledger != first - 1 + i ||
                    i > 0 && observation.Headers[i].ParentHash != observation.Headers[i - 1].Hash)
                    return new("uncorroborated", "A retained header chain is discontinuous.");
        }
        if (observations.Count == 1)
            return new("attested", null);
        var left = observations[0];
        var right = observations[1];
        if (left.Session == right.Session || left.Endpoint == right.Endpoint)
            return new("uncorroborated", "The observations do not identify separate endpoint sessions.");
        if (!left.Headers.SequenceEqual(right.Headers))
            return new("uncorroborated", "The endpoints disagree on the validated header chain.");

        var a = qualify(left.Endpoint);
        var b = qualify(right.Endpoint);
        if (!Independent(a, b))
            return new("uncorroborated", "Independent operator and backend provenance has not been established.");
        return new("corroborated", null);
    }

    private static bool IsQualified(XrplOperatorQualification? value) =>
        value is not null && !string.IsNullOrWhiteSpace(value.Operator) &&
        !string.IsNullOrWhiteSpace(value.Backend) && !string.IsNullOrWhiteSpace(value.Provenance);

    internal static bool Independent(XrplOperatorQualification? a, XrplOperatorQualification? b) =>
        IsQualified(a) && IsQualified(b) &&
        !string.Equals(a!.Operator, b!.Operator, StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(a.Backend, b.Backend, StringComparison.OrdinalIgnoreCase);

    public static string Coverage(XrplHeaderTrustDecision decision, bool unresolved, bool indexMismatch) =>
        indexMismatch ? "incomplete" : decision.Trust == "corroborated" && !unresolved ? "complete" : "unknown";
}
