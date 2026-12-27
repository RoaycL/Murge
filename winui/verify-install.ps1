#Requires -Version 7.4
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
$install = Join-Path $env:ProgramFiles $brand.productName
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

# The shared pre-install hook can take over a legacy installation too.
$legacy = Select-String -LiteralPath "$root/src-tauri/nsis/hooks.nsh" -Pattern '^!define \w+_ELECTRON_GUID "([^"]+)"'
$legacyId = $legacy.Matches[0].Groups[1].Value
foreach ($hive in 'HKLM:\Software', 'HKLM:\Software\WOW6432Node', 'HKCU:\Software') {
    $apps = "$hive\Microsoft\Windows\CurrentVersion\Uninstall"
    foreach ($key in "$apps\$($brand.productName)", "$apps\$legacyId", "$hive\$($brand.companyName)\$($brand.productName)") {
        if (Test-Path -LiteralPath $key) { throw "Existing product registration: $key" }
    }
}
foreach ($path in $install, $serviceRoot, "$env:APPDATA/$($brand.appId)", "$env:LOCALAPPDATA/$($brand.appId)",
        "$env:APPDATA/$($brand.productName)", "$env:LOCALAPPDATA/Programs/$($brand.productName)") {
    if (Test-Path -LiteralPath $path) { throw "Existing product files: $path" }
}
if ((Get-CimInstance Win32_Service -Filter $serviceFilter) -or
    (Get-Process -Name $brand.executableName -ErrorAction SilentlyContinue) -or
    (Get-ScheduledTask -TaskName $brand.appId -ErrorAction SilentlyContinue)) {
    throw 'An existing service, application process or startup task was detected.'
}

function Invoke-SilentSetup([string] $File) {
    $process = Start-Process -FilePath $File -ArgumentList '/S' -PassThru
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

try {
    Invoke-SilentSetup $installer
    if (!(Test-Path -LiteralPath $uninstall -PathType Leaf)) { throw 'Missing uninstaller in the default installation directory.' }
    $failure = "$install/resources/tun-service/install-failure.txt"
    if (Test-Path -LiteralPath $failure) { throw "Service installation failed: $(Get-Content -LiteralPath $failure -Raw)" }
    $service = Get-CimInstance Win32_Service -Filter $serviceFilter
    if (!$service -or $service.State -ne 'Running' -or $service.StartName -ne 'LocalSystem' -or
        $service.PathName.Trim('"') -ne $serviceExe) {
        throw 'The expected LocalSystem service is not running from its installed location.'
    }
    $config = Get-Content -LiteralPath "$serviceRoot/service/service-config.json" -Raw | ConvertFrom-Json
    if ($config.allowedClientPath -ne $desktop -or $config.allowedClientSha256 -ne (Get-FileHash -LiteralPath $desktop).Hash -or
        (Get-FileHash -LiteralPath $serviceExe).Hash -ne (Get-FileHash -LiteralPath "$publish/resources/tun-service/tun-service.exe").Hash) {
        throw 'The service binary or its pinned desktop client does not match this installation.'
    }

    $files = @(Get-ChildItem -LiteralPath $publish -Recurse -Force -File)
    foreach ($source in $files) {
        $relative = [IO.Path]::GetRelativePath($publish, $source.FullName)
        $destination = Join-Path $install $relative
        if ((Get-FileHash -LiteralPath $source.FullName).Hash -ne (Get-FileHash -LiteralPath $destination).Hash) {
            throw "Installed payload mismatch: $relative"
        }
    }
    Write-Host "Verified the running service and $($files.Count) installed files."
    & "$PSScriptRoot/smoke.ps1" -HostOnly -DesktopPath $desktop -EvidenceDirectory "$env:RUNNER_TEMP/host-evidence"
} finally {
    if (Test-Path -LiteralPath $uninstall -PathType Leaf) {
        Invoke-SilentSetup $uninstall
        # NSIS may finish from a temporary copy after the launcher exits.
        $deadline = [DateTime]::UtcNow.AddSeconds(90)
        while ((Test-Path -LiteralPath $desktop) -or (Test-Path -LiteralPath $uninstall) -or
               (Test-Path -LiteralPath "HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$($brand.productName)") -or
               (Test-Path -LiteralPath $serviceRoot) -or (Get-CimInstance Win32_Service -Filter $serviceFilter)) {
            if ([DateTime]::UtcNow -ge $deadline) { throw 'Uninstall left application files or service state behind.' }
            Start-Sleep -Seconds 1
        }
        if ((Test-Path -LiteralPath $install) -and (Get-ChildItem -LiteralPath $install -File -Recurse -Force)) {
            throw 'Uninstall left files in the installation directory.'
        }
        Write-Host 'Verified silent uninstall and service removal.'
    }
}
