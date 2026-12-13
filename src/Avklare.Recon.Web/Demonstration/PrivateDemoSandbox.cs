using System.Collections.Immutable;
using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;

namespace Avklare.Recon.Web.Demonstration;

internal enum DemoMode { Operator, Reader }

internal sealed record PrivateDemoRun(Guid Id, ImmutableArray<SampleWallet> Wallets);

internal sealed class PrivateDemoSession
{
    private readonly Lock gate = new();
    private DemoMode mode = DemoMode.Operator;
    private PrivateDemoRun? run;

    public (DemoMode Mode, PrivateDemoRun? Run) Read()
    {
        lock (gate)
            return (mode, run);
    }

    public void SwitchTo(DemoMode next)
    {
        lock (gate)
            mode = next;
    }

    public PrivateDemoRun? StartRun()
    {
        lock (gate)
        {
            if (mode != DemoMode.Operator)
                return null;

            return run ??= new(Guid.NewGuid(),
                NativeXrpSample.Reconcile(0, SampleCondition.Baseline).ToImmutableArray());
        }
    }
}

internal sealed class PrivateDemoSandbox : IDisposable
{
    public const string Path = "/demo-sandbox";
    private const string Cookie = "__Secure-AvklareRecon-Demo";
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);
    private readonly MemoryCache sessions = new(new MemoryCacheOptions { SizeLimit = 128 });

    public PrivateDemoSession? Find(HttpRequest request) =>
        request.Cookies[Cookie] is { Length: 64 } token &&
        sessions.TryGetValue<PrivateDemoSession>(token, out var session) ? session : null;

    public bool Start(HttpContext http)
    {
        if (Find(http.Request) is not null)
            return true;

        var token = RandomNumberGenerator.GetHexString(64);
        sessions.Set(token, new PrivateDemoSession(), new MemoryCacheEntryOptions
        {
            Size = 1,
            AbsoluteExpirationRelativeToNow = Lifetime
        });
        if (!sessions.TryGetValue(token, out _))
            return false;

        http.Response.Cookies.Append(Cookie, token, new CookieOptions
        {
            Path = Path,
            Secure = true,
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            MaxAge = Lifetime
        });
        return true;
    }

    public static string ResultPath(Guid id) => $"{Path}/runs/{id:D}";

    public static string WalletPath(string role) => $"{Path}/wallets/{role}";

    public void Dispose() => sessions.Dispose();
}
