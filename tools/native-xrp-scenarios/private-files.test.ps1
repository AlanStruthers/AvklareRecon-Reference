Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$profileDirectory=[Environment]::GetFolderPath('LocalApplicationData')
$tempPath=Join-Path $profileDirectory ('Avklare-019b-offline-guard-'+[guid]::NewGuid().ToString('N'))
if ((Split-Path -Parent $tempPath) -ne $profileDirectory -or (Test-Path -LiteralPath $tempPath)) {
    throw 'Unsafe fixture path.'
}
$identity=[Security.Principal.WindowsIdentity]::GetCurrent()
$acl=[Security.AccessControl.DirectorySecurity]::new()
$acl.SetOwner($identity.User)
$acl.SetAccessRuleProtection($true,$false)
foreach($sid in @($identity.User.Value,'S-1-5-18','S-1-5-32-544')){
    $subject=[Security.Principal.SecurityIdentifier]::new($sid)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($subject,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
}
[void][IO.Directory]::CreateDirectory($tempPath,$acl)
$qualificationId='b197544a-d610-40a4-b02e-ea78c745f730'
$qualificationApproval="qualification-$qualificationId-approval.json"
$names=@('private-test.ps1','preflight-approval.json','execute-approval.json','preflight.jsonl',
    'provision-approval.json','provision.jsonl','requalification-approval.json','A.dpapi','B.dpapi',
    'preflight-requalification.jsonl','execution.jsonl',$qualificationApproval,
    'execute-snapshot-approval.json',"qualification-$qualificationId.jsonl")
$freshPath=Join-Path $tempPath '019b-fresh'
$freshNames=@('provision-approval.json','provision.jsonl','A.dpapi','B.dpapi',$qualificationApproval,
    'execute-fresh-approval.json',"qualification-$qualificationId.jsonl")
$dummy=$null
try {
    $helper=Join-Path $tempPath $names[0]
    $source=Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'private-files.ps1')
    # The tested copy changes only the fixed root. It never inspects real custody files.
    $needle='    $root = Join-Path ([Environment]::GetFolderPath(''LocalApplicationData'')) ''AvklareRecon\019b'''
    if (-not $source.Contains($needle)) { throw 'Helper fixture substitution refused.' }
    $freshNeedle="        "+'$root'+" = Join-Path (Split-Path -Parent "+'$root'+") '019b-fresh'"
    if (-not $source.Contains($freshNeedle)) { throw 'Fresh helper fixture substitution refused.' }
    [IO.File]::WriteAllText($helper,$source.Replace($needle,('    $root = '''+$tempPath.Replace("'","''")+'''')).
        Replace($freshNeedle,('        $root = '''+$freshPath.Replace("'","''")+'''')))
    foreach($name in $names[1..6]) { [IO.File]::WriteAllText((Join-Path $tempPath $name),'{}') }
    Add-Type -AssemblyName System.Security
    $address='rG1QQv2nh2gr7RCZ1P8YYcBUKCCN633jCn'
    # Shape-only dummy bytes. They never enter Node's seed validator or any network code.
    $dummy=[Text.Encoding]::ASCII.GetBytes('sEd'+('a'*26))
    $entropy=[Text.Encoding]::UTF8.GetBytes("avklare-019b-B-$address")
    $cipher=[Security.Cryptography.ProtectedData]::Protect($dummy,$entropy,[Security.Cryptography.DataProtectionScope]::CurrentUser)
    [IO.File]::WriteAllBytes((Join-Path $tempPath 'B.dpapi'),$cipher)
    function Invoke-Fixture([string]$Arguments,[string]$Challenge,[string]$InputText) {
        $psi=[Diagnostics.ProcessStartInfo]::new()
        $psi.FileName=Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
        $psi.Arguments="-NoLogo -NoProfile -NonInteractive -File ""$helper"" $Arguments"
        $psi.UseShellExecute=$false
        $psi.CreateNoWindow=$true
        $psi.RedirectStandardInput=$true
        $psi.RedirectStandardOutput=$true
        $psi.RedirectStandardError=$true
        $psi.EnvironmentVariables['AVKLARE_019B_KEY_PIPE']=$Challenge
        $child=[Diagnostics.Process]::Start($psi)
        try {
            $child.StandardInput.WriteLine($InputText)
            $child.StandardInput.Close()
            if (-not $child.WaitForExit(10000)) {
                $child.Kill()
                $child.WaitForExit()
                throw 'Fixture child timed out.'
            }
            $output=$child.StandardOutput.ReadToEnd()
            $stderr=$child.StandardError.ReadToEnd()
            [pscustomobject]@{Exit=$child.ExitCode;Output=$output;HasError=($stderr.Length -ne 0)}
        } finally { $child.Dispose() }
    }
    $nonce='a'*64
    $protectInput=$nonce+[Environment]::NewLine+[Text.Encoding]::ASCII.GetString($dummy)
    $protected=Invoke-Fixture "-Mode Protect -Purpose provision -Role A -Address $address" $nonce $protectInput
    if ($protected.Exit -ne 0 -or $protected.HasError -or $protected.Output -ne '') {
        throw 'Protected dummy write failed.'
    }
    $newFile=Join-Path $tempPath 'A.dpapi'
    $digest=(Get-FileHash -LiteralPath $newFile).Hash
    $duplicate=Invoke-Fixture "-Mode Protect -Purpose provision -Role A -Address $address" $nonce $protectInput
    if ($duplicate.Exit -ne 2 -or $duplicate.Output -ne '' -or $duplicate.HasError -or
        (Get-FileHash -LiteralPath $newFile).Hash -ne $digest) { throw 'Protected file was not create-only.' }
    $protectInput=$null
    $verified=Invoke-Fixture '-Mode Verify -Purpose execute' '' ''
    if ($verified.Exit -ne 0 -or $verified.Output -ne $tempPath -or $verified.HasError) {
        throw 'Protected fixture verification failed.'
    }
    $missingReceipt=Invoke-Fixture '-Mode Verify -Purpose execute -Requalified' '' ''
    if ($missingReceipt.Exit -ne 2 -or $missingReceipt.Output -ne '' -or $missingReceipt.HasError) {
        throw 'Execution accepted a missing selected receipt.'
    }
    $newReceipt=Join-Path $tempPath 'preflight-requalification.jsonl'
    [IO.File]::WriteAllText($newReceipt,'{}')
    $selectedReceipt=Invoke-Fixture '-Mode Verify -Purpose execute -Requalified' '' ''
    if ($selectedReceipt.Exit -ne 0 -or $selectedReceipt.Output -ne $tempPath -or $selectedReceipt.HasError) {
        throw 'Protected selected receipt verification failed.'
    }
    [IO.File]::WriteAllText((Join-Path $tempPath 'execution.jsonl'),'{}')
    [IO.File]::WriteAllText((Join-Path $tempPath 'execute-snapshot-approval.json'),'{}')
    $missingSnapshot=Invoke-Fixture "-Mode Verify -Purpose execute -SnapshotId $qualificationId" '' ''
    if ($missingSnapshot.Exit -ne 2 -or $missingSnapshot.Output -ne '' -or $missingSnapshot.HasError) {
        throw 'Snapshot execution accepted missing evidence.'
    }
    $snapshotPath=Join-Path $tempPath "qualification-$qualificationId.jsonl"
    [IO.File]::WriteAllText($snapshotPath,'{}')
    $snapshotReady=Invoke-Fixture "-Mode Verify -Purpose execute -SnapshotId $qualificationId" '' ''
    if ($snapshotReady.Exit -ne 0 -or $snapshotReady.Output -ne $tempPath -or $snapshotReady.HasError) {
        throw 'Snapshot execution refused its protected approval and receipt.'
    }
    [IO.File]::WriteAllText((Join-Path $tempPath $qualificationApproval),'{}')
    $qualified=Invoke-Fixture "-Mode Verify -Purpose qualification -AttemptId $qualificationId" '' ''
    if ($qualified.Exit -ne 0 -or $qualified.Output -ne $tempPath -or $qualified.HasError) {
        throw 'Protected per-attempt approval verification failed.'
    }
    foreach($id in @('../execute',$qualificationId.ToUpperInvariant(),'ad015511-8714-452f-b154-ca828a192a19')) {
        $unapproved=Invoke-Fixture "-Mode Verify -Purpose qualification -AttemptId $id" '' ''
        if ($unapproved.Exit -ne 2 -or $unapproved.Output -ne '' -or $unapproved.HasError) {
            throw 'An invalid or unstaged qualification identifier was accepted.'
        }
    }
    $qualificationKey=Invoke-Fixture "-Mode Key -Purpose qualification -AttemptId $qualificationId -Role A -Address $address" $nonce $nonce
    if ($qualificationKey.Exit -ne 2 -or $qualificationKey.Output -ne '' -or $qualificationKey.HasError) {
        throw 'Qualification must not decrypt custody.'
    }
    $requalification=Invoke-Fixture '-Mode Verify -Purpose requalification' '' ''
    if ($requalification.Exit -ne 0 -or $requalification.Output -ne $tempPath -or $requalification.HasError) {
        throw 'Protected requalification verification failed.'
    }
    $readOnly=Invoke-Fixture "-Mode Key -Purpose requalification -Role A -Address $address" $nonce $nonce
    if ($readOnly.Exit -ne 2 -or $readOnly.Output -ne '' -or $readOnly.HasError) {
        throw 'Requalification must not decrypt custody.'
    }
    $received=Invoke-Fixture "-Mode Key -Purpose execute -Role A -Address $address" $nonce $nonce
    if ($received.Exit -ne 0 -or $received.HasError -or $received.Output -ne [Text.Encoding]::ASCII.GetString($dummy)) {
        throw 'Private dummy pipe test failed.'
    }
    $received=$null
    $blocked=Invoke-Fixture "-Mode Key -Purpose execute -Role A -Address $address" $nonce ('b'*64)
    if ($blocked.Exit -ne 2 -or $blocked.Output -ne '' -or $blocked.HasError) {
        throw 'Pipe challenge was not refused.'
    }
    $otherAddress='rHb9CJAWyB4rj91VRWn96DkukG4bwdtyTh'
    $wrongBinding=Invoke-Fixture "-Mode Key -Purpose execute -Role A -Address $otherAddress" $nonce $nonce
    if ($wrongBinding.Exit -ne 2 -or $wrongBinding.Output -ne '' -or $wrongBinding.HasError) {
        throw 'Wrong address binding was not refused.'
    }
    [void][IO.Directory]::CreateDirectory($freshPath,$acl)
    foreach ($name in $freshNames | Where-Object { $_ -ne 'A.dpapi' }) {
        [IO.File]::WriteAllText((Join-Path $freshPath $name),'{}')
    }
    $freshProtected=Invoke-Fixture "-Mode Protect -Purpose provision -Fresh -Role A -Address $address" $nonce (
        $nonce + "`n" + [Text.Encoding]::ASCII.GetString($dummy))
    if ($freshProtected.Exit -ne 0 -or $freshProtected.Output -ne '' -or $freshProtected.HasError) {
        throw 'Fresh custody protection failed.'
    }
    $freshReadOnly=Invoke-Fixture "-Mode Verify -Purpose qualification -Fresh -AttemptId $qualificationId" '' ''
    if ($freshReadOnly.Exit -ne 0 -or $freshReadOnly.Output -ne $freshPath -or $freshReadOnly.HasError) {
        throw 'Fresh qualification did not select the isolated installation.'
    }
    $freshKey=Invoke-Fixture "-Mode Key -Purpose execute -Fresh -SnapshotId $qualificationId -Role A -Address $address" $nonce $nonce
    if ($freshKey.Exit -ne 0 -or $freshKey.Output -ne [Text.Encoding]::ASCII.GetString($dummy) -or $freshKey.HasError) {
        throw 'Fresh execution custody round trip failed.'
    }
    $freshKey=$null
    [IO.File]::WriteAllBytes((Join-Path $freshPath 'A.dpapi'),$cipher)
    $legacyKey=Invoke-Fixture "-Mode Key -Purpose execute -Fresh -SnapshotId $qualificationId -Role A -Address $address" $nonce $nonce
    if ($legacyKey.Exit -ne 2 -or $legacyKey.Output -ne '' -or $legacyKey.HasError) {
        throw 'Fresh execution accepted legacy DPAPI entropy.'
    }
    $badPath=Join-Path $tempPath 'execute-approval.json'
    $badAcl=Get-Acl -LiteralPath $badPath
    $builtinUsers=[Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
    $snapshotAcl=Get-Acl -LiteralPath $snapshotPath
    $snapshotAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($builtinUsers,'Read','Allow'))
    Set-Acl -LiteralPath $snapshotPath -AclObject $snapshotAcl
    $unsafeSnapshot=Invoke-Fixture "-Mode Key -Purpose execute -SnapshotId $qualificationId -Role A -Address $address" $nonce $nonce
    if ($unsafeSnapshot.Exit -ne 2 -or $unsafeSnapshot.Output -ne '' -or $unsafeSnapshot.HasError) {
        throw 'Snapshot execution opened custody with an unprotected receipt.'
    }
    $historicalExecution=Join-Path $tempPath 'execution.jsonl'
    $historyAcl=Get-Acl -LiteralPath $historicalExecution
    $historyAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($builtinUsers,'Read','Allow'))
    Set-Acl -LiteralPath $historicalExecution -AclObject $historyAcl
    $unsafeHistory=Invoke-Fixture "-Mode Verify -Purpose qualification -AttemptId $qualificationId" '' ''
    if ($unsafeHistory.Exit -ne 2 -or $unsafeHistory.Output -ne '' -or $unsafeHistory.HasError) {
        throw 'Qualification accepted unprotected historical execution evidence.'
    }
    $receiptAcl=Get-Acl -LiteralPath $newReceipt
    $receiptAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($builtinUsers,'Read','Allow'))
    Set-Acl -LiteralPath $newReceipt -AclObject $receiptAcl
    $unsafeReceipt=Invoke-Fixture "-Mode Key -Purpose execute -Requalified -Role A -Address $address" $nonce $nonce
    if ($unsafeReceipt.Exit -ne 2 -or $unsafeReceipt.Output -ne '' -or $unsafeReceipt.HasError) {
        throw 'Execution opened custody with an unprotected selected receipt.'
    }
    $original=Join-Path $tempPath 'preflight.jsonl'
    $originalAcl=Get-Acl -LiteralPath $original
    $originalAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($builtinUsers,'Read','Allow'))
    Set-Acl -LiteralPath $original -AclObject $originalAcl
    $unsafeOriginal=Invoke-Fixture '-Mode Verify -Purpose requalification' '' ''
    if ($unsafeOriginal.Exit -ne 2 -or $unsafeOriginal.Output -ne '' -or $unsafeOriginal.HasError) {
        throw 'Requalification accepted an unprotected original journal.'
    }
    $originalAcl.PurgeAccessRules($builtinUsers)
    Set-Acl -LiteralPath $original -AclObject $originalAcl
    $badAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($builtinUsers,'Read','Allow'))
    Set-Acl -LiteralPath $badPath -AclObject $badAcl
    $refused=Invoke-Fixture '-Mode Verify -Purpose execute' '' ''
    if ($refused.Exit -ne 2 -or $refused.Output -ne '' -or $refused.HasError) {
        throw 'Unexpected ACL grant was not refused.'
    }
    'PASS: DPAPI dummy round trips, independent fresh custody, linked receipts, ACLs and read-only checks.'
} finally {
    if ($null -ne $dummy) { [Array]::Clear($dummy,0,$dummy.Length) }
    foreach($name in $names) {
        $path=Join-Path $tempPath $name
        if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path }
    }
    if (Test-Path -LiteralPath $freshPath -PathType Container) {
        foreach ($name in $freshNames) {
            $path=Join-Path $freshPath $name
            if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path }
        }
        Remove-Item -LiteralPath $freshPath
    }
    Remove-Item -LiteralPath $tempPath
    $identity.Dispose()
}
