using Avklare.Recon.Web.Identity;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed class HostingTests
{
    [Fact]
    public void MissingConfigurationDoesNotFallBackToUnsafeDefaults()=>Assert.Throws<InvalidOperationException>(()=>IdentityHosting.Read(new ConfigurationBuilder().Build(),AppContext.BaseDirectory));
    [Theory]
    [InlineData("Identity:PublicOrigin","http://localhost")]
    [InlineData("Identity:PublicOrigin","https://localhost/path")]
    [InlineData("Identity:PublicOrigin","https://localhost/#fragment")]
    [InlineData("Identity:KeyProtection","Plaintext")]
    [InlineData("Identity:LocalValidation","false")]
    [InlineData("ASPNETCORE_FORWARDEDHEADERS_ENABLED","true")]
    public void UnsafeKeysOriginAndForwardedHeadersAreRejected(string key,string value)
    {
        var path=Path.Combine(Path.GetTempPath(),"AvklareRecon-Hosting-Validation"); Directory.CreateDirectory(path);
        var config=new Dictionary<string,string?> { ["Identity:PublicOrigin"]="https://localhost",["Identity:KeysDirectory"]=path,
            ["Identity:ApplicationName"]="AvklareRecon:HostingTests",["Identity:KeyProtection"]="DpapiCurrentUser",["Identity:LocalValidation"]="true" };
        config[key]=value; Assert.Throws<InvalidOperationException>(()=>IdentityHosting.Read(new ConfigurationBuilder().AddInMemoryCollection(config).Build(),AppContext.BaseDirectory));
    }
    [Fact]
    public void PublishedDirectoryIsNeverUsedForKeyPersistence()
    {
        var config=new Dictionary<string,string?> { ["Identity:PublicOrigin"]="https://localhost",["Identity:KeysDirectory"]=AppContext.BaseDirectory,
            ["Identity:ApplicationName"]="AvklareRecon:HostingTests",["Identity:KeyProtection"]="DpapiCurrentUser",["Identity:LocalValidation"]="true" };
        Assert.Throws<InvalidOperationException>(()=>IdentityHosting.Read(new ConfigurationBuilder().AddInMemoryCollection(config).Build(),AppContext.BaseDirectory));
    }
}
