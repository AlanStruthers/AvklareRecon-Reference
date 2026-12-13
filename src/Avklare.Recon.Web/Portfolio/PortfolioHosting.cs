using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Avklare.Recon.Application;
using Avklare.Recon.Data;
using Avklare.Recon.Sources.Xrpl;
using Avklare.Recon.Web.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;

namespace Avklare.Recon.Web.Portfolio;

public static class PortfolioHosting
{
    public static void AddPortfolio(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton(sp=>
        {
            if (sp.GetService<WebSqlConfiguration>() is { } web)
                return new PortfolioDatabase(web.Connection, web.Authorization);
            var c=sp.GetRequiredService<IConfiguration>();
            return new PortfolioDatabase(c["Portfolio:Sql"]??"",new IdentityAuthorization(c["Portfolio:Endpoint"]??"",c["Portfolio:Server"]??"",
                c["Portfolio:Database"]??"",c["Portfolio:Principal"]??"",c["Portfolio:ReleaseHash"]??"",c.GetValue<bool>("Identity:LocalValidation")));
        });
        builder.Services.AddScoped<IWalletPortfolio,SqlWalletPortfolio>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<PortfolioSession>();
    }
    public static void MapPortfolio(this WebApplication app)
    {
        app.MapPost("/portfolio/change",async(HttpContext http,PortfolioSession session,IWalletPortfolio portfolio)=>
        {
            if(!AccessPolicies.IsActive(http.User) || !(http.User.IsInRole("Administrator")||http.User.IsInRole("Accountant"))) return Results.Forbid();
            try
            {
                var f=await http.Request.ReadFormAsync();
                string[] allowed=["__RequestVerificationToken","OperationId","Action","WalletId","ExpectedVersion","Address","Label","OpeningDate","Balances",
                    ..Enumerable.Range(0,16).SelectMany(i=>new[]{"Currency"+i,"Issuer"+i,"Quantity"+i})];
                if(f.Keys.Except(allowed,StringComparer.Ordinal).Any() || f.Any(p=>p.Value.Count!=1)) return Results.BadRequest("Invalid portfolio request.");
                var action=f["Action"].ToString();
                IReadOnlyList<OpeningDeclaration> balances;
                if(action is "Retire" or "Reactivate") balances=JsonSerializer.Deserialize<OpeningDeclaration[]>(f["Balances"].ToString())??throw new ArgumentException();
                else
                {
                    if(f.ContainsKey("Balances")) throw new ArgumentException();
                    var rows=new List<OpeningDeclaration>();
                    for(var i=0;i<16;i++)
                    {
                        var currency=f["Currency"+i].ToString();var issuer=f["Issuer"+i].ToString();var quantity=f["Quantity"+i].ToString();
                        if(quantity.Length==0){if(issuer.Length>0 || currency.Length>0 && currency!="XRP") throw new ArgumentException();continue;}
                        rows.Add(new(currency,issuer.Length==0?null:issuer,quantity));
                    }
                    balances=rows;
                }
                var command=new WalletCommand(Guid.Parse(f["OperationId"]!),action,Guid.Parse(f["WalletId"]!),long.Parse(f["ExpectedVersion"]!,CultureInfo.InvariantCulture),
                    f["Address"]!,f["Label"]!,DateTime.ParseExact(f["OpeningDate"]!,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None),
                    balances);
                var result=await portfolio.ExecuteAsync(session.Actor,XrplPortfolioDeclarations.Validate(command),http.RequestAborted);
                return Results.LocalRedirect("/wallets/"+result.WalletId);
            }
            catch(SqlException ex) when(ex.Number is >=51800 and <=51899) { return Results.BadRequest("The wallet request was refused. Reload to check current details, permissions and installation limits."); }
            catch(Exception ex) when(ex is ArgumentException or FormatException or OverflowException or JsonException) { return Results.BadRequest("Check the wallet address, opening date and exact declarations. Unsupported address and asset forms are not accepted."); }
        }).RequireAuthorization(AccessPolicies.Active);
    }
}

public sealed class PortfolioSession(IHttpContextAccessor context,UserManager<ApplicationUser> users)
{
    public ClaimsPrincipal User=>context.HttpContext?.User??throw new InvalidOperationException("Authenticated request required.");
    // Preserve the stamp in the original authenticated cookie. Never substitute the database's current stamp.
    public PortfolioActor Actor=>new(User.FindFirstValue(ClaimTypes.NameIdentifier)??throw new InvalidOperationException("Actor missing."),
        User.FindFirstValue(users.Options.ClaimsIdentity.SecurityStampClaimType)??throw new InvalidOperationException("Session stamp missing."));
    public bool CanWrite=>AccessPolicies.IsActive(User)&&(User.IsInRole("Administrator")||User.IsInRole("Accountant"));
}
