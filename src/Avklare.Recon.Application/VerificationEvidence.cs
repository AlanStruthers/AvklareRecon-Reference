using System.Security.Cryptography;
using System.Text;

namespace Avklare.Recon.Application;

public sealed record VerificationPayload(int Ordinal, string Kind, int ByteLength, byte[] Sha256, byte[] Bytes)
{
    public static VerificationPayload Create(int ordinal, string kind, byte[] bytes) =>
        new(ordinal, kind, bytes.Length, SHA256.HashData(bytes), bytes);

    public void Verify()
    {
        if (Bytes.Length != ByteLength || !SHA256.HashData(Bytes).AsSpan().SequenceEqual(Sha256))
            throw new InvalidDataException($"Verification payload {Ordinal} failed its length or digest check.");
    }
}

public sealed record VerificationPublication(Guid OperationId, string Manifest, byte[] ManifestSha256,
    IReadOnlyList<VerificationPayload> Payloads)
{
    public static byte[] HashManifest(string manifest) => SHA256.HashData(Encoding.Unicode.GetBytes(manifest));

    public void Verify()
    {
        if (!HashManifest(Manifest).AsSpan().SequenceEqual(ManifestSha256))
            throw new InvalidDataException("Verification manifest failed its digest check.");
        foreach (var payload in Payloads)
            payload.Verify();
    }
}
