#Requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$deployment = Join-Path $root 'deployment\windows'
foreach ($file in Get-ChildItem -LiteralPath $deployment -File | Where-Object Extension -in '.ps1','.psm1') {
    $tokens = $null
    $errors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile($file.FullName,[ref]$tokens,[ref]$errors)
    if ($errors.Count -gt 0) { throw ($file.Name + ': ' + ($errors | Out-String)) }
}
Import-Module (Join-Path $deployment 'Marb.Install.psm1') -Force
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('marb-test-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($fixture)
try {
    $zero = '0' * 64
    $manifest = @{ schemaVersion=1; hostConfigSchema=1; dataSchema=1; runtime='win-x64'; version='test-1'
        files=@(@{path='Marb.Host.Windows.exe';sha256=$zero;length=0},@{path='Marb.Wsl.Worker.ps1';sha256=$zero;length=0}) }
    $path = Join-Path $fixture 'release.json'
    Write-MarbJson $path $manifest
    [void](Get-MarbManifest $fixture (Get-MarbSha $path))
    $rejected=$false
    try { [void](Get-MarbManifest $fixture $zero) } catch { $rejected=$true }
    if (-not $rejected) { throw 'Incorrect manifest digest accepted.' }
    foreach ($bad in @('../outside','a/../outside','CON.exe','a:b','x.','Marb.Host.Windows.exe')) {
        $manifest.files[1].path=$bad
        Write-MarbJson $path $manifest
        $rejected=$false
        try { [void](Get-MarbManifest $fixture (Get-MarbSha $path)) } catch { $rejected=$true }
        if (-not $rejected) { throw "Unsafe manifest path accepted: $bad" }
    }
    $src=Join-Path $fixture 'source.bin'
    $dst=Join-Path $fixture 'copy.bin'
    [IO.File]::WriteAllBytes($src,[byte[]]@(1,2,3))
    if ((Get-MarbSha $src) -ne '039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81') { throw 'Known SHA-256 fixture mismatch.' }
    Copy-MarbCheckedFile $src $dst (Get-MarbSha $src) 3
    if ((Get-MarbSha $src) -ne (Get-MarbSha $dst)) { throw 'Payload mismatch' }
    $rejected=$false
    try { Copy-MarbCheckedFile $src $dst (Get-MarbSha $src) 3 } catch { $rejected=$true }
    if (-not $rejected) { throw 'Existing file overwritten.' }
    Import-Module (Join-Path $deployment 'Marb.Native.psm1') -Force
    $zipPath=Join-Path $fixture 'fixture.zip'
    $archive=[IO.Compression.ZipFile]::Open($zipPath,[IO.Compression.ZipArchiveMode]::Create)
    try {
        $entry=$archive.CreateEntry('bin/test.exe')
        $stream=$entry.Open()
        try {$stream.Write([byte[]]@(4,5,6),0,3)} finally {$stream.Dispose()}
    } finally {$archive.Dispose()}
    $dest=Join-Path $fixture 'zip-output'
    [void][IO.Directory]::CreateDirectory($dest)
    $items=@(Expand-MarbCheckedArchive $zipPath $dest @('test.exe'))
    if ($items.Count -ne 1 -or $items[0].length -ne 3 -or (Get-MarbSha (Join-Path $dest 'bin/test.exe')) -ne $items[0].sha256) { throw 'ZIP extraction fixture failed.' }
    $badZip=Join-Path $fixture 'unsafe.zip'
    $archive=[IO.Compression.ZipFile]::Open($badZip,[IO.Compression.ZipArchiveMode]::Create)
    try { [void]$archive.CreateEntry('../escaped.exe') } finally { $archive.Dispose() }
    $rejected=$false
    try { [void](Expand-MarbCheckedArchive $badZip $dest @('escaped.exe')) } catch { $rejected=$true }
    if (-not $rejected -or (Test-Path -LiteralPath (Join-Path $fixture 'escaped.exe'))) { throw 'Unsafe ZIP accepted.' }
    # Lane03 manifest v1 interoperability. Synthetic bytes are not an actual
    # WSL rootfs or archive validation claim.
    $rootfs=Join-Path $fixture 'rootfs.tar'
    [IO.File]::WriteAllBytes($rootfs,[byte[]]@(8,7,6,5))
    $seedManifest=Join-Path $fixture 'seed-manifest.json'
    $sources=[ordered]@{}
    foreach ($name in @('etc/wsl.conf','opt/marb-host/host.py','opt/marb-host/wsl_prepare.py',
        'opt/marb-host/wsl-seed.json','opt/marb-host/services/compose.json','opt/marb-host/services/images.json',
        'opt/marb-host/services/init-role.sh','opt/marb-host/services/init-core-role.sh',
        'etc/systemd/system/marb-stack.service','etc/systemd/system/marb-health.service',
        'etc/systemd/system/marb-health.timer','etc/systemd/system/marb-files-cron.service',
        'etc/systemd/system/marb-files-cron.timer','etc/systemd/system/marb-wsl-prepare.service',
        'etc/systemd/system/marb-stack.service.d/seed.conf')) { $sources[$name]=$zero }
    $seedInfo=[ordered]@{format=1;platform='wsl2-amd64';baseImage=('docker.io/library/ubuntu@sha256:'+$zero)
        buildImageId=('sha256:'+$zero);rootfsSha256=(Get-MarbSha $rootfs);rootfsBytes=4
        packagePins=[ordered]@{'docker-ce'='5:29.1.0-1~ubuntu.24.04~noble';'docker-ce-cli'='5:29.1.0-1~ubuntu.24.04~noble'
            'containerd.io'='2.1.5-1';'docker-compose-plugin'='2.40.3-1~ubuntu.24.04~noble'}
        packageInventorySha256=$zero;packageCount=4;seedSourceSha256=$sources
        qualification='archive-validated; WSL import/boot and release approval pending'}
    Write-MarbJson $seedManifest $seedInfo
    $approved=Get-MarbWslSeedManifest $seedManifest (Get-MarbSha $seedManifest) $rootfs
    if ($approved.manifest.rootfsSha256 -ne $seedInfo.rootfsSha256) { throw 'Lane03 seed manifest was not consumed.' }
    $staged=Join-Path $fixture 'staged-rootfs.tar'
    Copy-MarbWslSeedFile $rootfs $staged $seedInfo.rootfsSha256 4
    Copy-MarbWslSeedFile $rootfs $staged $seedInfo.rootfsSha256 4
    $rejected=$false
    try { [void](Get-MarbWslSeedManifest $seedManifest $zero $rootfs) } catch { $rejected=$true }
    if (-not $rejected) { throw 'Unauthenticated WSL seed manifest accepted.' }
    [IO.File]::AppendAllText($rootfs,'x')
    $rejected=$false
    try { [void](Get-MarbWslSeedManifest $seedManifest (Get-MarbSha $seedManifest) $rootfs) } catch { $rejected=$true }
    if (-not $rejected) { throw 'Tampered rootfs accepted.' }
    $seedInfo.packagePins['docker-ce']='latest'
    Write-MarbJson $seedManifest $seedInfo
    $rejected=$false
    try { [void](Get-MarbWslSeedManifest $seedManifest (Get-MarbSha $seedManifest)) } catch { $rejected=$true }
    if (-not $rejected) { throw 'Unpinned Docker version accepted.' }
    $seedInfo.packagePins['docker-ce']='5:29.1.0-1~ubuntu.24.04~noble'
    $seedInfo.seedSourceSha256.Remove('opt/marb-host/wsl_prepare.py')
    Write-MarbJson $seedManifest $seedInfo
    $rejected=$false
    try { [void](Get-MarbWslSeedManifest $seedManifest (Get-MarbSha $seedManifest)) } catch { $rejected=$true }
    if (-not $rejected) { throw 'Incomplete lane03 seed source inventory accepted.' }
    # Crash-window fixtures: journal survives prior config, prepared candidate,
    # and replacement task registration before the final journal commit.
    $control=Join-Path $fixture 'control'
    [void][IO.Directory]::CreateDirectory($control)
    $bindingPaths=[pscustomobject]@{WslBinding=(Join-Path $fixture 'binding.json');WslControl=$control}
    $old=[pscustomobject]@{schemaVersion=1;accountSid='S-1-5-21-1-2-3-1001';accountName='TEST\marb'
        rootfsSha256=$zero;rootfsPath='D:\MarbData\seed.tar';installPath='D:\MarbData\distribution';statusPath='C:\TestStatus'
        taskExecutable='C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe';taskArguments='old arguments'}
    $next=($old | ConvertTo-Json -Compress | ConvertFrom-Json)
    $next.taskArguments='new arguments'
    $next | Add-Member -NotePropertyName bindingId -NotePropertyValue ('a'*32)
    $next | Add-Member -NotePropertyName slot -NotePropertyValue ([pscustomobject]@{slot='fixture';manifestSha256=$zero})
    Write-MarbJson (Join-Path $control 'worker.json') $old
    $journal=Read-MarbWslBinding $bindingPaths
    if ($journal.active.taskArguments -ne 'old arguments' -or $null -ne $journal.pending) { throw 'Legacy WSL binding migration failed.' }
    $journal.pending=$next
    Write-MarbJson $bindingPaths.WslBinding $journal
    $reloaded=Read-MarbWslBinding $bindingPaths
    $task=[pscustomobject]@{Actions=@([pscustomobject]@{Execute=$old.taskExecutable;Arguments=$old.taskArguments})
        Principal=[pscustomobject]@{UserId=$old.accountSid;LogonType='Password';RunLevel='Limited'}}
    if ((Resolve-MarbWslTaskBinding $task $reloaded).taskArguments -ne $old.taskArguments) { throw 'Old task not recoverable.' }
    $task.Actions[0].Arguments=$next.taskArguments
    if ((Resolve-MarbWslTaskBinding $task $reloaded).bindingId -ne $next.bindingId) { throw 'Replacement task not recoverable.' }
    $task.Actions[0].Arguments='foreign arguments'
    $rejected=$false
    try { [void](Resolve-MarbWslTaskBinding $task $reloaded) } catch { $rejected=$true }
    if (-not $rejected) { throw 'Foreign task accepted.' }
    $next.installPath='D:\different'
    Write-MarbJson $bindingPaths.WslBinding ([pscustomobject]@{schemaVersion=1;active=$old;pending=$next})
    $rejected=$false
    try { [void](Read-MarbWslBinding $bindingPaths) } catch { $rejected=$true }
    if (-not $rejected) { throw 'Changed runtime path accepted.' }
    $nonce='b'*32
    if (-not (Test-MarbWslStopAck @{nonce=$nonce} @{nonce=$nonce;stopped=$true}) -or
        (Test-MarbWslStopAck @{nonce=$nonce} @{nonce=('a'*32);stopped=$true}) -or
        (Test-MarbWslStopAck @{nonce=$nonce} @{nonce=$nonce;stopped='true'})) { throw 'Invalid stop acknowledgement semantics.' }
    $msi=[pscustomobject]@{ProductName='Tailscale';ProductVersion='1.106.4';ProductCode='{00000000-0000-0000-0000-000000000001}';Manufacturer='Tailscale fixture'}
    if ((Assert-MarbTailscaleMsiIdentity $msi '1.106.4') -ne $msi.ProductCode) { throw 'MSI identity normalization failed.' }
    foreach ($badVersion in @('1.106.40','1.106.3')) {
        $msi.ProductVersion=$badVersion
        $rejected=$false
        try { [void](Assert-MarbTailscaleMsiIdentity $msi '1.106.4') } catch { $rejected=$true }
        if (-not $rejected) { throw 'Wrong native MSI version accepted.' }
    }
    # Real scheduler COM and ACL semantics, in disposable elevated Windows CI only
    # (or explicit local opt-in). No Marb task, WSL distro, user account or data touched.
    if (($env:GITHUB_ACTIONS -eq 'true' -and $env:RUNNER_OS -eq 'Windows') -or
        $env:MARB_RUN_WINDOWS_ADMIN_FIXTURES -eq '1') {
        Assert-MarbAdmin
        $delegated=Join-Path $fixture 'delegated'
        Initialize-MarbDirectory $delegated
        $users=[Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
        Set-MarbDelegatedDirectory $delegated $users 'ReadAndExecute'
        Set-MarbDelegatedDirectory $delegated $users 'ReadAndExecute'
        $rejected=$false
        $acl=Get-MarbDirectoryAcl $delegated
        $acl.SetAccessRule([Security.AccessControl.FileSystemAccessRule]::new($users,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
        Set-MarbDirectoryAcl $delegated $acl
        try { Set-MarbDelegatedDirectory $delegated $users 'ReadAndExecute' } catch { $rejected=$true }
        if (-not $rejected) { throw 'Broader preexisting delegated ACL was accepted.' }
        # Reset only our synthetic directory before cleanup.
        Set-MarbDirectoryAcl $delegated (New-MarbAcl)

        $taskName='Marb-CI-'+[Guid]::NewGuid().ToString('N')
        $action=New-ScheduledTaskAction -Execute (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') -Argument '-NoLogo -NoProfile -NonInteractive -Command "Start-Sleep -Seconds 12"'
        $principal=New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Limited
        $settings=New-ScheduledTaskSettingsSet -Disable -ExecutionTimeLimit ([TimeSpan]::FromMinutes(1)) -MultipleInstances IgnoreNew
        $created=$false
        try {
            Register-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $action -Principal $principal -Settings $settings -ErrorAction Stop | Out-Null
            $created=$true
            if ([string](Get-ScheduledTask -TaskName $taskName -TaskPath '\').State -ne 'Disabled' -or
                (Get-MarbWslInstanceCount $taskName) -ne 0) { throw 'New disabled task not quiescent.' }
            Enable-ScheduledTask -TaskName $taskName -TaskPath '\' | Out-Null
            Start-ScheduledTask -TaskName $taskName -TaskPath '\'
            $timer=[Diagnostics.Stopwatch]::StartNew()
            while ((Get-MarbWslInstanceCount $taskName) -eq 0 -and $timer.Elapsed.TotalSeconds -lt 10) {
                Start-Sleep -Milliseconds 200
            }
            if ((Get-MarbWslInstanceCount $taskName) -ne 1) { throw 'Running task instance not observed.' }
            Disable-ScheduledTask -TaskName $taskName -TaskPath '\' | Out-Null
            # Never infer quiescence from the disabled state: a running action can outlive it.
            $timer.Restart()
            while ((Get-MarbWslInstanceCount $taskName) -ne 0 -and $timer.Elapsed.TotalSeconds -lt 25) {
                Start-Sleep -Milliseconds 200
            }
            if ((Get-MarbWslInstanceCount $taskName) -ne 0 -or
                [string](Get-ScheduledTask -TaskName $taskName -TaskPath '\').State -ne 'Disabled') {
                throw 'Disabled task did not become quiescent.'
            }
            Write-Output 'Actual temporary Windows Task Scheduler and delegated ACL fixtures passed.'
        # Exact lane12 package evidence shape, synthetic file contents only.
        # Actual published archive verification remains a separate release gate.
        Import-Module (Join-Path $deployment 'Marb.Package.psm1') -Force
        $packageZip=Join-Path $fixture 'gateway-ci.zip'
        $inventory=[Collections.Generic.List[object]]::new()
        $archive=[IO.Compression.ZipFile]::Open($packageZip,[IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($name in @('Marb.Api.exe','Marb.Api.dll','Marb.Api.runtimeconfig.json','Marb.Api.deps.json',
                'Marb.Host.Shared.dll','Marb.Modules.Networking.Gateway.dll','Marb.Modules.Identity.dll','Microsoft.Extensions.Hosting.WindowsServices.dll')) {
                $entry=$archive.CreateEntry($name)
                $stream=$entry.Open()
                try { $stream.Write([byte[]]@(1,2,3),0,3) } finally { $stream.Dispose() }
                $inventory.Add(@{path=$name;bytes=3;mode='0644';sha256='039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81'})
            }
        } finally { $archive.Dispose() }
        $packageHash=Get-MarbSha $packageZip
        $evidencePath=Join-Path $fixture 'package-manifest.json'
        $report=@{schemaVersion=1;runnerOs='Windows';state='PASS_DEVELOPMENT_PACKAGE_ONLY'
            qualification='UNSIGNED DEVELOPMENT BUILD; not a qualified installer';testedSha=('a'*40);candidateSha=('b'*40);harnessSha=('c'*40)
            heads=@(@('lane/01-core','lane/02-windows','lane/08-identity','lane/09-networking') | ForEach-Object { @{branch=$_;sha=('d'*40)} })
            packages=@(@{name='gateway';state='PASS';repeatArchiveSha256=$packageHash;artifact=@{
                name='marb-gateway-development-win32.zip';bytes=(Get-Item -LiteralPath $packageZip).Length;sha256=$packageHash;files=$inventory.ToArray()}})}
        Write-MarbJson $evidencePath $report
        $stage=Join-Path $fixture 'package-stage'
        Initialize-MarbDirectory $stage
        $converted=Convert-MarbGatewayDevelopmentEvidence $evidencePath (Get-MarbSha $evidencePath) $packageZip ('a'*40) 'fixture-1' $stage
        if (-not $converted.archiveVerified -or $converted.activated -or $converted.sourceCommit -ne ('a'*40)) { throw 'Package conversion misstated qualification.' }
        $verified=Get-MarbManifest $converted.packageDirectory $converted.manifestSha256 Gateway
        if (@($verified.files).Count -ne 8 -or $verified.developmentEvidence.qualification -ne 'unsigned-development-only') { throw 'Converted package inventory mismatch.' }
        $stage=Join-Path $fixture 'package-reject'
        Initialize-MarbDirectory $stage
        $rejected=$false
        try { [void](Convert-MarbGatewayDevelopmentEvidence $evidencePath ('0'*64) $packageZip ('a'*40) 'fixture-1' $stage) } catch { $rejected=$true }
        if (-not $rejected) { throw 'Unauthenticated package evidence accepted.' }
        Write-Output 'Lane12 package evidence conversion and trust-anchor rejection fixture passed.'
        } finally {
            if ($created) {
                Stop-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue
                Unregister-ScheduledTask -TaskName $taskName -TaskPath '\' -Confirm:$false -ErrorAction Stop
            }
        }
    }
    $gatewayManifest=@{schemaVersion=1;dataSchema=1;runtime='win-x64';version='fixture-1';bundleKind='gateway'
        gatewayConfigSchema=1;windowsServiceContract=1;sourceCommit=('a'*40);entryPoint='Marb.Api.exe'
        files=@(@('Marb.Api.exe','Marb.Api.dll','Marb.Api.runtimeconfig.json','Marb.Api.deps.json') | ForEach-Object { @{path=$_;sha256=$zero;length=0} })}
    Write-MarbJson $path $gatewayManifest
    [void](Get-MarbManifest $fixture (Get-MarbSha $path) Gateway)
    $rejected=$false
    try { [void](Get-MarbManifest $fixture (Get-MarbSha $path) Host) } catch { $rejected=$true }
    if (-not $rejected) { throw 'Gateway bundle confused with host bundle.' }
    $gatewayManifest.windowsServiceContract=0
    Write-MarbJson $path $gatewayManifest
    $rejected=$false
    try { [void](Get-MarbManifest $fixture (Get-MarbSha $path) Gateway) } catch { $rejected=$true }
    if (-not $rejected) { throw 'Unconfirmed gateway service contract accepted.' }
    Import-Module (Join-Path $deployment 'Marb.Gateway.psm1') -Force
    $listener=[pscustomobject]@{OwningProcess=100;LocalPort=8443;LocalAddress='127.0.0.1'}
    $second=[pscustomobject]@{OwningProcess=100;LocalPort=8443;LocalAddress='::1'}
    Assert-MarbGatewayListenerSet 100 8443 @('127.0.0.1','::1') @($listener,$second)
    foreach ($bad in @(
        [pscustomobject]@{OwningProcess=101;LocalPort=8443;LocalAddress='127.0.0.1'},
        [pscustomobject]@{OwningProcess=100;LocalPort=8443;LocalAddress='0.0.0.0'},
        [pscustomobject]@{OwningProcess=100;LocalPort=8444;LocalAddress='127.0.0.1'},
        [pscustomobject]@{OwningProcess=100;LocalPort=8443;LocalAddress='::'})) {
        $rejected=$false
        try { Assert-MarbGatewayListenerSet 100 8443 @('127.0.0.1') @($bad) } catch { $rejected=$true }
        if (-not $rejected) { throw 'Unexpected listener accepted.' }
    }
    $rejected=$false
    try { Assert-MarbGatewayListenerSet 100 8443 @('127.0.0.1','::1') @($listener) } catch { $rejected=$true }
    if (-not $rejected) { throw 'Incomplete listener set accepted.' }
    # Verify the actual provider against a held synthetic localhost socket on
    # an ephemeral port, not another process or external network endpoint.
    $socket=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    try {
        $socket.Start()
        $localPort=[uint16]$socket.LocalEndpoint.Port
        $seen=@(Get-MarbGatewayListenerSnapshot ([uint32]$PID) $localPort | Where-Object {
            $_.LocalPort -eq $localPort -and $_.OwningProcess -eq $PID
        })
        Assert-MarbGatewayListenerSet ([uint32]$PID) $localPort @('127.0.0.1') $seen
    } finally { $socket.Stop() }
    Write-Output 'PowerShell syntax, manifest/copy/ZIP, and actual local listener observation passed.'
} finally {
    # Only the freshly generated test fixture, not an installation or user data.
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
