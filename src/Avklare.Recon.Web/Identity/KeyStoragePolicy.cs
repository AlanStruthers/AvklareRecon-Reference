using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Win32.SafeHandles;

namespace Avklare.Recon.Web.Identity;

public static class KeyStoragePolicy
{
    public static KeyStorageAccess OpenChecked(string directory,string contentRoot,string? binaryRoot=null,string? webRoot=null)
    {
        if(!OperatingSystem.IsWindows()) throw new InvalidOperationException("Effective key storage verification is supported only on Windows local ACL filesystems.");
        return WindowsKeyStorage.OpenChecked(directory,contentRoot,binaryRoot??AppContext.BaseDirectory,webRoot);
    }
}

public sealed class KeyStorageAccess : IDisposable
{
    internal readonly List<SafeFileHandle> Handles=[];
    public string Directory {get;internal set;}="";
    public void Dispose() { for(var i=Handles.Count-1;i>=0;i--) Handles[i].Dispose(); Handles.Clear(); }
}

// A bounded, conservative Windows policy: reject ambiguous/conditional ACLs and unsafe
// grants rather than guessing that another ACE or provider control makes them harmless.
[SupportedOSPlatform("windows")]
internal static class WindowsKeyStorage
{
    private const uint ReadControl=0x20000,ReadAttributes=0x80,DirectoryFlags=0x02000000,OpenReparse=0x00200000;
    private const string SystemSid="S-1-5-18",AdministratorsSid="S-1-5-32-544",CreatorOwnerSid="S-1-3-0";
    private const string InstallerSid="S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const uint AncestorMutation=(uint)(FileSystemRights.WriteData|FileSystemRights.WriteAttributes|FileSystemRights.WriteExtendedAttributes|
        FileSystemRights.Delete|FileSystemRights.DeleteSubdirectoriesAndFiles|FileSystemRights.ChangePermissions|FileSystemRights.TakeOwnership);

    public static KeyStorageAccess OpenChecked(string directory,string contentRoot,string binaryRoot,string? webRoot)
    {
        var lease=new KeyStorageAccess();
        try
        {
            using var identity=WindowsIdentity.GetCurrent(TokenAccessLevels.Query|TokenAccessLevels.Duplicate);
            var sid=identity.User?.Value ?? throw Unsafe("missing process identity");
            lease.Directory=OpenChain(directory,lease,sid,true);
            foreach(var published in new[]{contentRoot,binaryRoot,webRoot}.Where(p=>p is not null).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var resolved=OpenChain(published!,lease,sid,false);
                if(Within(lease.Directory,resolved)||Within(resolved,lease.Directory)) throw Unsafe("key storage overlaps application content");
            }
            foreach(var path in System.IO.Directory.EnumerateFileSystemEntries(lease.Directory))
            {
                var handle=Open(path); lease.Handles.Add(handle);
                var info=Information(handle);
                if((info.Attributes&(uint)(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0 || info.Links!=1)
                    throw Unsafe("key entries must be regular files without redirects or hard links");
                ValidateAcl(handle,sid,true,false);
                RequireAccess(handle,identity.AccessToken,(uint)(FileSystemRights.Read|FileSystemRights.Write|FileSystemRights.Delete));
            }
            RequireAccess(lease.Handles.First(h=>FinalPath(h)==lease.Directory),identity.AccessToken,
                (uint)(FileSystemRights.Modify|FileSystemRights.ReadPermissions));
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }
    private static bool Within(string path,string root) => path.Equals(root,StringComparison.OrdinalIgnoreCase)||
        path.StartsWith(root.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase);
    private static string OpenChain(string path,KeyStorageAccess lease,string sid,bool privateChain)
    {
        if(!Path.IsPathFullyQualified(path)||path.StartsWith("\\",StringComparison.Ordinal)||path[2..].Contains(':')) throw Unsafe("a local absolute DOS path is required");
        var full=Path.GetFullPath(path); var chain=new List<string>();
        for(var node=new DirectoryInfo(full);node is not null;node=node.Parent) chain.Add(node.FullName);
        chain.Reverse(); string? previous=null;
        foreach(var item in chain)
        {
            var handle=Open(item); lease.Handles.Add(handle); var info=Information(handle);
            if((info.Attributes&(uint)FileAttributes.Directory)==0||(info.Attributes&(uint)FileAttributes.ReparsePoint)!=0)
                throw Unsafe("redirected or missing directory ancestor");
            var resolved=FinalPath(handle);
            if(previous is null)
            {
                if(resolved.TrimEnd('\\')!=Path.GetPathRoot(resolved)!.TrimEnd('\\')||Native.GetDriveType(Path.GetPathRoot(resolved)!)!=3)
                    throw Unsafe("redirected, network or removable root");
            }
            else if(!string.Equals(Path.GetDirectoryName(resolved.TrimEnd('\\'))?.TrimEnd('\\'),previous.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase))
                throw Unsafe("ancestor resolution is inconsistent");
            if(privateChain) ValidateAcl(handle,sid,item==chain[^1],true);
            previous=resolved;
        }
        return previous ?? throw Unsafe("missing directory");
    }
    private static SafeFileHandle Open(string path)
    {
        // No DELETE sharing: hold the checked ancestors/files against replacement throughout
        // repository I/O or the HTTP request. No privilege escalation or ACL repair is attempted.
        var handle=Native.CreateFile(path,ReadControl|ReadAttributes,3,IntPtr.Zero,3,DirectoryFlags|OpenReparse,IntPtr.Zero);
        if(handle.IsInvalid) {handle.Dispose(); throw Unsafe("directory/file handle cannot be established",Marshal.GetLastWin32Error());}
        if(Native.GetFileType(handle)!=1) {handle.Dispose(); throw Unsafe("storage is not a disk filesystem");}
        return handle;
    }
    private static string FinalPath(SafeFileHandle handle)
    {
        var value=new StringBuilder(32768); var size=Native.GetFinalPathNameByHandle(handle,value,(uint)value.Capacity,0);
        if(size==0||size>=value.Capacity) throw Unsafe("resolved path cannot be established");
        var resolved=value.ToString();
        if(!resolved.StartsWith("\\\\?\\",StringComparison.Ordinal)||resolved.StartsWith("\\\\?\\UNC\\",StringComparison.OrdinalIgnoreCase))
            throw Unsafe("unsupported resolved namespace");
        resolved=Path.GetFullPath(resolved[4..]);
        return resolved.Length>3 ? resolved.TrimEnd('\\') : resolved;
    }
    private static Native.FileInformation Information(SafeFileHandle handle)
    {
        if(!Native.GetFileInformationByHandle(handle,out var info)) throw Unsafe("file identity cannot be established");
        var filesystem=new StringBuilder(64);
        if(!Native.GetVolumeInformationByHandle(handle,null,0,out _,out _,out var flags,filesystem,(uint)filesystem.Capacity)||
            (flags&8)==0||filesystem.ToString() is not ("NTFS" or "ReFS")) throw Unsafe("persistent local filesystem ACLs cannot be established");
        return info;
    }
    private static byte[] Descriptor(SafeFileHandle handle)
    {
        var error=Native.GetSecurityInfo(handle,1,7,out _,out _,out _,out _,out var descriptor);
        if(error!=0) throw Unsafe("security descriptor cannot be read",(int)error);
        try
        {
            var length=Native.GetSecurityDescriptorLength(descriptor);
            if(length==0||length>65536) throw Unsafe("unsupported security descriptor");
            var bytes=new byte[length]; Marshal.Copy(descriptor,bytes,0,bytes.Length); return bytes;
        }
        finally {Native.LocalFree(descriptor);}
    }
    private static void ValidateAcl(SafeFileHandle handle,string processSid,bool privateObject,bool directory)
    {
        var descriptor=new RawSecurityDescriptor(Descriptor(handle),0); var owner=descriptor.Owner?.Value;
        bool Trusted(string? value)=>value==processSid||value is SystemSid or AdministratorsSid;
        if(!Trusted(owner)&&(!(!privateObject&&owner==InstallerSid))) throw Unsafe("untrusted storage owner");
        var acl=descriptor.DiscretionaryAcl;
        if(acl is null||(descriptor.ControlFlags&ControlFlags.DiscretionaryAclPresent)==0) throw Unsafe("missing restrictive DACL");
        if(privateObject&&directory&&(descriptor.ControlFlags&ControlFlags.DiscretionaryAclProtected)==0)
            throw Unsafe("key directory must have an explicit protected DACL");
        foreach(GenericAce raw in acl)
        {
            if(raw is not CommonAce ace||ace.IsCallback||ace.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                throw Unsafe("unsupported or conditional access rule");
            if(ace.AceQualifier==AceQualifier.AccessDenied) continue;
            var inheritOnly=(ace.AceFlags&AceFlags.InheritOnly)!=0;
            if(Trusted(ace.SecurityIdentifier.Value)||ace.SecurityIdentifier.Value==InstallerSid&&!privateObject) continue;
            if(inheritOnly&&(!privateObject||ace.SecurityIdentifier.Value==CreatorOwnerSid)) continue;
            var mask=unchecked((uint)ace.AccessMask); var mapping=Native.Mapping; Native.MapGenericMask(ref mask,ref mapping);
            if(privateObject||!inheritOnly&&(mask&AncestorMutation)!=0) throw Unsafe("untrusted storage access or ancestor mutation authority");
        }
    }
    private static void RequireAccess(SafeFileHandle handle,SafeAccessTokenHandle process,uint required)
    {
        if(!Native.DuplicateToken(process,2,out var token)) throw Unsafe("effective token cannot be established");
        using(token)
        {
            var descriptor=Descriptor(handle); var mapping=Native.Mapping; var privilege=new byte[4096]; uint length=(uint)privilege.Length;
            if(!Native.AccessCheck(descriptor,token,required,ref mapping,privilege,ref length,out var granted,out var allowed)||!allowed||(granted&required)!=required)
                throw Unsafe("effective process access is insufficient or ambiguous",Marshal.GetLastWin32Error());
        }
    }
    private static InvalidOperationException Unsafe(string reason,int error=0) => new("Data Protection key storage refused: "+reason+(error==0 ? "." : " (Win32 "+error+")."));

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] internal struct GenericMapping {public uint Read,Write,Execute,All;}
        internal static GenericMapping Mapping=>new(){Read=0x120089,Write=0x120116,Execute=0x1200A0,All=0x1F01FF};
        [StructLayout(LayoutKind.Sequential)] internal struct FileInformation
        {
            public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME Creation,Access,Write;
            public uint Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;
        }
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,EntryPoint="CreateFileW")]
        internal static extern SafeFileHandle CreateFile(string path,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,EntryPoint="GetFinalPathNameByHandleW")]
        internal static extern uint GetFinalPathNameByHandle(SafeFileHandle handle,StringBuilder path,uint size,uint flags);
        [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetFileInformationByHandle(SafeFileHandle handle,out FileInformation information);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,EntryPoint="GetVolumeInformationByHandleW")]
        [return:MarshalAs(UnmanagedType.Bool)] internal static extern bool GetVolumeInformationByHandle(SafeFileHandle handle,StringBuilder? volume,uint volumeSize,out uint serial,out uint component,out uint flags,StringBuilder filesystem,uint filesystemSize);
        [DllImport("kernel32.dll")] internal static extern uint GetFileType(SafeFileHandle handle);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,EntryPoint="GetDriveTypeW")] internal static extern uint GetDriveType(string root);
        [DllImport("advapi32.dll")] internal static extern uint GetSecurityInfo(SafeFileHandle handle,uint type,uint information,out IntPtr owner,out IntPtr group,out IntPtr dacl,out IntPtr sacl,out IntPtr descriptor);
        [DllImport("advapi32.dll")] internal static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
        [DllImport("kernel32.dll")] internal static extern IntPtr LocalFree(IntPtr pointer);
        [DllImport("advapi32.dll")] internal static extern void MapGenericMask(ref uint mask,ref GenericMapping mapping);
        [DllImport("advapi32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DuplicateToken(SafeAccessTokenHandle token,int level,out SafeAccessTokenHandle duplicate);
        [DllImport("advapi32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
        internal static extern bool AccessCheck(byte[] descriptor,SafeAccessTokenHandle token,uint desired,ref GenericMapping mapping,byte[] privilege,ref uint privilegeLength,out uint granted,[MarshalAs(UnmanagedType.Bool)]out bool allowed);
    }
}

public sealed class CheckedKeyRepository(string directory,string contentRoot,ILoggerFactory logger,string? webRoot=null) : IXmlRepository
{
    private readonly object gate=new();
    public IReadOnlyCollection<XElement> GetAllElements()
    {
        lock(gate)
        {
            using var access=KeyStoragePolicy.OpenChecked(directory,contentRoot,webRoot:webRoot);
            return new FileSystemXmlRepository(new DirectoryInfo(access.Directory),logger).GetAllElements();
        }
    }
    public void StoreElement(XElement element,string friendlyName)
    {
        lock(gate)
        {
            using var access=KeyStoragePolicy.OpenChecked(directory,contentRoot,webRoot:webRoot);
            new FileSystemXmlRepository(new DirectoryInfo(access.Directory),logger).StoreElement(element,friendlyName);
            using var after=KeyStoragePolicy.OpenChecked(directory,contentRoot,webRoot:webRoot);
        }
    }
}
