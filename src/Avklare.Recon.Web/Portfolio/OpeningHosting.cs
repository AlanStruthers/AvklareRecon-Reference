using System.Globalization;
using Avklare.Recon.Application;
using Avklare.Recon.Data;
using Avklare.Recon.Web.Identity;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Web.Portfolio;

public static class OpeningHosting
{
    public static void AddOpeningObservations(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton(sp =>
        {
            if (sp.GetService<WebSqlConfiguration>() is { } web)
                return new OpeningDatabase(web.Connection, web.Authorization);
            var c = sp.GetRequiredService<IConfiguration>();
            return new OpeningDatabase(c["Opening:Sql"] ?? "", new IdentityAuthorization(c["Opening:Endpoint"] ?? "", c["Opening:Server"] ?? "",
                c["Opening:Database"] ?? "", c["Opening:Principal"] ?? "", c["Opening:ReleaseHash"] ?? "", c.GetValue<bool>("Identity:LocalValidation")));
        });
        builder.Services.AddScoped<IOpeningObservations, SqlOpeningObservations>();
    }
    public static void MapOpeningObservations(this WebApplication app)
    {
        app.MapPost("/portfolio/opening", async (HttpContext http, PortfolioSession session, IOpeningObservations observations) =>
        {
            if (!session.CanWrite) return Results.Forbid();
            try
            {
                var f = await http.Request.ReadFormAsync(http.RequestAborted);
                string[] keys = ["__RequestVerificationToken", "Action", "OperationId", "WalletId", "Version", "JobId", "Confirm"];
                if (f.Keys.Except(keys, StringComparer.Ordinal).Any() || f.Any(p => p.Value.Count != 1)) return Results.BadRequest("Invalid opening request.");
                var wallet = Guid.Parse(f["WalletId"]!); var operation = Guid.Parse(f["OperationId"]!);
                if (f["Action"] == "Reserve") await observations.ReserveAsync(session.Actor, operation, wallet, long.Parse(f["Version"]!, CultureInfo.InvariantCulture), http.RequestAborted);
                else if (f["Action"] == "Accept" && f["Confirm"] == "accept-observed-balances")
                    await observations.AcceptAsync(session.Actor, operation, Guid.Parse(f["JobId"]!), http.RequestAborted);
                else return Results.BadRequest("Explicit acceptance is required.");
                return Results.LocalRedirect($"/wallets/{wallet}/observations");
            }
            catch (SqlException e) when (e.Number is >= 51800 and <= 51999) { return Results.BadRequest("Opening request refused. Reload to check authority, revisions, generation and capacity."); }
            catch (Exception e) when (e is ArgumentException or FormatException or OverflowException) { return Results.BadRequest("Invalid opening request."); }
        }).RequireAuthorization(AccessPolicies.Active);
    }
}
