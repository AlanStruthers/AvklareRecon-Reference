param(
    [Parameter(Mandatory)][ValidateSet('Verify','Key','Protect')][string]$Mode,
    [Parameter(Mandatory)][ValidateSet('provision','preflight','requalification','execute','qualification')][string]$Purpose,
    [ValidateSet('A','B')][string]$Role,
    [string]$Address,
    [switch]$Requalified,
    [string]$AttemptId,
    [string]$SnapshotId,
    [switch]$Fresh
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$clear = $null
try {
    $root = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'AvklareRecon\019b'
    if ($Fresh) {
        if ($Purpose -notin @('provision','qualification','execute') -or $Requalified -or
            ($Purpose -eq 'execute' -and -not $SnapshotId)) { throw 'Fresh installation scope refused.' }
        $root = Join-Path (Split-Path -Parent $root) '019b-fresh'
    }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $trusted = @($identity.User.Value,'S-1-5-18','S-1-5-32-544')
        $installer = 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'
        $mutable = [Security.AccessControl.FileSystemRights]'WriteData, WriteAttributes, WriteExtendedAttributes, Delete, DeleteSubdirectoriesAndFiles, ChangePermissions, TakeOwnership'
        function Assert-PrivatePath([string]$Path,[bool]$Private,[bool]$Directory) {
            $item = Get-Item -LiteralPath $Path -Force
            if ($item.PSIsContainer -ne $Directory -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Paths must be local files and directories without redirects.'
            }
            $acl = Get-Acl -LiteralPath $Path
            $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
            if ($owner -notin $trusted -and ($Private -or $owner -ne $installer)) { throw 'Unexpected owner.' }
            if ($Private -and $Directory -and -not $acl.AreAccessRulesProtected) { throw 'Unprotected ACL.' }
            $raw = [Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(),0)
            if ($null -eq $raw.DiscretionaryAcl) { throw 'Missing DACL.' }
            foreach ($ace in $raw.DiscretionaryAcl) {
                if ($ace -isnot [Security.AccessControl.CommonAce] -or $ace.IsCallback) { throw 'Unqualified ACL.' }
                if ($ace.SecurityIdentifier.Value -in $trusted -or $ace.AceQualifier -eq 'AccessDenied') { continue }
                if ($ace.AceQualifier -ne 'AccessAllowed') { throw 'Unqualified ACL.' }
                $inheritOnly = ([int]$ace.AceFlags -band [int][Security.AccessControl.AceFlags]::InheritOnly) -ne 0
                if (-not $Private -and ($ace.SecurityIdentifier.Value -eq $installer -or $inheritOnly)) { continue }
                # Generic write/all on an ancestor is also a mutation grant.
                if ($Private -or ($ace.AccessMask -band ([int]$mutable -bor 0x50000000))) { throw 'Unexpected access.' }
            }
        }
        $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($root))
        if ($drive.DriveType -ne 'Fixed' -or $drive.DriveFormat -notin @('NTFS','ReFS')) {
            throw 'A fixed local ACL filesystem is required.'
        }
        for ($directory = [IO.DirectoryInfo]::new($root); $null -ne $directory; $directory = $directory.Parent) {
            Assert-PrivatePath $directory.FullName ($directory.FullName -eq $root) $true
        }
        $approvalName = "$Purpose-approval.json"
        if ($SnapshotId) {
            if ($Purpose -ne 'execute' -or $Requalified -or
                $SnapshotId -cnotmatch '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$' -or
                $SnapshotId -ceq '00000000-0000-0000-0000-000000000000') {
                throw 'Snapshot execution configuration refused.'
            }
            $approvalName = if ($Fresh) { 'execute-fresh-approval.json' } else { 'execute-snapshot-approval.json' }
            Assert-PrivatePath (Join-Path $root "qualification-$SnapshotId.jsonl") $true $false
            if (-not $Fresh) {
                foreach ($name in @('preflight-requalification.jsonl','execution.jsonl')) {
                    Assert-PrivatePath (Join-Path $root $name) $true $false
                }
            }
        }
        if ($Purpose -eq 'qualification') {
            if ($Mode -ne 'Verify' -or $AttemptId -cnotmatch '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$' -or
                $AttemptId -ceq '00000000-0000-0000-0000-000000000000') {
                throw 'Read-only qualification configuration refused.'
            }
            $approvalName = "qualification-$AttemptId-approval.json"
            if (-not $Fresh) {
                foreach ($name in @('preflight.jsonl','preflight-requalification.jsonl','execution.jsonl')) {
                    Assert-PrivatePath (Join-Path $root $name) $true $false
                }
            }
        } elseif ($AttemptId) { throw 'Attempt identifier refused.' }
        Assert-PrivatePath (Join-Path $root $approvalName) $true $false
        if ($Purpose -ne 'provision' -or $Mode -eq 'Protect') {
            Assert-PrivatePath (Join-Path $root 'provision.jsonl') $true $false
        }
        if ($Purpose -ne 'provision') {
            foreach ($name in @('A','B')) { Assert-PrivatePath (Join-Path $root "$name.dpapi") $true $false }
        }
        if (-not $Fresh -and $Purpose -in @('execute','requalification')) {
            Assert-PrivatePath (Join-Path $root 'preflight.jsonl') $true $false
        }
        if ($Requalified) {
            if ($Purpose -ne 'execute') { throw 'Requalification receipt check refused.' }
            Assert-PrivatePath (Join-Path $root 'preflight-requalification.jsonl') $true $false
        }
        if ($Mode -ne 'Verify') {
            if (-not [Console]::IsInputRedirected -or -not [Console]::IsOutputRedirected -or
                $env:AVKLARE_019B_KEY_PIPE -cnotmatch '^[a-f0-9]{64}$' -or
                [Console]::In.ReadLine() -cne $env:AVKLARE_019B_KEY_PIPE -or
                ($Mode -eq 'Key' -and $Purpose -ne 'execute') -or
                ($Mode -eq 'Protect' -and $Purpose -ne 'provision') -or
                $Role -notin @('A','B') -or $Address -cnotmatch '^r[1-9A-HJ-NP-Za-km-z]{24,34}$') {
                throw 'Key read refused.'
            }
            Add-Type -AssemblyName System.Security
            $path = Join-Path $root "$Role.dpapi"
            $installation = if ($Fresh) { '019b-fresh' } else { '019b' }
            $entropy = [Text.Encoding]::UTF8.GetBytes("avklare-$installation-$Role-$Address")
            $scope = [Security.Cryptography.DataProtectionScope]::CurrentUser
            if ($Mode -eq 'Protect') {
                $rawSeed = [Console]::In.ReadLine()
                if ($rawSeed -cnotmatch '^sEd[1-9A-HJ-NP-Za-km-z]{20,33}$') { throw 'Invalid seed input.' }
                $clear = [Text.Encoding]::ASCII.GetBytes($rawSeed)
                $rawSeed = $null
                $cipher = [Security.Cryptography.ProtectedData]::Protect($clear,$entropy,$scope)
                $file = [IO.FileStream]::new($path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,
                    [IO.FileShare]::None,4096,[IO.FileOptions]::WriteThrough)
                try { $file.Write($cipher,0,$cipher.Length); $file.Flush($true) }
                finally { $file.Dispose() }
                Assert-PrivatePath $path $true $false
                $verified = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($path),$entropy,$scope)
                try {
                    if (-not [Collections.StructuralComparisons]::StructuralEqualityComparer.Equals($verified,$clear)) {
                        throw 'Protected round trip failed.'
                    }
                } finally { [Array]::Clear($verified,0,$verified.Length) }
            } else {
                $length = (Get-Item -LiteralPath $path).Length
                if ($length -lt 1 -or $length -gt 4096) { throw 'Invalid protected record.' }
                $clear = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($path),$entropy,$scope)
                if ($clear.Length -lt 1 -or $clear.Length -gt 36) { throw 'Invalid seed length.' }
                $stdout = [Console]::OpenStandardOutput()
                $stdout.Write($clear,0,$clear.Length)
                $stdout.Flush()
            }
        } else {
            $encoded = [Text.Encoding]::UTF8.GetBytes($root)
            $stdout = [Console]::OpenStandardOutput()
            $stdout.Write($encoded,0,$encoded.Length)
            $stdout.Flush()
        }
    } finally { $identity.Dispose() }
} catch {
    exit 2
} finally {
    if ($null -ne $clear) { [Array]::Clear($clear,0,$clear.Length) }
}
