using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using Avklare.Recon.Core;

namespace Avklare.Recon.Formats;

public sealed class Camt053Renderer
{
    public const string Family = "camt053";
    public const string Profile = "camt.053.001.02-fixture-v1";
    public const string SchemaSha256 = "D664AFD198D1F36386A14E2BFD0505C80C1291A5357D8132AA6AB5443A6F2F3D";
    public const string Namespace = "urn:iso:std:iso:20022:tech:xsd:camt.053.001.02";
    private static readonly XNamespace Ns = Namespace;
    private readonly Lazy<XmlSchemaSet> _schemas;

    public Camt053Renderer(string schemaPath) => _schemas = new(() => LoadSchema(schemaPath));

    public byte[] Render(IssuedStatement statement)
    {
        var request = statement.Request;
        var asset = request.Scope.AccountAsset.Asset;
        var rendering = request.Rendering;
        if (asset.Network.Source != "offline-fixture" || !asset.IsNative || asset.Currency != "USD" || rendering.AssetCode != "USD")
            throw new NotSupportedException("The camt.053 fixture profile requires a native USD offline fixture asset and frozen USD code.");
        if (rendering.Version != 1 || rendering.DecimalPlaces is < 0 or > 5)
            throw new NotSupportedException("The camt.053 fixture profile supports presentation version 1 with up to five decimal places.");
        if (statement.Number is < 1 or > 999999999999999999 || statement.Id == Guid.Empty ||
            statement.IssuedAt.Offset != TimeSpan.Zero || request.Period.Start.Offset != TimeSpan.Zero ||
            request.Period.End.Offset != TimeSpan.Zero || request.Period.Start >= request.Period.End ||
            statement.Balance.Opening is null || statement.Balance.ObservedClosing is null)
            throw new InvalidOperationException("Statement identity, UTC timestamps or observations are missing or unsupported.");

        return RenderDocument(statement.Id, statement.Number, statement.IssuedAt, request.Period.Start, request.Period.End,
            rendering.AccountCode, rendering.AccountName, "USD", statement.ClassificationLabel,
            statement.PresentedOpening, statement.PresentedClosing,
            statement.Entries.Zip(statement.PresentedMovements(), (entry, amount) =>
                (amount, entry.Movement.Id.Component,
                    FormattableString.Invariant($"Sequence {entry.Sequence}, record {entry.RecordId}, evidence {entry.Movement.Id.Evidence.Value}"))));
    }

    public byte[] RenderNativeXrpSample(ReconciliationResult result, Guid sampleId, DateTimeOffset start, DateTimeOffset end)
    {
        var scope = result.Capture.Scope;
        var account = scope.AccountAsset.Account;
        var asset = scope.AccountAsset.Asset;
        if (account.Network != new SourceNetworkId("offline-walkthrough", "mission019-native-xrp") ||
            !asset.IsNative || asset.Currency != "XRP" || account.Value is not ("A" or "B") ||
            scope.Interval != new SequenceInterval(101, 104) ||
            result.Balance is not { Status: BalanceStatus.Agree, Opening: { } opening, ObservedClosing: { } closing } ||
            sampleId == Guid.Empty || start.Offset != TimeSpan.Zero || end.Offset != TimeSpan.Zero || start >= end)
            throw new InvalidOperationException("The XRP sample requires the agreed offline baseline for both periods.");

        var entries = from record in result.Capture.Records
                      join movement in result.Capture.Movements on record.Id equals movement.Id.Evidence
                      orderby record.Sequence
                      select (InXrp(movement.Quantity), movement.Id.Component,
                          FormattableString.Invariant($"Sequence {record.Sequence}, evidence {record.Id.Value}"));
        var label = FormattableString.Invariant($"Avklare Recon sample | Wallet {account.Value} | Both periods | Fixture sequences {scope.Interval.First}-{scope.Interval.Last} | Synthetic XRP, 1 XRP = 1000000 drops");
        return RenderDocument(sampleId, 1, end, start, end, $"WALLET-{account.Value}", $"Wallet {account.Value}",
            "XRP", label, InXrp(opening.Quantity), InXrp(closing.Quantity), entries);
    }

    private static ExactQuantity InXrp(ExactQuantity drops) => ExactQuantity.FromScaledInteger(drops.ToScaledInteger(0), 6);

    private byte[] RenderDocument(Guid documentId, long number, DateTimeOffset createdAt, DateTimeOffset periodStart,
        DateTimeOffset periodEnd, string accountCode, string accountName, string currency, string label,
        ExactQuantity opening, ExactQuantity closing, IEnumerable<(ExactQuantity Amount, string Component, string Trace)> entries)
    {
        var movements = entries.ToArray();
        if (movements.Aggregate(opening, (total, movement) => total + movement.Amount) != closing)
            throw new InvalidOperationException("Presented opening plus entries must equal independently rounded closing.");

        var id = documentId.ToString("N");
        var issuedAt = Timestamp(createdAt);
        var start = Timestamp(periodStart);
        var end = Timestamp(periodEnd);
        var document = new XDocument(new XDeclaration("1.0", "utf-8", null),
            Element("Document", Element("BkToCstmrStmt",
                Element("GrpHdr", Element("MsgId", id), Element("CreDtTm", issuedAt), Element("AddtlInf", label)),
                Element("Stmt", Element("Id", id), Element("ElctrncSeqNb", number.ToString(CultureInfo.InvariantCulture)),
                    Element("CreDtTm", issuedAt), Element("FrToDt", Element("FrDtTm", start), Element("ToDtTm", end)),
                    Element("Acct", Element("Id", Element("Othr", Element("Id", Text(accountCode, 34, "account code")))),
                        Element("Ccy", currency), Element("Nm", Text(accountName, 70, "account name"))),
                    Balance("OPBD", opening, start, currency), Balance("CLBD", closing, end, currency),
                    movements.Select((entry, index) => Entry(index + 1, entry.Amount, entry.Component, entry.Trace, currency)),
                    Element("AddtlStmtInf", label)))));

        using var output = new MemoryStream();
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false, true),
            Indent = true, IndentChars = "  ", NewLineChars = "\n", NewLineHandling = NewLineHandling.Entitize
        }))
            document.Save(writer);
        var bytes = output.ToArray();
        Validate(bytes);
        return bytes;
    }

    public void Validate(byte[] bytes)
    {
        using var input = new MemoryStream(bytes, writable: false);
        var settings = SecureReaderSettings();
        settings.ValidationType = ValidationType.Schema;
        settings.Schemas = _schemas.Value;
        settings.ValidationFlags = XmlSchemaValidationFlags.ReportValidationWarnings;
        settings.ValidationEventHandler += (_, error) => throw new XmlSchemaValidationException(error.Message, error.Exception);
        using var reader = XmlReader.Create(input, settings);
        while (reader.Read()) { }
    }

    private static XmlSchemaSet LoadSchema(string path)
    {
        // Use the verified bytes for parsing, even if the local file is subsequently replaced.
        var bytes = File.ReadAllBytes(path);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != SchemaSha256)
            throw new InvalidDataException("The local camt.053 XSD does not match the pinned SHA-256.");
        using var input = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(input, SecureReaderSettings());
        var schemas = new XmlSchemaSet { XmlResolver = null };
        schemas.Add(Namespace, reader);
        schemas.Compile();
        return schemas;
    }

    private static XmlReaderSettings SecureReaderSettings() => new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };

    private static XElement Balance(string code, ExactQuantity amount, string cutoff, string currency) =>
        Element("Bal", Element("Tp", Element("CdOrPrtry", Element("Cd", code))), Amount(amount, currency),
            Element("CdtDbtInd", Indicator(amount)), Element("Dt", Element("DtTm", cutoff)));

    private static XElement Entry(int ordinal, ExactQuantity amount, string component, string trace, string currency)
    {
        var reference = FormattableString.Invariant($"E{ordinal}");
        return Element("Ntry", Element("NtryRef", reference), Amount(amount, currency), Element("CdtDbtInd", Indicator(amount)),
            Element("Sts", "BOOK"), Element("BkTxCd", Element("Prtry", Element("Cd", Text(component, 35, "proprietary movement code")))),
            Element("AddtlNtryInf", Text(trace, 500, "entry trace")));
    }

    private static XElement Amount(ExactQuantity quantity, string currency)
    {
        var text = quantity.ToString().TrimStart('-');
        var point = text.IndexOf('.');
        var digits = text.Replace(".", "", StringComparison.Ordinal).TrimStart('0').Length;
        if (digits > 18 || (point >= 0 && text.Length - point - 1 > 5))
            throw new InvalidOperationException("Presented amount exceeds the camt.053 decimal bounds.");
        return Element("Amt", new XAttribute("Ccy", currency), text);
    }

    private static string Indicator(ExactQuantity quantity) => quantity.ToScaledInteger(ExactQuantity.MaxScale).Sign < 0 ? "DBIT" : "CRDT";
    private static string Timestamp(DateTimeOffset value) => XmlConvert.ToString(value.UtcDateTime, XmlDateTimeSerializationMode.Utc);
    private static XElement Element(string name, params object[] contents) => new(Ns + name, contents);

    private static string Text(string value, int max, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > max)
            throw new InvalidOperationException($"Missing or overlength camt.053 {field}.");
        return XmlConvert.VerifyXmlChars(value);
    }
}
