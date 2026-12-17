# Host setup for the optional Windows AUDIO TEST JOB ONLY. Nothing here runs
# during Fari packaging, setup or first launch. The VM is discarded afterwards.
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true' -or
    $env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_JOB -ne 'audio' -or !$env:RUNNER_TEMP) {
    throw 'Only the disposable GitHub Windows audio job may run this test.'
}
if (Get-CimInstance Win32_PnPEntity -Filter "PNPClass='AudioEndpoint' AND Present=TRUE") {
    throw 'Refusing to use a runner with pre-existing audio devices.'
}

function Assert-TestDigest([string]$Path, [string]$Expected) {
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Expected) {
        throw "Unexpected test dependency SHA-256 for $Path"
    }
}

function Assert-TestPublisher([string]$Path, [string]$Publisher) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch $Publisher) {
        throw "Missing or unexpected publisher for $Path ($($signature.Status))"
    }
    Write-Output "Verified $($signature.SignerCertificate.Subject)"
}

$work = New-Item -ItemType Directory -Path (Join-Path $env:RUNNER_TEMP 'fari-audio-test')
Push-Location $work.FullName
try {
    # Use Microsoft's WDK DevGen, with the exact NuGet package and executable pinned.
    $wdk = 'https://api.nuget.org/v3-flatcontainer/microsoft.windows.wdk.x64/10.0.26100.6584/microsoft.windows.wdk.x64.10.0.26100.6584.nupkg'
    Invoke-WebRequest -Uri $wdk -OutFile wdk.zip -MaximumRetryCount 2 -RetryIntervalSec 4
    Assert-TestDigest 'wdk.zip' 'c393d03dfb640b5c92f546b32f6770ef68cd3aaf691956e7d66d8e2c28a1b55e'
    $archive = [System.IO.Compression.ZipFile]::OpenRead((Resolve-Path wdk.zip).Path)
    try {
        $entry = $archive.GetEntry('c/tools//10.0.26100.0/x64/devgen.exe')
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $work.FullName 'devgen.exe'))
    } finally { $archive.Dispose() }
    Assert-TestDigest 'devgen.exe' 'ad37b38853566b750bf4b6cb21eefe771e567e6cdb9c7a79c716a0e64bd23170'
    Assert-TestPublisher 'devgen.exe' 'O=Microsoft Corporation'

    # VB-CABLE is an independent test fixture, downloaded from the author.
    # No trust-store, volume or signature policy changes.
    $cable = 'https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip'
    Invoke-WebRequest -Uri $cable -OutFile cable.zip -MaximumRetryCount 2 -RetryIntervalSec 4
    Assert-TestDigest 'cable.zip' 'bc44e8974191a5a2427d6c979e2dab08dbb09925f3f435dfa2f0ba3e45b6eb90'
    Expand-Archive -LiteralPath cable.zip -DestinationPath cable
    Assert-TestPublisher 'cable\vbaudio_cable64_win10.cat' 'CN=Microsoft Windows Hardware Compatibility Publisher'
    Assert-TestPublisher 'cable\VBCABLE_ControlPanel.exe' 'CN=BUREL VINCENT Entrepreneur individuel'
    foreach ($name in 'AudioEndpointBuilder','Audiosrv') {
        if ((Get-Service -Name $name).Status -ne 'Running') { Start-Service -Name $name }
    }
    $generated = & .\devgen.exe /add /bus ROOT /hardwareid VBAudioVACWDM
    if ($LASTEXITCODE -ne 0) { throw "Cannot create a test endpoint ($LASTEXITCODE)" }
    Write-Output $generated
    $instance = [regex]::Match(($generated -join ' '), 'ROOT\\DEVGEN\\\{[0-9A-Fa-f-]{36}\}').Value
    if (!$instance) { throw 'Missing test cable instance ID.' }
    & "$env:SystemRoot\System32\pnputil.exe" /add-driver cable\vbMmeCable64_win10.inf /install
    if ($LASTEXITCODE -ne 0) { throw "Virtual cable not ready ($LASTEXITCODE)" }
} finally {
    Pop-Location
}

# The Server image has no interactive microphone prompt. This is the only
# job with an input. Double-check the signed virtual devices before configuring
# the test VM, and don't override any existing administrator policy.
# Validate the actual active Core Audio endpoints twice, here and just before
# recording. WMI's PnP description need not equal the endpoint friendly name.
& "$env:GITHUB_WORKSPACE\.build\win\release\tests\Fari.Tests.exe" --inspect-cable
if ($LASTEXITCODE -ne 0) { throw 'Expected only the verified virtual cable endpoints' }
& "$env:GITHUB_WORKSPACE\.build\win\release\tests\Fari.Tests.exe" --configure-cable
if ($LASTEXITCODE -ne 0) { throw 'Could not verify VB-CABLE loopback settings' }
# The driver reads the loopback setting at start. Restart only the instance
# DevGen just created, never the VM, a class of devices or a default device.
& "$env:SystemRoot\System32\pnputil.exe" /restart-device $instance
if ($LASTEXITCODE -ne 0) { throw "Cannot restart the test cable ($LASTEXITCODE)" }
& "$env:GITHUB_WORKSPACE\.build\win\release\tests\Fari.Tests.exe" --inspect-cable
if ($LASTEXITCODE -ne 0) { throw 'Failed to re-enumerate the verified virtual cable' }
& "$env:GITHUB_WORKSPACE\.build\win\release\device\Fari.DeviceCheck.exe" --test-app
if ($LASTEXITCODE -ne 0) { throw 'Independent application loopback signal missing' }
$key = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppPrivacy'
$value = 'LetAppsAccessMicrophone'
$created = -not (Test-Path -LiteralPath $key)
if ($created) { New-Item -Path $key -ErrorAction Stop | Out-Null }
$configured = $false
try {
    if ((Get-Item -LiteralPath $key).GetValueNames() -contains $value) {
        throw 'Preconfigured audio policy found. Refusing to modify it.'
    }
    New-ItemProperty -LiteralPath $key -Name $value -PropertyType DWord -Value 1 | Out-Null
    $configured = $true
    python -B "$PSScriptRoot\VirtualCable.py"
    if ($LASTEXITCODE -ne 0) { throw "Virtual recording check failed ($LASTEXITCODE)" }
} finally {
    if ($configured) { Remove-ItemProperty -LiteralPath $key -Name $value }
    $current = Get-Item -LiteralPath $key
    if ($created -and $current.ValueCount -eq 0 -and $current.SubKeyCount -eq 0) { Remove-Item -LiteralPath $key }
    Write-Output 'Restored disposable VM audio policy.'
}
