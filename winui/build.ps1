[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64')] [string] $Architecture = 'x64',
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$target, $platform = if ($Architecture -eq 'x64') {
    'x86_64-pc-windows-msvc', 'x64'
} else {
    'aarch64-pc-windows-msvc', 'ARM64'
}
$profile = $Configuration.ToLowerInvariant()
$cargoTarget = Join-Path $root 'desktop-core/target'
$flags = @()
if ($profile -eq 'release') { $profile = 'winui'; $flags += '--profile', 'winui' }

cargo build --locked --manifest-path "$root/desktop-core/Cargo.toml" --lib --target-dir $cargoTarget --target $target @flags
if ($LASTEXITCODE -ne 0) { throw "Rust build failed for $target" }
$dll = (Resolve-Path "$cargoTarget/$target/$profile/murge_lib.dll").Path
$brand = Get-Content -Raw "$root/brand.config.json" | ConvertFrom-Json
$name = $brand.executableName
$version = (Get-Content -Raw "$root/package.json" | ConvertFrom-Json).version
$destination = Join-Path $root "out/winui/$Architecture"
if (Test-Path -LiteralPath $destination) { Remove-Item -LiteralPath $destination -Recurse -Force }
dotnet publish "$PSScriptRoot/Desktop/Desktop.csproj" -c $Configuration -r "win-$Architecture" --self-contained true `
    "-p:Product=$($brand.productName)" "-p:Company=$($brand.companyName)" "-p:Version=$version" `
    "-p:AssemblyName=$name" "-p:Platform=$platform" "-p:NativeCore=$dll" -o $destination
if ($LASTEXITCODE -ne 0) { throw "WinUI publish failed for $Architecture" }
$appResources = Get-ChildItem -LiteralPath $destination -Filter '*.pri' |
    Where-Object { $_.Name -in "$name.pri", 'resources.pri' -and $_.Length -gt 0 }
if (-not $appResources) { throw "Missing application XAML resource index in $destination" }
Write-Host "Published at $destination/$name.exe"
