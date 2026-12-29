#Requires -Version 7.4
<#
.SYNOPSIS
  Verify the Windows console service on a disposable VM without starting a core.
.DESCRIPTION
  The elevated service and the caller's Node client use a private service name,
  pipe and workspace. Check idle state, rejection of a malformed profile by
  validate, and idle state again. This does not test routes or packet delivery.
.EXAMPLE
  pwsh -File scripts\tun-runtime-evidence.ps1
#>
param([string]$ExePath = '')

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $ExePath) { $ExePath = Join-Path $root 'resources\tun-service\x64\tun-service.exe' }
$template = Get-Content -LiteralPath (Join-Path (Split-Path -Parent $ExePath) 'service-template.json') -Raw | ConvertFrom-Json
$archivePath = Join-Path $root ('resources\bin\x64\' + $template.archiveFilename)
if ((Get-FileHash -LiteralPath $archivePath).Hash -ne $template.archiveSha256) { throw 'mihomo archive SHA-256 mismatch' }
$node = (Get-Command node.exe -CommandType Application).Source
$protocol = Select-String -LiteralPath "$root/native/tun-service/protocol.go" -Pattern '^const protocolVersion = (\d+)$'
if (!$protocol) { throw 'Cannot determine the service protocol version' }
$version = $protocol.Matches[0].Groups[1].Value

# Keep the ACL changes made by newWindowsRuntime away from source and install
# directories. Only this wrapper ever stops its child or removes protected data.
$wrapper = @'
$ErrorActionPreference = 'Stop'
$service = $null
try {
  $service = Start-Process -FilePath "$PSScriptRoot\service\tun-service.exe" -ArgumentList '--console' -NoNewWindow -PassThru -RedirectStandardError "$PSScriptRoot\service.log"
  $deadline = [DateTime]::UtcNow.AddSeconds(90)
  while (!(Test-Path -LiteralPath "$PSScriptRoot\stop")) {
    if ($service.HasExited) { throw "Service exited with code $($service.ExitCode)" }
    if ([DateTime]::UtcNow -ge $deadline) { throw 'Evidence client timed out' }
    Start-Sleep -Milliseconds 150
  }
} catch {
  Set-Content -LiteralPath "$PSScriptRoot\failure" -Value $_.Exception.Message
  exit 1
} finally {
  if ($service) {
    if (!$service.HasExited) {
      $service.Kill()
      if (!$service.WaitForExit(5000)) { throw 'Service did not exit' }
    }
    $service.Dispose()
  }
  foreach ($name in 'state', 'service') {
    $path = Join-Path $PSScriptRoot $name
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
  }
}
'@

$client = @'
const assert = require('node:assert/strict')
const { createHash } = require('node:crypto')
const { once } = require('node:events')
const { createConnection } = require('node:net')
const { setTimeout: sleep } = require('node:timers/promises')
const [pipe, version] = process.argv.slice(2)
const protocolVersion = Number(version)

async function request(requestId, operation, fields = {}) {
  const socket = createConnection(pipe)
  const timer = setTimeout(() => socket.destroy(new Error(operation + ' timed out')), 8000)
  try {
    await once(socket, 'connect')
    socket.write(JSON.stringify({ protocolVersion, requestId, operation, ...fields }) + '\n')
    socket.setEncoding('utf8')
    let text = ''
    for await (const chunk of socket) {
      text += chunk
      if (text.length > 16384) throw new Error('Oversized reply')
      if (text.includes('\n')) break
    }
    if (!text.endsWith('\n')) throw new Error('Incomplete reply to ' + operation)
    const reply = JSON.parse(text)
    assert.equal(reply.protocolVersion, protocolVersion)
    assert.equal(reply.requestId, requestId)
    assert.equal(reply.pid, null)
    assert.equal(reply.sessionId, null)
    console.log(operation, requestId, reply.outcome, reply.errorCode ?? '')
    return reply
  } finally {
    clearTimeout(timer)
    socket.destroy()
  }
}

async function idle(id, operation) {
  const reply = await request(id, operation)
  assert.equal(reply.outcome, 'stopped')
  assert.equal(reply.errorCode, null)
  assert.equal(reply.validationMessage, undefined)
}

async function main() {
  const deadline = Date.now() + 20000
  for (;;) {
    try { await idle('100', 'status'); break }
    catch (error) {
      if (error.code !== 'ENOENT' || Date.now() >= deadline) throw error
      await sleep(150)
    }
  }
  await idle('101', 'reconcile')
  const profile = 'mixed-port: 0\n'
  const profileSha256 = createHash('sha256').update(profile).digest('hex')
  const reply = await request('102', 'validate', { profile, profileSha256 })
  assert.equal(reply.outcome, 'failed')
  assert.equal(reply.errorCode, 'REQUEST_REJECTED')
  assert.match(reply.validationMessage, /mixed-port is outside the allowed range/)
  await idle('103', 'status')
}
main().catch(error => { console.error(error.message); process.exitCode = 1 })
'@

$work = [IO.Directory]::CreateTempSubdirectory('tun-evidence-').FullName
$hostProcess = $null
try {
  $name = 'tun-evidence-' + [Guid]::NewGuid().ToString('N')
  $bootstrap = [IO.Directory]::CreateDirectory("$work\service").FullName
  Copy-Item -LiteralPath $ExePath -Destination "$bootstrap\tun-service.exe"
  @{
    serviceName = $name; pipeName = $name; allowedSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    archivePath = $archivePath; archiveSha256 = $template.archiveSha256; archiveInnerName = $template.archiveInnerName
    stateDirectory = "$work\state"; allowedClientPath = $node; allowedClientSha256 = (Get-FileHash -LiteralPath $node).Hash.ToLowerInvariant()
  } | ConvertTo-Json | Set-Content -LiteralPath "$bootstrap\service-config.json" -Encoding utf8NoBOM
  $wrapper | Set-Content -LiteralPath "$work\host.ps1" -Encoding utf8BOM
  $client | Set-Content -LiteralPath "$work\client.cjs" -Encoding utf8NoBOM
  $hostProcess = Start-Process powershell.exe -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$work\host.ps1`"" -Verb RunAs -WindowStyle Hidden -PassThru
  & $node "$work\client.cjs" "\\.\pipe\$name" $version
  if ($LASTEXITCODE -ne 0 -or $hostProcess.HasExited) {
    $reason = Get-Content -LiteralPath "$work\failure", "$work\service.log" -ErrorAction SilentlyContinue
    throw "Service evidence failed (client exit $LASTEXITCODE). $reason"
  }
} finally {
  if ($hostProcess) {
    Set-Content -LiteralPath "$work\stop" -Value 'stop'
    if (!$hostProcess.WaitForExit(15000)) { throw "Service cleanup timeout in $work" }
    $exitCode = $hostProcess.ExitCode
    $hostProcess.Dispose()
    if ($exitCode -ne 0) { Write-Warning "Service wrapper exited $exitCode" }
  }
  Remove-Item -LiteralPath $work -Recurse -Force
}
if ($exitCode -ne 0) { throw "Service wrapper exited $exitCode" }
Write-Host "Verified idle service and profile rejection on protocol $version"
