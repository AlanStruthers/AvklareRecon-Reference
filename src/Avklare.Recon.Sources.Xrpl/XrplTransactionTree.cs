using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Avklare.Recon.Sources.Xrpl;

internal sealed record XrplTreeTransaction(string Id, byte[] Key, byte[] LeafHash, string Metadata);

internal static class XrplTransactionTree
{
    // rippled 3.4.0: HashPrefix, Ledger::rawTxInsert, Serializer::addEncoded and SHAMap.
    internal const string EmptyRoot = "0000000000000000000000000000000000000000000000000000000000000000";

    // LedgerMaster hashes the canonical ledger header, with no transaction list appended.
    public static void CheckBinaryHeader(string hex, XrplExperimentLedger pinned)
    {
        var header = Convert.FromHexString(hex);
        const int sequenceAndDropsSize = sizeof(uint) + sizeof(ulong);
        const int hashSize = 32;
        const int headerSize = sequenceAndDropsSize + 3 * hashSize + 2 * sizeof(uint) + 2;
        if (header.Length != headerSize ||
            BinaryPrimitives.ReadUInt32BigEndian(header) != pinned.Ledger ||
            Convert.ToHexString(header.AsSpan(sequenceAndDropsSize, hashSize)) != pinned.ParentHash ||
            Convert.ToHexString(header.AsSpan(sequenceAndDropsSize + hashSize, hashSize)) != pinned.TransactionRoot)
            throw new FormatException($"Binary header fields conflict with the pinned header at ledger {pinned.Ledger}.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        hash.AppendData("LWR\0"u8);
        hash.AppendData(header);
        if (Convert.ToHexString(hash.GetHashAndReset().AsSpan(0, hashSize)) != pinned.Hash)
            throw new FormatException($"Binary header hash differs from the pinned hash at ledger {pinned.Ledger}.");
    }

    // LedgerHeader::addRaw. The JSON header is independently checked even for the
    // opening ledger, where the experiment does not fetch a binary transaction list.
    public static void CheckJsonHeader(JsonElement result)
    {
        var index = result.ValidatedLedger();
        var body = result.Require("ledger", JsonValueKind.Object);
        var pinned = new XrplExperimentLedger(index, result.Hash("ledger_hash"),
            body.Hash("parent_hash"), body.Hash("transaction_hash"));
        Span<byte> bytes = stackalloc byte[118];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, index);
        if (!ulong.TryParse(body.Text("total_coins"), NumberStyles.None, CultureInfo.InvariantCulture, out var drops))
            throw new FormatException("Invalid retained header drops.");
        BinaryPrimitives.WriteUInt64BigEndian(bytes[4..], drops);
        Convert.FromHexString(pinned.ParentHash).CopyTo(bytes[12..]);
        Convert.FromHexString(pinned.TransactionRoot).CopyTo(bytes[44..]);
        Convert.FromHexString(body.Hash("account_hash")).CopyTo(bytes[76..]);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[108..], body.Number("parent_close_time"));
        BinaryPrimitives.WriteUInt32BigEndian(bytes[112..], body.Number("close_time"));
        if (body.Number("close_time_resolution") > byte.MaxValue || body.Number("close_flags") > byte.MaxValue)
            throw new FormatException("Invalid retained ledger close fields.");
        bytes[116] = (byte)body.Number("close_time_resolution");
        bytes[117] = (byte)body.Number("close_flags");
        CheckBinaryHeader(Convert.ToHexString(bytes), pinned);
    }

    public static XrplTreeTransaction Read(JsonElement row)
    {
        var id = row.Hash("hash");
        var transaction = Convert.FromHexString(row.Text("tx_blob"));
        var metadataHex = row.Text("meta_blob");
        var metadata = Convert.FromHexString(metadataHex);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        hash.AppendData("TXN\0"u8);
        hash.AppendData(transaction);
        var key = hash.GetHashAndReset()[..32];
        if (Convert.ToHexString(key) != id)
            throw new FormatException($"XRPL transaction bytes do not match ID {id}.");

        hash.AppendData("SND\0"u8);
        AppendVariable(hash, transaction);
        AppendVariable(hash, metadata);
        hash.AppendData(key);
        return new(id, key, hash.GetHashAndReset()[..32], metadataHex);
    }

    public static string Root(IEnumerable<XrplTreeTransaction> transactions)
    {
        var ordered = transactions.OrderBy(tx => tx.Id, StringComparer.Ordinal).ToArray();
        if (ordered.Length == 0)
            return EmptyRoot;
        for (var i = 1; i < ordered.Length; i++)
            if (ordered[i - 1].Id == ordered[i].Id)
                throw new FormatException($"Duplicate XRPL transaction ID {ordered[i].Id}.");

        return Convert.ToHexString(Inner(ordered, 0));
    }

    private static byte[] Inner(ReadOnlySpan<XrplTreeTransaction> sorted, int depth)
    {
        Span<byte> input = stackalloc byte[4 + 16 * 32];
        input.Clear();
        "MIN\0"u8.CopyTo(input);
        var start = 0;
        while (start < sorted.Length)
        {
            var slot = Nibble(sorted[start].Key, depth);
            var end = start + 1;
            while (end < sorted.Length && Nibble(sorted[end].Key, depth) == slot)
                end++;
            var child = end - start == 1 ? sorted[start].LeafHash : Inner(sorted[start..end], depth + 1);
            child.CopyTo(input.Slice(4 + slot * 32, 32));
            start = end;
        }
        return SHA512.HashData(input)[..32];
    }

    private static int Nibble(byte[] key, int depth) =>
        depth % 2 == 0 ? key[depth / 2] >> 4 : key[depth / 2] & 15;

    private static void AppendVariable(IncrementalHash hash, byte[] bytes)
    {
        var length = bytes.Length;
        switch (length)
        {
            case <= 192:
                hash.AppendData([(byte)length]);
                break;
            case <= 12480:
                var two = length - 193;
                hash.AppendData([(byte)(193 + (two >> 8)), (byte)two]);
                break;
            case <= 918744:
                var three = length - 12481;
                hash.AppendData([(byte)(241 + (three >> 16)), (byte)(three >> 8), (byte)three]);
                break;
            default:
                throw new FormatException("XRPL binary field exceeds the protocol variable-length limit.");
        }
        hash.AppendData(bytes);
    }
}
