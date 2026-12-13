using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Avklare.Recon.Web.Tests;

internal static class PrivateStorageFixture
{
    private static readonly Lazy<string> root=new(CreateRoot);
    public static string Root=>root.Value;
    public static string Directory(string label)
    {
        if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Security validation requires Windows ACLs.");
        var path=Path.Combine(Root,label+"-"+Guid.NewGuid().ToString("N"));
        CreatePrivate(path); return path;
    }
    private static string CreateRoot()
    {
        if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"AvklareRecon-Mission015-Security-"+Guid.NewGuid().ToString("N"));
        CreatePrivate(path); return path;
    }
    [SupportedOSPlatform("windows")]
    internal static void CreatePrivate(string path)
    {
        var security=new DirectorySecurity(); security.SetAccessRuleProtection(true,false);
        using var user=WindowsIdentity.GetCurrent(); security.SetOwner(user.User!);
        foreach(var sid in new[]{user.User!,new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null),new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null)})
            security.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        // Only new mission-owned paths are provisioned. Never repair an existing directory.
        if(System.IO.Directory.Exists(path)) throw new InvalidOperationException("Private fixture directory already exists.");
        new DirectoryInfo(path).Create(security);
    }
}
