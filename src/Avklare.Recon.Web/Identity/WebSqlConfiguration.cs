using Avklare.Recon.Data;
using Microsoft.Data.SqlClient;
using System.Security.Cryptography;

namespace Avklare.Recon.Web.Identity;

internal sealed record WebSqlConfiguration(string Connection, IdentityAuthorization Authorization)
{
    public static WebSqlConfiguration? Read(IConfiguration configuration, IHostEnvironment environment)
    {
        var settings = configuration.GetSection("WebSql");
        if (!settings.Exists()) return null;
        string Required(string key) => settings[key] is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value)
            ? value : throw new InvalidOperationException($"Required setting WebSql:{key} is missing.");
        var connection = Required("Connection");
        var local = configuration.GetValue<bool>("Identity:LocalValidation");
        var passwordFile = settings["PasswordFile"];
        if (passwordFile is not null)
        {
            if (!environment.IsDevelopment() || !local || !OperatingSystem.IsWindows() ||
                !Uri.TryCreate(configuration["Identity:PublicOrigin"], UriKind.Absolute, out var origin) ||
                !origin.IsLoopback || !Path.IsPathFullyQualified(passwordFile))
                throw new InvalidOperationException("WebSql:PasswordFile requires Windows Development, a loopback origin and an absolute private path.");
            try
            {
                var sql = new SqlConnectionStringBuilder(connection);
                if (sql.Password.Length != 0 || new FileInfo(passwordFile).Length is < 1 or > 4096)
                    throw new InvalidOperationException("Use only the protected development SQL password file.");
                var password = ProtectedData.Unprotect(File.ReadAllBytes(passwordFile),
                    "AvklareRecon:WebSql:v1"u8.ToArray(), DataProtectionScope.CurrentUser);
                try { sql.Password = System.Text.Encoding.UTF8.GetString(password); }
                finally { CryptographicOperations.ZeroMemory(password); }
                connection = sql.ConnectionString;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
            {
                throw new InvalidOperationException("The protected WebSql password file could not be opened by this Windows account.");
            }
        }
        return new(connection, new(Required("Endpoint"), Required("Server"), Required("Database"),
            Required("Principal"), Required("ReleaseHash"), local, WebRuntime: true, SharedMemoryDevelopment: passwordFile is not null));
    }

    public async Task VerifyAsync(CancellationToken token)
    {
        try
        {
            var identity = new IdentityDatabase(Connection, Authorization);
            await using var connection = identity.CreateConnection();
            await connection.OpenAsync(token);
            await identity.VerifyAsync(connection, token);
            await using (await new PortfolioDatabase(Connection, Authorization).OpenAsync(token)) { }
            await using (await new OpeningDatabase(Connection, Authorization).OpenAsync(token)) { }
        }
        catch (InvalidOperationException error)
        {
            // These messages can originate in the SQL client. Publish only application-owned diagnostics.
            var guidance = error.Message switch
            {
                "Identity SQL target mismatch." or "Identity SQL principal mismatch." =>
                    "The database or effective SQL user differs from the approved WebSql settings.",
                "Identity requires the independently authorized Identity release." =>
                    "The database does not match the approved Web release and manifest hash.",
                "The SQL login must have only the restricted Web runtime role." or "Unexpected Web runtime role grants." =>
                    "Verify the dedicated SQL user and exact AvklareWebRuntime grants.",
                _ => "Check the target, approved release, restricted SQL user and schema permissions."
            };
            throw new InvalidOperationException("Web SQL startup check failed. " + guidance);
        }
        catch (Exception error) when (error is ArgumentException or Microsoft.Data.SqlClient.SqlException)
        {
            throw new InvalidOperationException("Web SQL startup check failed. Check the connection settings, SQL availability and TLS trust.");
        }
    }
}
