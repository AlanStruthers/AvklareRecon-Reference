using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Xml.Linq;
using Avklare.Recon.Web.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Avklare.Recon.Web.Tests;

[SupportedOSPlatform("windows")]
public sealed class KeyStorageTests
{
    private static string Private(string label)=>PrivateStorageFixture.Directory(label);
    internal static FileSystemAccessRule BroadRead=>new(new SecurityIdentifier(WellKnownSidType.WorldSid,null),FileSystemRights.ReadAndExecute,
        InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow);
    internal static void Rule(string path,FileSystemAccessRule rule,bool add)
    {
        var info=new DirectoryInfo(path); var security=info.GetAccessControl();
        if(add) security.AddAccessRule(rule); else security.RemoveAccessRuleSpecific(rule);
        info.SetAccessControl(security);
    }
    [Fact]
    public void ProtectedDirectoryAndInheritedPrivateFilesAreUsable()
    {
        var directory=Private("positive");
        var repository=new CheckedKeyRepository(directory,AppContext.BaseDirectory,NullLoggerFactory.Instance);
        repository.StoreElement(new XElement("sample","test-only"),"sample");
        Assert.Single(repository.GetAllElements());
        using var access=KeyStoragePolicy.OpenChecked(directory,AppContext.BaseDirectory);
        Assert.Equal(Path.GetFullPath(directory),access.Directory,StringComparer.OrdinalIgnoreCase);
    }
    [Fact]
    public void PublicReadsOrWritesAreRejectedEvenWithProtectedLeafAcl()
    {
        var directory=Private("public-leaf"); var rule=BroadRead; Rule(directory,rule,true);
        Assert.Throws<InvalidOperationException>(()=>KeyStoragePolicy.OpenChecked(directory,AppContext.BaseDirectory));
        Rule(directory,rule,false);
        using var safe=KeyStoragePolicy.OpenChecked(directory,AppContext.BaseDirectory);
    }
    [Fact]
    public void InheritedAndFutureChildGrantsAreRejected()
    {
        var parent=Private("inheritance"); var inherited=Path.Combine(parent,"inherited"); Directory.CreateDirectory(inherited);
        Assert.Throws<InvalidOperationException>(()=>KeyStoragePolicy.OpenChecked(inherited,AppContext.BaseDirectory));
        var leaf=Private("future-files");
        Rule(leaf,new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid,null),FileSystemRights.Read,
            InheritanceFlags.ObjectInherit,PropagationFlags.InheritOnly,AccessControlType.Allow),true);
        Assert.Throws<InvalidOperationException>(()=>KeyStoragePolicy.OpenChecked(leaf,AppContext.BaseDirectory));
    }
    [Fact]
    public void ProtectedLeafDoesNotExcuseWritableAncestor()
    {
        var parent=Private("writable-parent"); var leaf=Path.Combine(parent,"keys"); PrivateStorageFixture.CreatePrivate(leaf);
        Rule(parent,new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid,null),FileSystemRights.Modify,AccessControlType.Allow),true);
        Assert.Throws<InvalidOperationException>(()=>KeyStoragePolicy.OpenChecked(leaf,AppContext.BaseDirectory));
    }
    [Fact]
    public void EffectiveProcessDenialFailsDespiteTrustedAllowRules()
    {
        var leaf=Private("denied-process"); using var user=WindowsIdentity.GetCurrent();
        Rule(leaf,new FileSystemAccessRule(user.User!,FileSystemRights.Write|FileSystemRights.Delete,AccessControlType.Deny),true);
        Assert.Throws<InvalidOperationException>(()=>KeyStoragePolicy.OpenChecked(leaf,AppContext.BaseDirectory));
    }
    [Fact]
    public void ExistingKeyFilesMustAlsoBePrivate()
    {
        var leaf=Private("public-file"); var file=Path.Combine(leaf,"sample.xml"); File.WriteAllText(file,"<sample />");
        var info=new FileInfo(file); var security=info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid,null),FileSystemRights.Read,AccessControlType.Allow)); info.SetAccessControl(security);
        Assert.Throws<InvalidOperationException>(()=>KeyStoragePolicy.OpenChecked(leaf,AppContext.BaseDirectory));
    }
    [Fact]
    public void ResolvedContentSeparationUsesBoundariesInBothDirections()
    {
        var root=Private("content"); var published=Path.Combine(root,"app"); PrivateStorageFixture.CreatePrivate(published);
        var child=Path.Combine(published,"private"); PrivateStorageFixture.CreatePrivate(child);
        Assert.Throws<InvalidOperationException>(()=>KeyStoragePolicy.OpenChecked(child,published));
        Assert.Throws<InvalidOperationException>(()=>KeyStoragePolicy.OpenChecked(root,published));
        var sibling=Path.Combine(root,"app-sibling"); PrivateStorageFixture.CreatePrivate(sibling);
        using var allowed=KeyStoragePolicy.OpenChecked(sibling,published);
    }
    [Fact]
    public void ConfiguredExternalWebRootCannotContainKeyStorage()
    {
        var webRoot=Private("external-webroot"); var keys=Path.Combine(webRoot,"keys"); PrivateStorageFixture.CreatePrivate(keys);
        Assert.Throws<InvalidOperationException>(()=>KeyStoragePolicy.OpenChecked(keys,AppContext.BaseDirectory,webRoot:webRoot));
    }
    [Fact]
    public void RedirectedAncestorsAndAliasesIntoPublishedContentAreRejected()
    {
        var root=Private("junction"); var published=Path.Combine(root,"published"); PrivateStorageFixture.CreatePrivate(published);
        var keys=Path.Combine(published,"keys"); PrivateStorageFixture.CreatePrivate(keys);
        var link=Path.Combine(root,"alias");
        var start=new ProcessStartInfo("cmd.exe"){UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var value in new[]{"/c","mklink","/J",link,published}) start.ArgumentList.Add(value);
        using var process=Process.Start(start)!; process.WaitForExit(); Assert.Equal(0,process.ExitCode);
        Assert.Throws<InvalidOperationException>(()=>KeyStoragePolicy.OpenChecked(Path.Combine(link,"keys"),published));
        Assert.Throws<InvalidOperationException>(()=>KeyStoragePolicy.OpenChecked(link,AppContext.BaseDirectory));
    }
    [Fact]
    public void CheckedAncestorsCannotBeRenamedWhileStorageLeaseIsHeld()
    {
        var parent=Private("held-parent"); var keys=Path.Combine(parent,"keys"); PrivateStorageFixture.CreatePrivate(keys);
        using var lease=KeyStoragePolicy.OpenChecked(keys,AppContext.BaseDirectory);
        Assert.Throws<IOException>(()=>Directory.Move(parent,parent+"-renamed"));
    }
    [Fact]
    public void RepositoryRechecksPermissionDriftBeforeReadingCachedDirectory()
    {
        var leaf=Private("repository-drift"); var repository=new CheckedKeyRepository(leaf,AppContext.BaseDirectory,NullLoggerFactory.Instance);
        repository.StoreElement(new XElement("sample"),"sample"); var rule=BroadRead; Rule(leaf,rule,true);
        Assert.Throws<InvalidOperationException>(()=>repository.GetAllElements());
        Rule(leaf,rule,false); Assert.Single(repository.GetAllElements());
    }
    [Fact]
    public void NetworkAndDeviceNamespacesFailBeforeRemoteAccess()
    {
        Assert.Throws<InvalidOperationException>(()=>KeyStoragePolicy.OpenChecked(@"\\unqualified-server\keys",AppContext.BaseDirectory));
        Assert.Throws<InvalidOperationException>(()=>KeyStoragePolicy.OpenChecked(@"\\?\C:\keys",AppContext.BaseDirectory));
    }
}
