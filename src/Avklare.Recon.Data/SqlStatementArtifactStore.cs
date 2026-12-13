using System.Collections.Immutable;
using System.Data;
using Avklare.Recon.Application;
using Avklare.Recon.Core;
using Dapper;

namespace Avklare.Recon.Data;

public sealed class SqlStatementArtifactStore(ISqlConnectionFactory database) : IStatementArtifactStore
{
    public Task<IssuedStatement> ReadStatementAsync(Guid statementId, CancellationToken cancellationToken) =>
        new SqlStatementStore(database).ReadAsync(statementId, cancellationToken);

    public async Task<StatementArtifact?> FindAsync(Guid statementId, string family, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<ArtifactRow>(new CommandDefinition("""
            SELECT StatementId, Family, Profile, Filename, ByteLength, Sha256, Bytes FROM statement.Artifact
            WHERE StatementId = @StatementId AND Family = @Family
            """, new { StatementId = statementId, Family = new DbString { Value = family, IsAnsi = true, Length = 40 } },
            cancellationToken: cancellationToken));
        return row?.ToArtifact();
    }

    public async Task<StatementArtifact> CommitAsync(StatementArtifact artifact, CancellationToken cancellationToken)
    {
        artifact.Verify(artifact.StatementId, artifact.Family);
        await using var connection = await database.OpenAsync(cancellationToken);
        var row = await connection.QuerySingleAsync<ArtifactRow>(new CommandDefinition("statement.CommitArtifact", new
        {
            artifact.StatementId, artifact.Family, artifact.Profile, artifact.Filename, artifact.ByteLength,
            Sha256 = Convert.FromHexString(artifact.Sha256), Bytes = artifact.Bytes.ToArray()
        }, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
        return row.ToArtifact();
    }

    private sealed record ArtifactRow(Guid StatementId, string Family, string Profile, string Filename,
        int ByteLength, byte[] Sha256, byte[] Bytes)
    {
        internal StatementArtifact ToArtifact() => new(StatementId, Family, Profile, Filename,
            ByteLength, Convert.ToHexString(Sha256), ImmutableArray.CreateRange(Bytes));
    }
}
