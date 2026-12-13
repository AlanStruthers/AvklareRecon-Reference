using System.Security.Cryptography;
using Avklare.Recon.Application;
using Avklare.Recon.Web.Portfolio;

using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed class ManagedKeyProtectionTests
{
    [Fact]
    public void MissingAndWrongDeploymentKeysFailClosed()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var fingerprint = Convert.ToHexString(SHA256.HashData(key));
        Assert.Equal(key, ManagedKeyProtection.RequireConfiguredKey(Convert.ToBase64String(key), fingerprint));
        Assert.Throws<InvalidOperationException>(() => ManagedKeyProtection.RequireConfiguredKey(null, fingerprint));
        key[0] ^= 1;
        Assert.Throws<InvalidOperationException>(() => ManagedKeyProtection.RequireConfiguredKey(Convert.ToBase64String(key), fingerprint));
    }

    [Fact]
    public void RestoredKeyOpensOnlyItsOwnEnvelope()
    {
        var original = RandomNumberGenerator.GetBytes(32);
        var owner = new ManagedKeyContext("owner", Guid.NewGuid(), "test-address");
        var sample = "a disposable encryption fixture"u8.ToArray();
        using var protector = new ManagedKeyProtection("installation", original.ToArray());
        var envelope = protector.Seal(owner, sample);
        Assert.NotEqual(envelope, protector.Seal(owner, sample));

        using var restored = new ManagedKeyProtection("installation", original.ToArray());
        Assert.Equal(sample, restored.Open(owner, envelope));
        Assert.ThrowsAny<CryptographicException>(() => restored.Open(owner with { OwnerId = "other" }, envelope));
        Assert.ThrowsAny<CryptographicException>(() => restored.Open(owner with { WalletId = Guid.NewGuid() }, envelope));
        Assert.ThrowsAny<CryptographicException>(() => restored.Open(owner with { Address = "swapped-address" }, envelope));
        using var wrong = new ManagedKeyProtection("installation", RandomNumberGenerator.GetBytes(32));
        Assert.ThrowsAny<CryptographicException>(() => wrong.Open(owner, envelope));
        using var otherInstallation = new ManagedKeyProtection("other", original.ToArray());
        Assert.ThrowsAny<CryptographicException>(() => otherInstallation.Open(owner, envelope));
        envelope[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => restored.Open(owner, envelope));
        envelope[0] = 2;
        Assert.Throws<CryptographicException>(() => restored.Open(owner, envelope));
        CryptographicOperations.ZeroMemory(original);
    }
}
