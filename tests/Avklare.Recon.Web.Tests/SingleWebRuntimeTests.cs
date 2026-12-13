using System.Net;
using System.Security.Cryptography;
using Avklare.Recon.Data;
using Avklare.Recon.Web.Identity;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed class SingleWebRuntimeTests
{
    [Fact]
    public async Task OneRestrictedRoleSignsInAndReadsOwnedRoutesWithoutWorkerOrFinancialAccess()
    {
        const string database = "AvklareRecon_IdentityTest";
        var connectionString = SqlFoundation.TestConnection(database);
        var release = SqlFoundation.Manifest.ReleaseHash(WebRuntimeSecurity.Release);
        await using var operatorConnection = await SqlFoundation.Migration(database, WebRuntimeSecurity.Release).OpenMigrationAsync();
        Assert.Equal(WebRuntimeSecurity.Release, await operatorConnection.ExecuteScalarAsync<int>(
            "SELECT Version FROM dbo.AvklareDeploymentRelease WHERE Stream='avklare-curated-v1'"));
        var principal = "Mission020_" + Guid.NewGuid().ToString("N");
        await operatorConnection.ExecuteAsync($"CREATE USER [{principal}] WITHOUT LOGIN; ALTER ROLE AvklareWebRuntime ADD MEMBER [{principal}];");
        try
        {
            var authorization = new IdentityAuthorization("ALGIEBA", "ALGIEBA", database, principal, release, true, WebRuntime: true);
            Task ActAsTestUser(SqlConnection connection, CancellationToken token) =>
                connection.ExecuteAsync(new CommandDefinition($"EXECUTE AS USER='{principal}'", cancellationToken: token));

            var identity = new IdentityDatabase(connectionString, authorization, ActAsTestUser);
            var portfolio = new PortfolioDatabase(connectionString, authorization, ActAsTestUser);
            var opening = new OpeningDatabase(connectionString, authorization, false, ActAsTestUser);
            await using (await opening.OpenAsync()) { }
            await using (var connection = await portfolio.OpenAsync())
            {
                foreach (var denied in new[]
                {
                    "SELECT TOP(0) * FROM capture.Record", "SELECT TOP(0) * FROM statement.Snapshot",
                    "SELECT TOP(0) * FROM verification.Publication", "SELECT TOP(0) * FROM portfolio.Wallet",
                    "SELECT TOP(0) * FROM opening.Job", "EXEC opening.Work @Action='Claim',@Worker=NULL",
                    "EXEC managed.Owner @Action='Read'"
                })
                    await Assert.ThrowsAsync<SqlException>(() => connection.ExecuteAsync(denied));
                Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                    "SELECT HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CREATE TABLE')"));
            }
            Assert.Throws<ArgumentException>(() => new OpeningDatabase(connectionString, authorization, worker: true));
            var standalone = new IdentityDatabase(connectionString, authorization);
            await using (var connection = standalone.CreateConnection())
            {
                await connection.OpenAsync();
                await Assert.ThrowsAsync<InvalidOperationException>(() => standalone.VerifyAsync(connection));
            }

            var settings = new Dictionary<string, string?>
            {
                ["Identity__PublicOrigin"] = "https://localhost",
                ["Identity__KeysDirectory"] = PrivateStorageFixture.Directory("mission020-web"),
                ["Identity__ApplicationName"] = "AvklareRecon:Mission020:SingleWebRuntimeTest",
                ["Identity__KeyProtection"] = "DpapiCurrentUser",
                ["Identity__LocalValidation"] = "true"
            };
            var prior = settings.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
            foreach (var (key, value) in settings) Environment.SetEnvironmentVariable(key, value);
            try
            {
                using var factory = new ReconFactory(release);
                using var app = factory.WithWebHostBuilder(host => host.ConfigureServices(services =>
                {
                    services.RemoveAll<IdentityDatabase>(); services.AddSingleton(identity);
                    services.RemoveAll<PortfolioDatabase>(); services.AddSingleton(portfolio);
                    services.RemoveAll<OpeningDatabase>(); services.AddSingleton(opening);
                }));
                using var client = app.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
                using var scope = app.Services.CreateScope();
                var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var account = new ApplicationUser
                {
                    UserName = "mission020-web-" + Guid.NewGuid().ToString("N"),
                    DisplayName = "Mission 020 validation",
                    IsActive = true
                };
                var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
                Assert.True((await users.CreateAsync(account, password)).Succeeded);
                Assert.True((await users.AddToRoleAsync(account, AccessPolicies.Viewer)).Succeeded);
                Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/wallets")).StatusCode);
                using var signIn = await HttpSecurityTests.Post(client, "/account/login", "/account/login",
                    new() { ["login"] = account.UserName, ["password"] = password, ["returnUrl"] = "/wallets" });
                Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
                Assert.Equal("/wallets", signIn.Headers.Location?.OriginalString);
                Assert.Contains("Wallet portfolio", await client.GetStringAsync("/wallets"));
                Assert.Contains("Sample CAMT.053 files", await client.GetStringAsync("/statements"));
            }
            finally
            {
                foreach (var (key, value) in prior) Environment.SetEnvironmentVariable(key, value);
            }
        }
        finally
        {
            await operatorConnection.ExecuteAsync($"DROP USER [{principal}];");
        }
    }
}
