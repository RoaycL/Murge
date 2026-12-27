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
$cargoTarget = Join-Path $root 'native/winui-core/target'
$flags = @()
if ($profile -eq 'release') { $flags += '--release' }

cargo build --locked --manifest-path "$root/native/winui-core/Cargo.toml" --target-dir $cargoTarget --target $target @flags
if ($LASTEXITCODE -ne 0) { throw "Rust build failed for $target" }
$dll = (Resolve-Path "$cargoTarget/$target/$profile/desktop_core.dll").Path
$destination = Join-Path $root "out/winui/$Architecture"
dotnet publish "$PSScriptRoot/Desktop/Desktop.csproj" -c $Configuration -r "win-$Architecture" --self-contained true `
    "-p:Platform=$platform" "-p:NativeCore=$dll" -o $destination
if ($LASTEXITCODE -ne 0) { throw "WinUI publish failed for $Architecture" }
$appResources = Get-ChildItem -LiteralPath $destination -Filter '*.pri' |
    Where-Object { $_.Name -in 'Desktop.pri', 'resources.pri' -and $_.Length -gt 0 }
if (-not $appResources) { throw "Missing application XAML resource index in $destination" }
Write-Host "Preview at $destination/Desktop.exe"
