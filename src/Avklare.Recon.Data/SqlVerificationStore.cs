using System.Data;
using Avklare.Recon.Application;
using Dapper;

namespace Avklare.Recon.Data;

public sealed class SqlVerificationStore(ISqlConnectionFactory database)
{
    public async Task PublishAsync(VerificationPublication publication, CancellationToken token)
    {
        publication.Verify();
        using var rows = new DataTable();
        rows.Columns.Add("Ordinal", typeof(int));
        rows.Columns.Add("Kind", typeof(string));
        rows.Columns.Add("ByteLength", typeof(int));
        rows.Columns.Add("Sha256", typeof(byte[]));
        rows.Columns.Add("Bytes", typeof(byte[]));
        foreach (var payload in publication.Payloads)
            rows.Rows.Add(payload.Ordinal, payload.Kind, payload.ByteLength, payload.Sha256, payload.Bytes);

        await using var connection = await database.OpenAsync(token);
        await connection.ExecuteAsync(new CommandDefinition("verification.Publish", new
        {
            publication.OperationId,
            publication.Manifest,
            publication.ManifestSha256,
            Payloads = rows.AsTableValuedParameter("verification.PayloadInput")
        }, commandType: CommandType.StoredProcedure, cancellationToken: token));
    }

    public async Task<VerificationPublication?> ReadAsync(Guid operationId, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        using var results = await connection.QueryMultipleAsync(new CommandDefinition("verification.ReadPublication",
            new { OperationId = operationId }, commandType: CommandType.StoredProcedure, cancellationToken: token));
        var manifest = await results.ReadSingleOrDefaultAsync<ManifestRow>();
        if (manifest is null)
            return null;
        var publication = new VerificationPublication(operationId, manifest.Manifest, manifest.ManifestSha256,
            (await results.ReadAsync<VerificationPayload>()).ToArray());
        publication.Verify();
        return publication;
    }

    private sealed record ManifestRow(string Manifest, byte[] ManifestSha256);
}
