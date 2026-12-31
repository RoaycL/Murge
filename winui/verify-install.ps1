#Requires -Version 7.4
param([switch] $Upgrade, [switch] $CustomDirectory)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# This test exercises the real per-machine hooks. Fail closed before touching
# installation state, even when accidentally invoked from a developer machine.
if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ARCH -ne 'X64' -or ![Environment]::Is64BitProcess) {
    throw 'Installation tests require a fresh GitHub-hosted Windows x64 runner.'
}
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Expected an elevated runner. This script does not request elevation.'
}

$root = Split-Path -Parent $PSScriptRoot
$publish = Join-Path $root 'out/winui/x64'
$brand = Get-Content -LiteralPath "$root/brand.config.json" -Raw | ConvertFrom-Json
$template = Get-Content -LiteralPath "$publish/resources/tun-service/service-template.json" -Raw | ConvertFrom-Json
$version = (Get-Content -LiteralPath "$root/package.json" -Raw | ConvertFrom-Json).version
$registration = "HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$($brand.productName)"
$notification = "HKLM:\Software\Classes\AppUserModelId\$($brand.appId)"
$historical = @{}
$defaultInstall = Join-Path $env:ProgramFiles $brand.productName
if ($CustomDirectory -and !$Upgrade) { throw '-CustomDirectory requires -Upgrade.' }
# A custom directory directly under the system drive root, as older releases
# allowed (for example D:\Murge), is upgraded in place and locked down.
$install = if ($CustomDirectory) { Join-Path "$env:SystemDrive\" "$($brand.productName) Custom Test" }
           elseif ($Upgrade) { "$defaultInstall Upgrade Test" } else { $defaultInstall }
$desktop = Join-Path $install "$($brand.executableName).exe"
$uninstall = Join-Path $install 'uninstall.exe'
$serviceRoot = Join-Path $env:ProgramData "$($template.namespaceId)\tun-service"
$serviceExe = Join-Path $serviceRoot 'service\tun-service.exe'
$serviceFilter = "Name='$($template.serviceName)'"
$setup = @(Get-ChildItem -LiteralPath "$root/out/winui-setup/x64" -File -Filter '*-setup.exe')
if ($setup.Count -ne 1) { throw 'Expected exactly one x64 NSIS installer.' }
$installer = $setup[0].FullName
$hash = (Get-FileHash -LiteralPath $installer).Hash
if ((Get-Content -LiteralPath "$installer.sha256" -Raw).Trim() -ne "$hash  $($setup[0].Name)") {
    throw 'NSIS installer checksum mismatch.'
}
. "$PSScriptRoot/authenticode.ps1"
$signer = (Get-FileHash -LiteralPath "$installer.cer" -Algorithm SHA256).Hash
Assert-Authenticode $installer $signer

if (!$Upgrade) {
    $probe = Join-Path $env:RUNNER_TEMP 'signature-probe.exe'
    try {
        $bytes = [IO.File]::ReadAllBytes("$publish/$($brand.executableName).exe")
        # Change the DOS stub without touching the PE headers or certificate.
        $bytes[0x40] = $bytes[0x40] -bxor 1
        [IO.File]::WriteAllBytes($probe, $bytes)
        try {
            Assert-Authenticode $probe $signer
            throw 'Accepted a modified executable.'
        } catch {
            if ($_.Exception.Message -notlike 'Authenticode verification failed *') { throw }
        }
        try {
            Assert-Authenticode $installer ('0' * 64)
            throw 'Accepted an unexpected signing certificate.'
        } catch {
            if ($_.Exception.Message -notlike 'Unexpected Authenticode signer *') { throw }
        }
        Write-Host 'Rejected a modified executable and a mismatched signer.'
    } finally {
        Remove-Item -LiteralPath $probe -Force -ErrorAction SilentlyContinue
    }
}

# The shared pre-install hook can take over a legacy installation too.
$legacy = Select-String -LiteralPath "$root/desktop-core/nsis/hooks.nsh" -Pattern '^!define \w+_ELECTRON_GUID "([^"]+)"'
$legacyId = $legacy.Matches[0].Groups[1].Value
foreach ($hive in 'HKLM:\Software', 'HKLM:\Software\WOW6432Node', 'HKCU:\Software') {
    $apps = "$hive\Microsoft\Windows\CurrentVersion\Uninstall"
    foreach ($key in "$apps\$($brand.productName)", "$apps\$legacyId", "$hive\$($brand.companyName)\$($brand.productName)") {
        if (Test-Path -LiteralPath $key) { throw "Existing product registration: $key" }
    }
}
foreach ($path in $defaultInstall, $install, $serviceRoot, $notification, "$env:APPDATA/$($brand.appId)", "$env:LOCALAPPDATA/$($brand.appId)",
        "$env:APPDATA/$($brand.productName)", "$env:LOCALAPPDATA/Programs/$($brand.productName)") {
    if (Test-Path -LiteralPath $path) { throw "Existing product files: $path" }
}
if ((Get-CimInstance Win32_Service -Filter $serviceFilter) -or
    (Get-Process -Name $brand.executableName -ErrorAction SilentlyContinue) -or
    (Get-ScheduledTask -TaskName $brand.appId -ErrorAction SilentlyContinue)) {
    throw 'An existing service, application process or startup task was detected.'
}

function Invoke-SilentSetup([string] $File, [string] $Options = '/S') {
    Write-Host "Running $(Split-Path -Leaf $File) $Options"
    $process = Start-Process -FilePath $File -ArgumentList $Options -PassThru -Environment @{ GH_TOKEN = $null }
    try {
        if (!$process.WaitForExit(240000)) {
            $process.Kill($true)
            throw "Setup timeout: $File"
        }
        if ($process.ExitCode -ne 0) { throw "Setup exited $($process.ExitCode): $File" }
    } finally {
        $process.Dispose()
    }
}

function Assert-Installation([string] $ExpectedVersion, [switch] $WinUI) {
    if (Get-Process -Name $brand.executableName -ErrorAction SilentlyContinue) {
        throw "Silent setup of $ExpectedVersion unexpectedly started the desktop app."
    }
    $entry = Get-ItemProperty -LiteralPath $registration
    if ($entry.DisplayVersion -ne $ExpectedVersion -or !$entry.UninstallString.Contains($uninstall, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Expected version $ExpectedVersion and the registered uninstaller, found $($entry.DisplayVersion) at $($entry.UninstallString)."
    }
    if (!(Test-Path -LiteralPath $uninstall -PathType Leaf)) { throw 'Missing uninstaller in the registered installation directory.' }
    if ($WinUI -and (Get-ItemPropertyValue -LiteralPath $notification -Name DisplayName) -ne $brand.productName) {
        throw 'The notification identity was not registered for the desktop app.'
    }
    $failure = "$install/resources/tun-service/install-failure.txt"
    if (Test-Path -LiteralPath $failure) { throw "Service installation failed: $(Get-Content -LiteralPath $failure -Raw)" }
    $service = Get-CimInstance Win32_Service -Filter $serviceFilter
    if (!$service -or $service.State -ne 'Running' -or $service.StartName -ne 'LocalSystem' -or
        $service.PathName.Trim('"') -ne $serviceExe) {
        throw 'The expected LocalSystem service is not running from its installed location.'
    }
    $config = Get-Content -LiteralPath "$serviceRoot/service/service-config.json" -Raw | ConvertFrom-Json
    if ($config.allowedClientPath -ne $desktop -or $config.allowedClientSha256 -ne (Get-FileHash -LiteralPath $desktop).Hash -or
        (Get-FileHash -LiteralPath $serviceExe).Hash -ne (Get-FileHash -LiteralPath "$install/resources/tun-service/tun-service.exe").Hash) {
        throw 'The service binary or its pinned desktop client does not match this installation.'
    }
    if ($WinUI) {
        foreach ($file in $desktop, "$install/$($brand.executableName).dll", "$install/desktop_core.dll",
                 "$install/resources/tun-service/tun-service.exe", $serviceExe, $uninstall) {
            Assert-Authenticode $file $signer
        }
    }

    Write-Host "Verified version $ExpectedVersion, running service and desktop client pin."
}

function Remove-TestInstallation {
    Invoke-SilentSetup $uninstall
    # NSIS may finish from a temporary copy after the launcher exits.
    $deadline = [DateTime]::UtcNow.AddSeconds(90)
    while ((Test-Path -LiteralPath $desktop) -or (Test-Path -LiteralPath $uninstall) -or
           (Test-Path -LiteralPath $registration) -or (Test-Path -LiteralPath $notification) -or
           (Test-Path -LiteralPath $serviceRoot) -or
           (Get-CimInstance Win32_Service -Filter $serviceFilter)) {
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Uninstall left application files or service state behind.' }
        Start-Sleep -Seconds 1
    }
    if (Test-Path -LiteralPath $install) {
        foreach ($file in Get-ChildItem -LiteralPath $install -File -Recurse -Force) {
            if (!$historical.ContainsKey($file.FullName) -or
                (Get-FileHash -LiteralPath $file.FullName).Hash -ne $historical[$file.FullName]) {
                throw "Uninstall left an unexpected file: $($file.FullName)"
            }
            Write-Host "Preserved unchanged pre-upgrade resource: $($file.Name)"
        }
    }
    Write-Host 'Verified silent uninstall and service removal.'
}

function New-UpgradeFixture {
    # Write the previous release's actual on-disk format without starting its
    # UI, polling subscriptions, or changing system proxy/TUN settings.
    $data = Join-Path $env:APPDATA $brand.appId
    $profiles = Join-Path $data 'profiles'
    [void][IO.Directory]::CreateDirectory($profiles)
    $id = [Guid]::NewGuid().ToString()
    $now = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
    $yaml = "mode: rule`nrules:`n  - MATCH,REJECT`n"
    $meta = @{
        id = $id; name = '升级验证'; source = @{ type = 'manual' }; active = $false
        createdAt = $now; updatedAt = $now; size = [Text.Encoding]::UTF8.GetByteCount($yaml)
    }
    $fixtures = @{
        "$data/app-settings.json" = '{"silentLaunch":false,"closeToTray":false,"autoCheckUpdate":false,"language":"en"}'
        "$profiles/$id.yaml" = $yaml
        "$profiles/$id.meta.json" = ($meta | ConvertTo-Json -Compress)
        "$profiles/active.json" = $id
    }
    foreach ($file in $fixtures.Keys) {
        [IO.File]::WriteAllText($file, $fixtures[$file])
        Get-FileHash -LiteralPath $file
    }
}

function Assert-UserData([object[]] $Files) {
    foreach ($file in $Files) {
        if ((Get-FileHash -LiteralPath $file.Path).Hash -ne $file.Hash) {
            throw "Installer changed user data: $($file.Path)"
        }
    }
}

function Assert-ProtectedDirectory([string] $Path) {
    $sid = [Security.Principal.SecurityIdentifier]
    $acl = Get-Acl -LiteralPath $Path
    if (!$acl.AreAccessRulesProtected -or $acl.GetOwner($sid).Value -ne 'S-1-5-32-544') {
        throw "Custom installation directory is not protected and owned by Administrators: $($acl.Sddl)"
    }
    foreach ($rule in $acl.GetAccessRules($true, $true, $sid)) {
        if ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin 'S-1-5-18', 'S-1-5-32-544' -and
            ([int]$rule.FileSystemRights -band 0x500D0156)) {
            throw "Custom installation directory grants write access to $($rule.IdentityReference): $($acl.Sddl)"
        }
    }
    foreach ($file in Get-ChildItem -LiteralPath $Path -Recurse -Force) {
        $child = Get-Acl -LiteralPath $file.FullName
        if ($child.GetOwner($sid).Value -ne 'S-1-5-32-544' -or @($child.GetAccessRules($true, $false, $sid)).Count) {
            throw "Installed file keeps its own owner or access rules: $($file.FullName) $($child.Sddl)"
        }
    }
    Write-Host "Verified protected custom installation directory $Path."
}

function Get-ProxySnapshot {
    Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' |
        Select-Object -Property @('ProxyEnable', 'ProxyServer', 'ProxyOverride', 'AutoConfigURL') | ConvertTo-Json -Compress
}

if ($Upgrade) {
    $asset = "$($brand.productName)_1.2.1_x64-setup.exe"
    $previous = Join-Path $env:RUNNER_TEMP $asset
    gh release download v1.2.1 --repo $env:GITHUB_REPOSITORY -p $asset -D $env:RUNNER_TEMP --clobber
    if ($LASTEXITCODE -ne 0) { throw 'Unable to download the published 1.2.1 installer.' }
    if ((Get-FileHash -LiteralPath $previous -Algorithm SHA256).Hash -ne 'c3cf5cbb7f1fdadb149af69e884bd49b5eed589e30cf3b5788c3a381ca42da08') {
        throw 'Published 1.2.1 installer checksum mismatch.'
    }
    $proxy = Get-ProxySnapshot
}

try {
    if ($Upgrade) {
        Invoke-SilentSetup $previous "/S /D=$install"
        Assert-Installation '1.2.1'
        $oldHash = (Get-FileHash -LiteralPath $desktop).Hash
        $saved = @(New-UpgradeFixture)
        # Only an unchanged historical resource absent from this payload may
        # remain. New files, executables, scripts and DLLs must always be gone.
        foreach ($file in Get-ChildItem -LiteralPath "$install/resources" -File -Recurse -Force) {
            $relative = [IO.Path]::GetRelativePath($install, $file.FullName)
            if ($file.Extension -in '.zip', '.json', '.dat', '.mmdb', '.metadb', '.txt', '.md', '.png', '.yaml' -and
                !(Test-Path -LiteralPath (Join-Path $publish $relative))) {
                $historical[$file.FullName] = (Get-FileHash -LiteralPath $file.FullName).Hash
            }
        }
        # A full uninstall/reinstall can look like a successful update. The
        # service state marker distinguishes that path from an in-place update.
        $marker = "$serviceRoot/state/upgrade-probe.txt"
        [IO.File]::WriteAllText($marker, $oldHash)
        Invoke-SilentSetup $installer '/P /UPDATE'
        if (Test-Path -LiteralPath "$defaultInstall/$($brand.executableName).exe") {
            throw 'Upgrade forked the installation into the default location.'
        }
        Assert-UserData $saved
        if ($CustomDirectory) { Assert-ProtectedDirectory $install }
        if ([IO.File]::ReadAllText($marker) -ne $oldHash -or (Get-FileHash -LiteralPath $desktop).Hash -eq $oldHash) {
            throw 'In-place update lost service state or kept the old desktop binary.'
        }
    } else {
        Invoke-SilentSetup $installer
    }
    Assert-Installation $version -WinUI
    $files = @(Get-ChildItem -LiteralPath $publish -Recurse -Force -File)
    foreach ($source in $files) {
        $relative = [IO.Path]::GetRelativePath($publish, $source.FullName)
        $destination = Join-Path $install $relative
        if ((Get-FileHash -LiteralPath $source.FullName).Hash -ne (Get-FileHash -LiteralPath $destination).Hash) {
            throw "Installed payload mismatch: $relative"
        }
    }
    Write-Host "Verified the running service and $($files.Count) installed files."
    if ($Upgrade) {
        # Supported rollback: remove the new runtime before reinstalling the
        # pinned release, so side-by-side WinUI DLLs cannot mask a failed revert.
        Remove-TestInstallation
        Assert-UserData $saved
        $historical.Clear()
        Invoke-SilentSetup $previous "/S /D=$install"
        Assert-Installation '1.2.1'
        Assert-UserData $saved
        if ((Get-FileHash -LiteralPath $desktop).Hash -ne $oldHash -or (Test-Path -LiteralPath "$install/desktop_core.dll")) {
            throw 'Rollback did not restore the original desktop payload.'
        }
    } else {
        & "$PSScriptRoot/smoke.ps1" -HostOnly -DesktopPath $desktop -EvidenceDirectory "$env:RUNNER_TEMP/host-evidence"
    }
} finally {
    if (Test-Path -LiteralPath $uninstall -PathType Leaf) { Remove-TestInstallation }
    if ($Upgrade -and (Get-ProxySnapshot) -cne $proxy) { throw 'System proxy settings changed during upgrade or rollback.' }
}
if ($Upgrade) {
    Assert-UserData $saved
    # The next run on this runner (-CustomDirectory) expects a clean machine.
    # The 1.2.1 uninstaller keeps its install-location key, so drop it here.
    $location = "HKLM:\Software\$($brand.companyName)\$($brand.productName)"
    if (Test-Path -LiteralPath $location) {
        Write-Host "Removing the install-location key left by the 1.2.1 uninstaller: $((Get-Item -LiteralPath $location).GetValue(''))"
        Remove-Item -LiteralPath $location -Recurse -Force
    }
    # Likewise the user-data fixture, now that retention has been verified.
    foreach ($path in "$env:APPDATA/$($brand.appId)", "$env:LOCALAPPDATA/$($brand.appId)", "$env:APPDATA/$($brand.productName)") {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
    }
    Write-Host "Verified 1.2.1 -> $version in-place upgrade at $install, rollback to 1.2.1 and user data retention."
}
