using System.Security.Cryptography;
using System.Text.Json;
using Avklare.Recon.Application;

namespace Avklare.Recon.Web.Portfolio;

internal sealed class ManagedKeyProtection(string installation, byte[] key) : IManagedKeyProtector, IDisposable
{
    private const byte Version = 1;
    private const int HeaderSize = 29;

    internal static byte[] RequireConfiguredKey(string? base64Key, string expectedKeyFingerprint)
    {
        var bytes = Convert.FromBase64String(base64Key ?? "");
        var fingerprint = Convert.FromHexString(expectedKeyFingerprint);
        if (bytes.Length == 32 && fingerprint.Length == 32 &&
            CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), fingerprint))
            return bytes;
        CryptographicOperations.ZeroMemory(bytes);
        throw new InvalidOperationException("Managed wallet encryption key is missing or does not match the installation.");
    }

    private byte[] Context(ManagedKeyContext context) => JsonSerializer.SerializeToUtf8Bytes(
        new object[] { installation, context.OwnerId, context.WalletId, context.Address, "XRPL", "Testnet", "Ed25519", Version });

    public byte[] Seal(ManagedKeyContext context, ReadOnlySpan<byte> seed)
    {
        if (seed.Length is < 16 or > 64) throw new CryptographicException("Invalid wallet secret format.");
        var envelope = new byte[HeaderSize + seed.Length];
        envelope[0] = Version;
        RandomNumberGenerator.Fill(envelope.AsSpan(1, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(envelope.AsSpan(1, 12), seed, envelope.AsSpan(HeaderSize), envelope.AsSpan(13, 16), Context(context));
        return envelope;
    }

    public byte[] Open(ManagedKeyContext context, ReadOnlySpan<byte> envelope)
    {
        if (envelope.Length is < 45 or > 93 || envelope[0] != Version)
            throw new CryptographicException("Unsupported wallet envelope.");
        var seed = new byte[envelope.Length - HeaderSize];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(envelope.Slice(1, 12), envelope[HeaderSize..], envelope.Slice(13, 16), seed, Context(context));
            return seed;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(seed);
            throw;
        }
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(key);
}
