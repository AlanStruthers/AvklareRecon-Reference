using Dapper;
using DbUp;
using DbUp.Engine;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Data;

public sealed class CaptureDatabase : ISqlConnectionFactory
{
    public const string TestConfiguration = "AVKLARE_CAPTURE_SQL_TEST";
    private readonly string _connectionString;

    public CaptureDatabase(string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        if (!string.Equals(builder.DataSource, "ALGIEBA", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(builder.InitialCatalog, "AvklareRecon_Test", StringComparison.Ordinal) ||
            !builder.IntegratedSecurity || builder.AttachDBFilename.Length != 0 ||
            builder.FailoverPartner.Length != 0 || builder.UserID.Length != 0 || builder.Password.Length != 0)
            throw new ArgumentException("Capture requires explicit Windows Integrated Authentication to ALGIEBA.AvklareRecon_Test.");
        builder.ConnectRetryCount = 0;
        builder.Enlist = false;
        _connectionString = builder.ConnectionString;
    }

    public async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        var connection = new SqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            var target = await connection.QuerySingleAsync<Identity>(new CommandDefinition("""
                SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS ServerName, DB_NAME() AS DatabaseName
                """, cancellationToken: cancellationToken));
            if (!string.Equals(target.ServerName, "ALGIEBA", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(target.DatabaseName, "AvklareRecon_Test", StringComparison.Ordinal))
                throw new InvalidOperationException("SQL Server reported an unexpected database identity.");
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public DatabaseUpgradeResult Migrate() =>
        DeployChanges.To.SqlDatabase(() => OpenAsync().GetAwaiter().GetResult())
            .JournalToSqlTable("dbo", "AvklareCaptureJournal")
            .WithScriptsEmbeddedInAssembly(typeof(CaptureDatabase).Assembly)
            .WithTransaction()
            .Build()
            .PerformUpgrade();

    private sealed record Identity(string ServerName, string DatabaseName);
}
