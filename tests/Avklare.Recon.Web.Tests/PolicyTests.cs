using System.Security.Claims;
using Avklare.Recon.Data;
using Avklare.Recon.Web.Identity;
using Xunit;

namespace Avklare.Recon.Web.Tests;

public sealed class PolicyTests
{
    public static ClaimsPrincipal Actor(string id,string role,bool mfa=false,string? stamp=null,bool active=true) => new(new ClaimsIdentity(
        new[]{new Claim(ClaimTypes.NameIdentifier,id),new Claim(ClaimTypes.Name,id),new Claim(ClaimTypes.Role,role),
            new Claim("avklare:active",active?"true":"false"),new Claim("AspNet.Identity.SecurityStamp",stamp??"test-stamp")}
            .Concat(mfa ? [new Claim("amr","mfa")] : Array.Empty<Claim>()),"test"));
    [Theory]
    [InlineData("Administrator",true)][InlineData("Accountant",true)][InlineData("Viewer",false)]
    public void EveryRoleRespectsOwnershipAndSharedSampleImmutability(string role,bool writes)
    {
        var actor=Actor("alice",role,true);
        Assert.True(AccessPolicies.Owns(actor,new("alice"),false));
        Assert.Equal(writes,AccessPolicies.Owns(actor,new("alice"),true));
        Assert.False(AccessPolicies.Owns(actor,new("bob"),false));
        Assert.False(AccessPolicies.Owns(actor,new("bob"),true));
        Assert.True(AccessPolicies.Owns(actor,new(null,true),false));
        Assert.False(AccessPolicies.Owns(actor,new(null,true),true));
        Assert.False(AccessPolicies.Owns(actor,new(null),false));
        Assert.False(AccessPolicies.Owns(actor,new("bob",true),false));
    }
    [Theory]
    [InlineData("Administrator",true,true)][InlineData("Administrator",false,false)]
    [InlineData("Accountant",true,false)][InlineData("Viewer",true,false)][InlineData("Invented",true,false)]
    public void AdministrationRequiresActualMfaAndFixedRole(string role,bool mfa,bool permitted)
        =>Assert.Equal(permitted,AccessPolicies.CanManage(Actor("alice",role,mfa)));
    [Fact]
    public void AnonymousAndInactiveCannotReadEvenSamples()
    {
        Assert.False(AccessPolicies.Owns(new ClaimsPrincipal(),new(null,true),false));
        Assert.False(AccessPolicies.Owns(Actor("alice","Administrator",true,active:false),new(null,true),false));
        Assert.False(typeof(ISqlConnectionFactory).IsAssignableFrom(typeof(IdentityDatabase)));
    }
    [Theory]
    [InlineData("//evil.example")][InlineData("/\\evil.example")][InlineData("https://evil.example")]
    [InlineData("/\r\nLocation: evil")][InlineData("")]
    [InlineData("/%2fevil.example")]
    public void RedirectsCannotLeaveOrigin(string returnUrl)=>Assert.Equal("/",AccountEndpoints.SafeReturn(returnUrl));
    [Fact] public void LocalRedirectRemainsLocal()=>Assert.Equal("/settings",AccountEndpoints.SafeReturn("/settings"));
    [Theory]
    [InlineData("Server=other;Database=AvklareRecon_IdentityTest;Integrated Security=true;Encrypt=true;TrustServerCertificate=true")]
    [InlineData("Server=ALGIEBA;Database=AvklareRecon;Integrated Security=true;Encrypt=true;TrustServerCertificate=true")]
    [InlineData("Server=ALGIEBA;Database=AvklareRecon_IdentityTest;Integrated Security=true;Encrypt=false;TrustServerCertificate=true")]
    public void UnauthorizedIdentityConnectionIsRejectedBeforeOpening(string connection)=>Assert.Throws<ArgumentException>(()=>new IdentityDatabase(connection,
        new("ALGIEBA","ALGIEBA","AvklareRecon_IdentityTest","runtime",new string('a',64),true)));
}
