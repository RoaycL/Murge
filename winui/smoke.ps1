#Requires -Version 7.4
param([string] $EvidenceDirectory, [switch] $HostOnly, [string] $DesktopPath)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$brand = Get-Content -LiteralPath (Join-Path $root 'brand.config.json') -Raw | ConvertFrom-Json
$desktop = if ($DesktopPath) { $DesktopPath } else { Join-Path $root "out/winui/x64/$($brand.executableName).exe" }

function Stop-SmokeProcess([Diagnostics.Process]$Process) {
    try {
        if (-not $Process.HasExited) {
            $Process.Kill($true)
            if (-not $Process.WaitForExit(5000)) { throw "Could not stop test PID $($Process.Id)" }
        }
    } finally {
        $Process.Dispose()
    }
}

function Invoke-DesktopSmoke([string]$Mode, [string]$DataDir) {
    Write-Host "Running $($brand.executableName).exe $Mode"
    $resultFile = Join-Path $DataDir 'smoke-result.txt'
    $app = Start-Process -FilePath $desktop -WorkingDirectory (Split-Path -Parent $desktop) -ArgumentList $Mode -PassThru -Environment @{
        APPDATA = $DataDir
        DESKTOP_SMOKE_RESULT = $resultFile
    }
    try {
        $timeout = if ($Mode -eq '--smoke-host') { 240000 } else { 150000 }
        if (-not $app.WaitForExit($timeout)) {
            $lastStep = if ([IO.File]::Exists($resultFile)) { [IO.File]::ReadAllText($resultFile) } else { 'before startup' }
            throw "$Mode timed out during $($lastStep -replace '[a-f0-9]{64}', '[redacted]')"
        }
        $result = if ([IO.File]::Exists($resultFile)) { [IO.File]::ReadAllText($resultFile) } else { 'Missing smoke result' }
        if ($app.ExitCode -ne 0 -or $result -cne 'ok') {
            $reason = $result -replace '[a-f0-9]{64}', '[redacted]'
            Write-Host $reason
            if ($env:GITHUB_ACTIONS -eq 'true') {
                Get-ChildItem (Split-Path -Parent $desktop) -Recurse -Include *.pri, *.xbf, Microsoft.UI.Xaml.dll |
                    ForEach-Object { Write-Host $_.FullName $_.Length }
                Get-WinEvent -FilterHashtable @{ LogName='Application'; StartTime=$app.StartTime; Level=2 } -ErrorAction SilentlyContinue |
                    Where-Object { $_.Message -like "*$($brand.executableName).exe*" } |
                    ForEach-Object { Write-Host ($_.Message -replace '[a-f0-9]{64}', '[redacted]') }
            }
            throw ("{0} failed (exit 0x{1:X8})" -f $Mode, $app.ExitCode)
        }
    } finally {
        Stop-SmokeProcess $app
    }
}

function Get-PinnedCore([string]$Directory) {
    $manifest = Get-Content -LiteralPath (Join-Path $root 'resources/mihomo-assets.json') -Raw | ConvertFrom-Json
    $assets = @($manifest.assets | Where-Object { $_.platform -eq 'win32' -and $_.arch -eq 'x64' -and $_.kind -eq 'zip' })
    if ($assets.Count -ne 1) { throw 'Expected one pinned Windows x64 mihomo ZIP' }
    $asset = $assets[0]
    $archive = Join-Path $Directory 'core.zip'
    $exe = Join-Path $Directory 'mihomo.exe'
    Write-Host "Fetching pinned $($asset.filename)"
    try {
        Invoke-WebRequest -Uri "$($manifest.releaseBase)/$($asset.filename)" -OutFile $archive -TimeoutSec 120 -MaximumRetryCount 2 -RetryIntervalSec 2
    } catch {
        throw "Pinned mihomo archive unavailable ($($asset.filename)): $($_.Exception.Message)"
    }
    if ((Get-Item -LiteralPath $archive).Length -ne $asset.size -or
        (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $asset.sha256) {
        throw "Pinned mihomo archive failed size or SHA-256 verification: $($asset.filename)"
    }
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $entry = $zip.GetEntry($asset.innerName)
        if (-not $entry) { throw "Missing pinned executable: $($asset.innerName)" }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $exe)
    } finally {
        $zip.Dispose()
    }
    return $exe
}

function Wait-Controller([Diagnostics.Process]$Core, [int]$Port, [string]$Secret) {
    $deadline = [DateTime]::UtcNow.AddSeconds(25)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($Core.HasExited) { throw "mihomo exited during startup with code $($Core.ExitCode)" }
        try {
            $version = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/version" -Headers @{ Authorization = "Bearer $Secret" } `
                -NoProxy -MaximumRedirection 0 -ConnectionTimeoutSeconds 1 -OperationTimeoutSeconds 2
            if ($version.version) { return }
        } catch {
            # The controller may still be binding. Keep request details out of the log.
        }
        Start-Sleep -Milliseconds 250
    }
    throw 'The authenticated loopback controller did not become ready'
}

# The controller can answer /version before the mixed listener is bound.
# Keep the first connected socket for the tunnel so the probe itself cannot
# appear as another connection in the screenshots.
function Connect-SmokeProxy([Diagnostics.Process]$Core, [int]$Port) {
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($Core.HasExited) { throw "mihomo exited before mixed port $Port was ready (code $($Core.ExitCode))" }
        $socket = [Net.Sockets.TcpClient]::new([Net.Sockets.AddressFamily]::InterNetwork)
        try {
            $socket.Connect([Net.IPAddress]::Loopback, $Port)
            return $socket
        } catch {
            $socket.Dispose()
            $cause = $_.Exception.GetBaseException()
            if ($cause -isnot [Net.Sockets.SocketException] -or
                $cause.SocketErrorCode -ne [Net.Sockets.SocketError]::ConnectionRefused) { throw }
            Start-Sleep -Milliseconds 150
        }
    } while ($elapsed.Elapsed.TotalSeconds -lt 8)
    throw "mihomo controller is ready but mixed port 127.0.0.1:$Port kept refusing connections for 8 seconds"
}

$work = [IO.Directory]::CreateTempSubdirectory('winui smoke ')
$core = $null
try {
    if ($HostOnly) {
        if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
            throw 'Installed-service smoke requires a disposable GitHub-hosted Windows runner'
        }
        $data = $work.CreateSubdirectory('host')
        Invoke-DesktopSmoke '--smoke-host' $data.FullName
        $shots = @(Get-ChildItem -LiteralPath $data.FullName -Filter '*.png' -File)
        $pages = @($shots | Where-Object { $_.BaseName -notmatch '-(drawer|bottom|modal|editor|viewer|latency|health|popup|resume|pending|actions|local|en)$' })
        if ('activity-resume' -notin $shots.BaseName) { throw "Missing activity navigation evidence" }
        if ($pages.Count -ne 108) { throw "Expected all 27 WinUI pages in both themes and window sizes, got $($pages.Count) images" }
        foreach ($page in @($pages | Where-Object { $_.BaseName.EndsWith('-compact') })) {
            if ("$($page.BaseName)-en" -notin $shots.BaseName) { throw "Missing English view for $($page.BaseName)" }
        }
        foreach ($shot in @('tray-english-popup', 'activity-english-modal', 'tray-group-popup', 'tray-group-dark-popup',
            'activity-sources-drawer')) {
            if ($shot -notin $shots.BaseName) { throw "Missing view: $shot" }
        }
        foreach ($variant in @('', '-compact', '-dark', '-compact-dark', '-compact-en')) {
            foreach ($step in @('actions', 'popup')) {
                if ("activity${variant}-cards-$step" -notin $shots.BaseName) { throw "Missing activity editor view: $variant $step" }
            }
            if ($variant.StartsWith('-compact') -and "activity${variant}-cards-bottom" -notin $shots.BaseName) {
                throw "Missing scrolled card editor: $variant"
            }
            foreach ($step in @('node', 'node-text', 'type', 'members', 'options', 'rename')) {
                $shot = "local-nodes${variant}-${step}-modal"
                if ($shot -notin $shots.BaseName) { throw "Missing editor view: $shot" }
            }
        }
        foreach ($theme in @('', '-dark')) {
            foreach ($shot in @("activity-compact${theme}-bottom", "appearance-compact${theme}-bottom", "tray${theme}-popup", "tray-modules${theme}-popup")) {
                if ($shot -notin $shots.BaseName) { throw "Missing view: $shot" }
            }
            foreach ($size in @('', '-compact')) {
                $suffix = "${size}${theme}"
                foreach ($shot in @("connections${suffix}-drawer", "activity${suffix}-drawer", "activity${suffix}-history-drawer", "profile-proxy${suffix}",
                    "activity${suffix}-history-slot-drawer", "policies${suffix}-members-drawer",
                    "shortcuts${suffix}-modal", "scenes${suffix}-modal", "network-diagnostics${suffix}-drawer", "overrides${suffix}-comparison-modal",
                    "policies${suffix}-drawer", "policies${suffix}-latency", "profiles${suffix}-drawer",
                    "profiles${suffix}-modal", "profiles${suffix}-editor", "profiles${suffix}-viewer", "processes${suffix}-drawer",
                    "resources${suffix}-health", "resources${suffix}-pending",
                    "updates${suffix}-download-modal", "updates${suffix}-ready-modal", "about${suffix}-ready-actions",
                    "resources${suffix}-actions", "network${suffix}-actions", "dns-sniffer${suffix}-actions",
                    "kernel-settings${suffix}-actions", "devices${suffix}-drawer",
                    "devices${suffix}-drawer-bottom", "processes${suffix}-drawer-bottom")) {
                    if ($shot -notin $shots.BaseName) { throw "Missing view: $shot" }
                }
            }
        }
        if ($EvidenceDirectory) {
            [void][IO.Directory]::CreateDirectory($EvidenceDirectory)
            $shots | Copy-Item -Destination $EvidenceDirectory
            Copy-Item -LiteralPath (Join-Path $data.FullName 'layout.tsv') -Destination $EvidenceDirectory
        }
        return
    }
    Invoke-DesktopSmoke '--smoke-test' ($work.CreateSubdirectory('empty').FullName)

    $exe = Get-PinnedCore $work.FullName
    $data = $work.CreateSubdirectory('live')
    $brand = Get-Content -LiteralPath (Join-Path $root 'brand.config.json') -Raw | ConvertFrom-Json
    $settingsDir = $data.CreateSubdirectory($brand.appId)
    $secret = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()

    # Reserve both ephemeral ports together so they cannot be the same.
    $controller = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $mixed = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try {
        $controller.Start()
        $mixed.Start()
        $port = $controller.LocalEndpoint.Port
        $mixedPort = $mixed.LocalEndpoint.Port
        @{ controllerPort = $port; controllerSecret = $secret } | ConvertTo-Json |
            Set-Content -LiteralPath (Join-Path $settingsDir.FullName 'core-settings.json') -Encoding utf8NoBOM
        @"
external-controller: 127.0.0.1:$port
secret: "$secret"
mixed-port: $mixedPort
allow-lan: false
bind-address: 127.0.0.1
mode: rule
log-level: silent
geo-auto-update: false
tun: { enable: false }
dns: { enable: false }
proxy-groups:
  - name: Smoke
    type: select
    proxies: [DIRECT, REJECT]
rules:
  - DOMAIN,example.test,Smoke
  - IP-CIDR,127.0.0.1/32,Smoke,no-resolve
  - MATCH,REJECT
"@ | Set-Content -LiteralPath (Join-Path $work.FullName 'config.yaml') -Encoding utf8NoBOM
    } finally {
        $controller.Stop()
        $mixed.Stop()
    }

    $core = Start-Process -FilePath $exe -WorkingDirectory $work.FullName -ArgumentList '-d . -f config.yaml' `
        -Environment @{ APPDATA = $data.FullName } -PassThru
    Wait-Controller $core $port $secret
    # Keep an actual CONNECT tunnel alive while the UI reads the controller.
    # Both ends and the proxy are on loopback. No external traffic is needed.
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $client = Connect-SmokeProxy $core $mixedPort
    $peer = $null
    try {
        $listener.Start()
        $target = "127.0.0.1:$($listener.LocalEndpoint.Port)"
        $accepted = $listener.AcceptTcpClientAsync()
        $request = [Text.Encoding]::ASCII.GetBytes("CONNECT $target HTTP/1.1`r`nHost: $target`r`n`r`nprobe")
        $client.GetStream().Write($request, 0, $request.Length)
        if (-not $accepted.Wait(8000)) { throw 'Loopback tunnel was not established' }
        $peer = $accepted.Result
        Invoke-DesktopSmoke '--smoke-live' $data.FullName
    } finally {
        if ($peer) { $peer.Dispose() }
        $client.Dispose()
        $listener.Stop()
    }
    if ($core.HasExited) { throw "mihomo exited during the smoke test with code $($core.ExitCode)" }
    if ($EvidenceDirectory) {
        [void][IO.Directory]::CreateDirectory($EvidenceDirectory)
        foreach ($page in 'overview', 'connections', 'policies', 'rules') {
            Copy-Item -LiteralPath (Join-Path $data.FullName "$page.png") -Destination $EvidenceDirectory
        }
    }
} finally {
    try {
        if ($core) { Stop-SmokeProcess $core }
    } finally {
        Remove-Item -LiteralPath $work.FullName -Recurse -Force
    }
}
