using System.Text.Json;
using Avklare.Recon.Web.Identity;
using Avklare.Recon.Web.Portfolio;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Web.Demonstration;

internal static class GuidedDemoEndpoints
{
    public static void MapGuidedDemo(this WebApplication app)
    {
        if (app.Services.GetRequiredService<ManagedWalletSettings>() is not { GuidedDemo: true, Live: false, FundingEpoch: { } epoch })
            return;
        app.MapPost("/wallets/managed/demo/run", async (HttpContext http, PortfolioSession session, GuidedDemo demo) =>
        {
            if (!session.CanWrite)
                return Results.Forbid();
            var token = http.RequestAborted;
            try
            {
                var form = await http.Request.ReadFormAsync(token);
                string[] keys = ["__RequestVerificationToken", "RunId", "FundingA", "FundingB"];
                if (form.Keys.Except(keys, StringComparer.Ordinal).Any() || form.Any(field => field.Value.Count != 1) ||
                    !Guid.TryParseExact(form["RunId"].ToString(), "D", out var run) || run == Guid.Empty ||
                    !Guid.TryParseExact(form["FundingA"].ToString(), "D", out var a) || a == Guid.Empty ||
                    !Guid.TryParseExact(form["FundingB"].ToString(), "D", out var b) || b == Guid.Empty || a == b)
                    return Results.LocalRedirect("/wallets/managed?demoProblem=selection");
                await demo.RunAsync(session.Actor, run, a, b, epoch, token);
                return Results.LocalRedirect($"/wallets/managed?demoRun={run:D}#demo-result");
            }
            catch (SqlException error) when (error.Number is >= 52100 and <= 52105 or 51802 or 2812 or -2)
            {
                if (error.Number == 51802)
                    return Results.Forbid();
                var problem = error.Number switch
                {
                    52102 or 52105 => "funding",
                    52101 or 52103 => "already-used",
                    52104 => "capacity",
                    2812 => "installation",
                    -2 => "pending",
                    _ => "selection"
                };
                return Results.LocalRedirect("/wallets/managed?demoProblem=" + problem + "#guided-demo");
            }
            catch (Exception error) when (error is InvalidDataException or JsonException)
            {
                return Results.LocalRedirect("/wallets/managed?demoProblem=evidence#guided-demo");
            }
        }).RequireAuthorization(AccessPolicies.Active);
    }
}
