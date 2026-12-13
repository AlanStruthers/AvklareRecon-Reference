using System.Collections.Immutable;
using System.Security.Cryptography;
using Avklare.Recon.Core;

namespace Avklare.Recon.Application;

public sealed record StatementArtifact(Guid StatementId, string Family, string Profile, string Filename,
    int ByteLength, string Sha256, ImmutableArray<byte> Bytes)
{
    public const int MaxBytes = 16 * 1024 * 1024;

    public static StatementArtifact Create(Guid statementId, string family, string profile, byte[] bytes)
    {
        var immutable = ImmutableArray.CreateRange(bytes);
        return new(statementId, family, profile, FileName(statementId, family), immutable.Length,
            Convert.ToHexString(SHA256.HashData(immutable.AsSpan())), immutable);
    }

    public void Verify(Guid statementId, string family)
    {
        if (StatementId != statementId || Family != family || Filename != FileName(statementId, family) ||
            !IsFormatToken(Profile) || Bytes.IsDefault || ByteLength != Bytes.Length || ByteLength is < 1 or > MaxBytes ||
            Sha256 != Convert.ToHexString(SHA256.HashData(Bytes.AsSpan())))
            throw new InvalidDataException("Committed artifact identity, metadata, length or digest is invalid.");
    }

    internal static bool IsFormatToken(string value) => value is { Length: >= 1 and <= 40 } &&
        IsAsciiAlphanumeric(value[0]) && IsAsciiAlphanumeric(value[^1]) &&
        value.All(c => IsAsciiAlphanumeric(c) || c is '.' or '-');

    private static bool IsAsciiAlphanumeric(char c) => c is >= 'a' and <= 'z' or >= '0' and <= '9';

    private static string FileName(Guid id, string family)
    {
        if (id == Guid.Empty || !IsFormatToken(family))
            throw new ArgumentException("Artifact requires a statement ID and a supported format token.");
        return $"{family}-{id:N}.xml";
    }
}

public interface IStatementArtifactStore
{
    Task<StatementArtifact?> FindAsync(Guid statementId, string family, CancellationToken cancellationToken);
    Task<IssuedStatement> ReadStatementAsync(Guid statementId, CancellationToken cancellationToken);
    Task<StatementArtifact> CommitAsync(StatementArtifact artifact, CancellationToken cancellationToken);
}

public enum ArtifactDeliveryOutcome { Published, AlreadyPresent }

public sealed class ArtifactConflictException(string message, Exception? innerException = null)
    : IOException(message, innerException);

public sealed record ArtifactDelivery(Guid StatementId, string Family, string Profile, string Path,
    string Sha256, ArtifactDeliveryOutcome Outcome);

public sealed class StatementEmission(IStatementArtifactStore store, string family, string profile, Func<IssuedStatement, byte[]> render)
{
    public async Task<ArtifactDelivery> EmitAsync(Guid statementId, string outputDirectory, CancellationToken cancellationToken = default)
    {
        var artifact = await GetOrCreateAsync(statementId, cancellationToken);
        return await DeliverAsync(artifact, outputDirectory, cancellationToken);
    }

    public async Task<StatementArtifact> GetOrCreateAsync(Guid statementId, CancellationToken cancellationToken = default)
    {
        if (statementId == Guid.Empty || !StatementArtifact.IsFormatToken(family))
            throw new ArgumentException("Artifact requires a statement ID and a supported format family.");

        var artifact = await store.FindAsync(statementId, family, cancellationToken);
        if (artifact is null)
        {
            if (!StatementArtifact.IsFormatToken(profile))
                throw new ArgumentException("A supported format profile is required for first emission.");
            var statement = await store.ReadStatementAsync(statementId, cancellationToken);
            if (statement.Id != statementId)
                throw new InvalidDataException("Snapshot does not match the requested statement ID.");
            var candidate = StatementArtifact.Create(statementId, family, profile, render(statement));
            candidate.Verify(statementId, family);
            artifact = await store.CommitAsync(candidate, cancellationToken);
        }

        artifact.Verify(statementId, family);
        return artifact;
    }

    public static async Task<ArtifactDelivery> DeliverAsync(StatementArtifact artifact, string outputDirectory,
        CancellationToken cancellationToken = default)
    {
        artifact.Verify(artifact.StatementId, artifact.Family);
        var directory = Path.GetFullPath(outputDirectory);
        if (OperatingSystem.IsWindows() && directory.StartsWith(@"\\", StringComparison.Ordinal))
            throw new NotSupportedException("Artifact delivery requires a local directory path.");
        var target = Path.Combine(directory, artifact.Filename);
        var outcome = await PublishAsync(artifact, target, directory, cancellationToken);
        return new(artifact.StatementId, artifact.Family, artifact.Profile, target, artifact.Sha256, outcome);
    }

    private static async Task<ArtifactDeliveryOutcome> PublishAsync(
        StatementArtifact artifact, string target, string directory, CancellationToken cancellationToken)
    {
        if (File.Exists(target))
            return await VerifyExistingAsync(artifact, target, cancellationToken);

        var temporary = Path.Combine(directory, $".artifact-{Guid.NewGuid():N}.tmp");
        var ownsTemporary = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                ownsTemporary = true;
                await stream.WriteAsync(artifact.Bytes.AsMemory(), cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(temporary, target, overwrite: false);
                ownsTemporary = false;
                return ArtifactDeliveryOutcome.Published;
            }
            catch (IOException) when (File.Exists(target))
            {
                return await VerifyExistingAsync(artifact, target, cancellationToken);
            }
        }
        finally
        {
            if (ownsTemporary)
                File.Delete(temporary);
        }
    }

    private static async Task<ArtifactDeliveryOutcome> VerifyExistingAsync(
        StatementArtifact artifact, string target, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var buffer = new byte[81920];
        var offset = 0;
        while (stream.Length == artifact.ByteLength && offset < artifact.ByteLength)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, artifact.ByteLength - offset)), cancellationToken);
            if (count == 0 || !buffer.AsSpan(0, count).SequenceEqual(artifact.Bytes.AsSpan(offset, count)))
                break;
            offset += count;
        }
        if (offset != artifact.ByteLength || stream.Length != artifact.ByteLength)
            throw new ArtifactConflictException("The destination already exists with different bytes.");
        return ArtifactDeliveryOutcome.AlreadyPresent;
    }
}
