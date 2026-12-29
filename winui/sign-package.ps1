#Requires -Version 7.4
using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.X509Certificates

param(
    [Parameter(Mandatory)] [string] $Payload,
    [Parameter(Mandatory)] [string] $Compiler,
    [Parameter(Mandatory)] [string] $Manifest,
    [Parameter(Mandatory)] [string] $Setup,
    [switch] $Release
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/authenticode.ps1"
$brand = Get-Content -Raw -LiteralPath "$PSScriptRoot/../brand.config.json" | ConvertFrom-Json
$name = $brand.executableName

# Exercise the same PKCS#12 import and SignTool path in pull requests without
# exposing the publisher key or producing a release identity.
function New-DevelopmentPfx([string] $Password) {
    $key = [RSA]::Create(3072)
    try {
        $request = [CertificateRequest]::new("CN=$($brand.companyName) (Development)", $key,
            [HashAlgorithmName]::SHA256, [RSASignaturePadding]::Pkcs1)
        $usage = [OidCollection]::new()
        [void]$usage.Add([Oid]::new('1.3.6.1.5.5.7.3.3'))
        $request.CertificateExtensions.Add([X509EnhancedKeyUsageExtension]::new($usage, $false))
        $request.CertificateExtensions.Add([X509KeyUsageExtension]::new([X509KeyUsageFlags]::DigitalSignature, $true))
        $now = [DateTimeOffset]::UtcNow
        $dev = $request.CreateSelfSigned($now.AddMinutes(-5), $now.AddDays(2))
        try { return ,$dev.Export([X509ContentType]::Pfx, $Password) }
        finally { $dev.Dispose() }
    } finally { $key.Dispose() }
}

function Get-SigningCertificate {
    if ($Release) {
        if (!$env:MURGE_WINDOWS_PFX -or !$env:MURGE_WINDOWS_PASSWORD) {
            throw 'Missing Windows release PFX or password. Refusing to use a development certificate.'
        }
        $password = $env:MURGE_WINDOWS_PASSWORD
        $bytes = [Convert]::FromBase64String($env:MURGE_WINDOWS_PFX)
    } else {
        $password = [Guid]::NewGuid().ToString('N')
        $bytes = New-DevelopmentPfx $password
    }
    # Never forward credentials to the NSIS compiler or SignTool.
    $env:MURGE_WINDOWS_PFX = $null
    $env:MURGE_WINDOWS_PASSWORD = $null
    try { return [X509Certificate2]::new($bytes, $password, [X509KeyStorageFlags]::UserKeySet) }
    finally { [Array]::Clear($bytes) }
}

$tool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\signtool.exe" |
    Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
if (!$tool) { throw 'Install the Windows SDK signing tools before packaging.' }
$env:PATH = "$($tool.DirectoryName);$env:PATH"
$cert = Get-SigningCertificate
$store = [X509Store]::new([StoreName]::My, [StoreLocation]::CurrentUser)
$added = $false
try {
    $sha256 = $cert.GetCertHashString([Security.Cryptography.HashAlgorithmName]::SHA256)
    if ($Release) {
        $publisher = [X509Certificate2]::new("$PSScriptRoot/publisher.crt")
        try {
            if ($sha256 -ne $publisher.GetCertHashString([Security.Cryptography.HashAlgorithmName]::SHA256)) {
                throw 'Release PFX does not match winui/publisher.crt.'
            }
        } finally { $publisher.Dispose() }
    }
    if (!$cert.HasPrivateKey -or $cert.NotBefore -gt [DateTime]::Now -or $cert.NotAfter -le [DateTime]::Now) {
        throw "Missing private key or invalid certificate dates for $sha256"
    }

    # Only the personal store is used. Never install a root or replace a
    # developer's certificate. Disposing the PFX releases its temporary key.
    $store.Open([OpenFlags]::ReadWrite)
    $thumb = $cert.Thumbprint
    if ($store.Certificates.Find([X509FindType]::FindByThumbprint, $thumb, $false).Count) {
        throw "Certificate $thumb already exists in CurrentUser\My. Use an isolated build account."
    }
    $store.Add($cert)
    $added = $true
    $files = @("$Payload/$name.exe", "$Payload/$name.dll", "$Payload/desktop_core.dll",
               "$Payload/resources/tun-service/tun-service.exe")
    # /sha1 selects the certificate in the store. /fd sets the PE digest.
    & $tool.FullName sign /fd SHA256 /sha1 $thumb @files
    if ($LASTEXITCODE -ne 0) { throw 'Signing application files failed.' }
    foreach ($file in $files) { Assert-Authenticode $file $sha256 }

    & $Compiler /V2 "/DPAYLOAD=$Manifest" "/DSIGNING_THUMBPRINT=$thumb" "$PSScriptRoot/installer.nsi"
    if ($LASTEXITCODE -ne 0) { throw 'Compiling NSIS or signing the uninstaller failed.' }
    & $tool.FullName sign /fd SHA256 /sha1 $thumb $Setup
    if ($LASTEXITCODE -ne 0) { throw 'Signing the installer failed.' }
    Assert-Authenticode $Setup $sha256
    [IO.File]::WriteAllBytes("$Setup.cer", $cert.RawData)
} finally {
    try { if ($added) { $store.Remove($cert) } }
    finally { $store.Dispose(); $cert.Dispose() }
}
