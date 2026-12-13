using System.Net;
using Microsoft.AspNetCore.Antiforgery;

namespace Avklare.Recon.Web.Demonstration;

internal static class PrivateDemoEndpoints
{
    public static void MapPrivateDemoSandbox(this WebApplication app, bool loopbackHost)
    {
        var enabled = loopbackHost && app.Environment.IsDevelopment();
        app.UseWhen(http => http.Request.Path.StartsWithSegments(PrivateDemoSandbox.Path), branch =>
        {
            branch.Use(async (http, next) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (!enabled || !http.Request.IsHttps ||
                    http.Connection.RemoteIpAddress is not { } address ||
                    !IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address))
                {
                    http.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                await next(http);
            });
        });

        var sandboxRoutes = app.MapGroup(PrivateDemoSandbox.Path).AllowAnonymous();
        sandboxRoutes.MapGet("/wallets/{role}/camt053", (HttpContext http, PrivateDemoSandbox sandbox, string role) =>
            sandbox.Find(http.Request) is null ? Results.NotFound() : NativeXrpSampleFiles.Download(role));

        var actions = sandboxRoutes.MapGroup("");
        actions.AddEndpointFilter(async (invocation, next) =>
        {
            var http = invocation.HttpContext;
            var antiforgery = http.RequestServices.GetRequiredService<IAntiforgery>();
            if (!await antiforgery.IsRequestValidAsync(http))
                return Results.BadRequest();
            return await next(invocation);
        });
        actions.MapPost("/start", (HttpContext http, PrivateDemoSandbox sandbox) =>
            sandbox.Start(http) ? Results.LocalRedirect(PrivateDemoSandbox.Path) : Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
        actions.MapPost("/mode/{mode}", (HttpContext http, PrivateDemoSandbox sandbox, string mode) =>
        {
            if (sandbox.Find(http.Request) is not { } session)
                return Results.NotFound();
            switch (mode)
            {
                case "reader": session.SwitchTo(DemoMode.Reader); break;
                case "operator": session.SwitchTo(DemoMode.Operator); break;
                default: return Results.BadRequest();
            }
            return Results.LocalRedirect(PrivateDemoSandbox.Path);
        });
        actions.MapPost("/runs", (HttpContext http, PrivateDemoSandbox sandbox) =>
        {
            if (sandbox.Find(http.Request) is not { } session)
                return Results.NotFound();
            return session.StartRun() is { } run
                ? Results.LocalRedirect(PrivateDemoSandbox.ResultPath(run.Id))
                : Results.StatusCode(StatusCodes.Status403Forbidden);
        });
    }
}
