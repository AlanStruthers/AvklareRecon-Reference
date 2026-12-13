using System.Data;
using System.Text.Json;
using Avklare.Recon.Application;
using Dapper;

namespace Avklare.Recon.Data;

public sealed record PublishedReconciliationBinding(Guid OperationId, bool Eligible, string Reason);

public sealed class SqlReconciliationBindingStore(ISqlConnectionFactory database)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<DiagnosticCaptureInput> ReadCaptureAsync(Guid reconciliationId, CancellationToken token)
    {
        await using var connection = await database.OpenAsync(token);
        var input = await connection.QuerySingleAsync<string?>(new CommandDefinition("binding.ReadCapture",
            new { reconciliationId }, commandType: CommandType.StoredProcedure, cancellationToken: token));
        if (string.IsNullOrWhiteSpace(input) || input.Length > 32 * 1024 * 1024)
            throw new InvalidDataException("A bounded sealed operational capture was not found.");
        return JsonSerializer.Deserialize<DiagnosticCaptureInput>(input, Json)
            ?? throw new InvalidDataException("Invalid diagnostic capture projection.");
    }

    public async Task<PublishedReconciliationBinding> PublishCaptureDiagnosticAsync(Guid operationId,
        Guid verificationId, CaptureDiagnostic diagnostic, CancellationToken token, Guid? parentOperationId = null)
    {
        var detail = JsonSerializer.Serialize(diagnostic, Json);
        await using var connection = await database.OpenAsync(token);
        return await connection.QuerySingleAsync<PublishedReconciliationBinding>(new CommandDefinition(
            "binding.PublishCaptureDiagnostic", new { operationId, verificationId, parentOperationId, detail,
                Digest = VerificationPublication.HashManifest(detail) }, commandType: CommandType.StoredProcedure,
            cancellationToken: token));
    }

    public Task<PublishedReconciliationBinding> PublishDiagnosticAsync(Guid operationId, Guid verificationId,
        object detail, CancellationToken token, Guid? parentOperationId = null) =>
        PublishAsync(operationId, verificationId, null, JsonSerializer.Serialize(detail, Json), parentOperationId, token);

    public Task<PublishedReconciliationBinding> PublishFixtureAsync(Guid operationId, Guid verificationId,
        ReconciliationBindingProof proof, CancellationToken token, Guid? parentOperationId = null) =>
        PublishAsync(operationId, verificationId, JsonSerializer.Serialize(proof, Json), null, parentOperationId, token);

    private async Task<PublishedReconciliationBinding> PublishAsync(Guid operationId, Guid verificationId,
        string? proof, string? detail, Guid? parentOperationId, CancellationToken token)
    {
        if (proof is null && parentOperationId is not null)
            throw new InvalidOperationException("Unbound diagnostics cannot establish capture lineage.");
        var payload = proof ?? detail!;
        await using var connection = await database.OpenAsync(token);
        var procedure = parentOperationId is null ? "binding.Publish" : "binding.PublishReverification";
        object parameters = parentOperationId is null
            ? new { operationId, verificationId, proof, detail, Digest = VerificationPublication.HashManifest(payload) }
            : new { operationId, verificationId, parentOperationId, proof, Digest = VerificationPublication.HashManifest(payload) };
        return await connection.QuerySingleAsync<PublishedReconciliationBinding>(new CommandDefinition(procedure,
            parameters,
            commandType: CommandType.StoredProcedure, cancellationToken: token));
    }
}
