using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using Avklare.Recon.Core;
using Avklare.Recon.Formats;
using Xunit;

namespace Avklare.Recon.Formats.Tests;

public sealed class Camt053Tests
{
    private static Camt053Renderer Renderer() => new(Environment.GetEnvironmentVariable("AVKLARE_CAMT053_XSD")
        ?? throw new InvalidOperationException("Set AVKLARE_CAMT053_XSD to the local pinned ISO 20022 schema."));
    private static readonly XNamespace Ns = Camt053Renderer.Namespace;

    [Fact]
    public void GoldenBytesAndValuesValidateAgainstPinnedSchema()
    {
        var snapshot = Snapshot("0", ["0.000006", "0.000006"]);
        var renderer = Renderer();
        var before = CultureInfo.CurrentCulture;
        byte[] bytes;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("es-MX");
            bytes = renderer.Render(snapshot);
        }
        finally { CultureInfo.CurrentCulture = before; }

        var golden = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "camt053-golden.xml"));
        renderer.Validate(golden);
        Assert.Equal(golden, bytes);
        Assert.Equal(bytes, Renderer().Render(snapshot));
        Assert.False(bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }));
        Assert.DoesNotContain((byte)'\r', bytes);
        var xml = XDocument.Parse(Encoding.UTF8.GetString(bytes));
        Assert.Equal("12345678123456789abcdef012345678", xml.Descendants(Ns + "MsgId").Single().Value);
        Assert.Equal("42", xml.Descendants(Ns + "ElctrncSeqNb").Single().Value);
        Assert.Equal("2026-11-03T04:05:06.1234567Z", xml.Descendants(Ns + "CreDtTm").Last().Value);
        Assert.Equal("2026-11-01T00:00:00Z", xml.Descendants(Ns + "FrDtTm").Single().Value);
        Assert.Equal("2026-11-02T00:00:00Z", xml.Descendants(Ns + "ToDtTm").Single().Value);
        Assert.Equal("Demonstration", xml.Descendants(Ns + "AddtlStmtInf").Single().Value);
        Assert.Equal("Fixture & Co", xml.Descendants(Ns + "Nm").Single().Value);
        var entries = xml.Descendants(Ns + "Ntry").ToArray();
        Assert.Equal(new[] { "0.00001", "0" }, entries.Select(e => e.Element(Ns + "Amt")!.Value));
        Assert.Equal(new[] { "E1", "E2" }, entries.Select(e => e.Element(Ns + "NtryRef")!.Value));
        Assert.All(entries, e => Assert.Equal("CRDT", e.Element(Ns + "CdtDbtInd")!.Value));
        Assert.Equal("Sequence 102, record 2, evidence event-2", entries[1].Element(Ns + "AddtlNtryInf")!.Value);
        Assert.DoesNotContain(xml.Descendants(), e => e.Name == Ns + "BookgDt" || e.Name == Ns + "IBAN");
        Assert.Equal(ExactQuantity.Parse("0.000012"), snapshot.Balance.ObservedClosing!.Quantity);
    }

    [Fact]
    public void EmptyNegativeAndDebitCreditRemainExactAtPresentation()
    {
        var renderer = Renderer();
        var empty = Parse(renderer.Render(Snapshot("-1.25", [])));
        Assert.Empty(empty.Descendants(Ns + "Ntry"));
        Assert.Equal(new[] { "DBIT", "DBIT" }, empty.Descendants(Ns + "CdtDbtInd").Select(e => e.Value));

        var snapshot = Snapshot("-1.25", ["-2.5", "0.25", "1e-30"]);
        var nonempty = Parse(renderer.Render(snapshot));
        var entries = nonempty.Descendants(Ns + "Ntry").ToArray();
        Assert.Equal(new[] { "DBIT", "CRDT", "CRDT" }, entries.Select(e => e.Element(Ns + "CdtDbtInd")!.Value));
        Assert.Equal(new[] { "2.5", "0.25", "0" }, entries.Select(e => e.Element(Ns + "Amt")!.Value));
        Assert.Equal(ExactQuantity.Parse("1e-30"), snapshot.Entries[2].Movement.Quantity);
        Assert.Equal("3.5", nonempty.Descendants(Ns + "Bal").Last().Element(Ns + "Amt")!.Value);
    }

    [Fact]
    public void RejectsIncompatibleAssetsBoundsAndInvalidXml()
    {
        var renderer = Renderer();
        var snapshot = Snapshot("0", []);
        Assert.Throws<NotSupportedException>(() => renderer.Render(Snapshot("0", [], currency: "XRP")));
        Assert.Throws<NotSupportedException>(() => renderer.Render(Snapshot("0", [], currency: "RLUSD")));
        Assert.Throws<NotSupportedException>(() => renderer.Render(Snapshot("0", [], issuer: "issuer")));
        Assert.Throws<NotSupportedException>(() => renderer.Render(Snapshot("0", [], source: "xrpl")));
        Assert.Throws<NotSupportedException>(() => renderer.Render(snapshot with
        {
            Request = snapshot.Request with { Rendering = snapshot.Request.Rendering with { AssetCode = "EUR" } }
        }));
        Assert.Throws<NotSupportedException>(() => renderer.Render(snapshot with
        {
            Request = snapshot.Request with { Rendering = snapshot.Request.Rendering with { DecimalPlaces = 6 } }
        }));
        Assert.Throws<InvalidOperationException>(() => renderer.Render(Snapshot("1000000000000000000", [])));
        Assert.Throws<InvalidOperationException>(() => renderer.Render(snapshot with
        {
            Request = snapshot.Request with { Rendering = snapshot.Request.Rendering with { AccountCode = "" } }
        }));
        Assert.Throws<InvalidOperationException>(() => renderer.Render(snapshot with
        {
            Request = snapshot.Request with { Rendering = snapshot.Request.Rendering with { AccountCode = new string('x', 35) } }
        }));
        var wrongClosing = new BalanceObservation(snapshot.Request.Scope.AccountAsset, 103, ExactQuantity.Parse("1"),
            snapshot.Balance.ObservedClosing!.Evidence);
        Assert.Throws<InvalidOperationException>(() => renderer.Render(snapshot with
        {
            Balance = snapshot.Balance with { ObservedClosing = wrongClosing }
        }));
        Assert.Throws<XmlSchemaValidationException>(() =>
            renderer.Validate(Encoding.UTF8.GetBytes($"<Document xmlns='{Ns}'/>")));
        Assert.Throws<XmlException>(() => renderer.Validate(Encoding.UTF8.GetBytes(
            $"<!DOCTYPE Document [<!ENTITY external SYSTEM 'file:///does-not-exist'>]><Document xmlns='{Ns}'>&external;</Document>")));
        Assert.Throws<InvalidDataException>(() => new Camt053Renderer(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "camt053-golden.xml")).Render(snapshot));
    }

    private static XDocument Parse(byte[] bytes) => XDocument.Parse(Encoding.UTF8.GetString(bytes));

    private static IssuedStatement Snapshot(string opening, string[] amounts, string currency = "USD",
        string? issuer = null, string source = "offline-fixture")
    {
        var net = new SourceNetworkId(source, "fixture");
        var asset = issuer is null ? AssetId.Native(net, currency) : AssetId.Issued(net, currency, issuer);
        var scoped = new AccountAsset(new AccountId(net, "source-account"), asset);
        var scope = new ReconciliationScope(scoped, new(101, 103));
        var start = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var id = Guid.ParseExact("12345678123456789abcdef012345678", "N");
        var request = new StatementRequest(id, id, scope, StatementClassification.Demonstration,
            new(start, start.AddDays(1), new(net, "start"), new(net, "end")), new("Fixture & Co", "AC-42", currency, 1, 5));
        var entries = amounts.Select((amount, index) =>
            new StatementEntry(index + 1, 101 + index, new(new(new EvidenceId(net, $"event-{index + 1}"), scoped, "booked"),
                ExactQuantity.Parse(amount)))).ToArray();
        var moves = entries.Select(entry => entry.Movement);
        var history = new CapturedHistory(scope, entries.Select(entry => new SourceRecord(entry.Movement.Id.Evidence, entry.Sequence)), moves);
        var first = ExactQuantity.Parse(opening);
        var closing = moves.Aggregate(first, (total, move) => total + move.Quantity);
        var result = Reconciliation.Calculate(history, new(scoped, 100, first, new(net, "opening")),
            new(scoped, 103, closing, new(net, "closing")));
        return new(request, 42, new DateTimeOffset(2026, 11, 3, 4, 5, 6, TimeSpan.Zero).AddTicks(1234567),
            id, "IndependentRecordSetAbsent", result.Coverage, result.Balance,
            new(net, "transcript"), null, id, id, [.. entries]);
    }
}
