using System.Security.Cryptography;
using Avklare.Recon.Application;
using Xunit;

namespace Avklare.Recon.Application.Tests;

public sealed class OfflineOpeningTransportTests
{
    private static OfflineOpeningExchange Exchange(byte[]? request=null,byte[]? response=null)
    {
        request??=[123,125];response??=[123,125];return new(request,Convert.ToHexString(SHA256.HashData(request)),response,Convert.ToHexString(SHA256.HashData(response)));
    }
    [Fact]
    public async Task OfflineTransportCopiesBytesAndRequiresExactSequence()
    {
        var e=Exchange();var t=new OfflineOpeningTransport(new("offline://retained/capture",[e]));e.Response[0]=0;
        Assert.Equal(new byte[]{123,125},await t.SendAsync([123,125],CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(()=>t.SendAsync([123,125],CancellationToken.None));
        var other=new OfflineOpeningTransport(new("offline://retained/capture",[Exchange()]));
        await Assert.ThrowsAsync<InvalidDataException>(()=>other.SendAsync([123,32,125],CancellationToken.None));
    }
    [Theory]
    [InlineData("https://s.altnet.rippletest.net:51234/")][InlineData("http://localhost")][InlineData("file:///capture")]
    public void OfflineTransportRejectsAllLiveOrFileEndpoints(string endpoint)=>Assert.Throws<InvalidDataException>(()=>new OfflineOpeningTransport(new(endpoint,[Exchange()])));
    [Fact]
    public void OfflineTransportChecksDigestsCountsAndByteBudgetsBeforeDispatch()
    {
        Assert.Throws<InvalidDataException>(()=>new OfflineOpeningTransport(new("offline://x",[Exchange() with{ResponseSha256=new string('0',64)}])));
        Assert.Throws<InvalidDataException>(()=>new OfflineOpeningTransport(new("offline://x",Enumerable.Repeat(Exchange(),97).ToArray())));
        Assert.Throws<InvalidDataException>(()=>new OfflineOpeningTransport(new("offline://x",[Exchange(response:new byte[2097153])])));
        var large=Exchange(response:new byte[2097152]);
        Assert.Throws<InvalidDataException>(()=>new OfflineOpeningTransport(new("offline://x",Enumerable.Repeat(large,9).ToArray())));
    }
}
