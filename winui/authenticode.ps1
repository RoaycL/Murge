# Windows verifies the PE digest even when the signer isn't in a trusted root
# store. Accept only that specific chain error, and always pin the full cert.
function Assert-Authenticode {
    param([string] $File, [string] $ExpectedSha256)

    $signature = Get-AuthenticodeSignature -LiteralPath $File -ErrorAction Stop
    $untrustedRoot = [ComponentModel.Win32Exception]::new([int]0x800B0109).Message
    $cert = $signature.SignerCertificate
    if ($null -eq $cert -or $signature.SignatureType -ne 'Authenticode' -or
        ($signature.Status -ne 'Valid' -and
         !($signature.Status -eq 'UnknownError' -and $signature.StatusMessage -eq $untrustedRoot))) {
        throw "Authenticode verification failed for $File ($($signature.Status)): $($signature.StatusMessage)"
    }
    if ($cert.GetCertHashString([Security.Cryptography.HashAlgorithmName]::SHA256) -ne $ExpectedSha256) {
        throw "Unexpected Authenticode signer for $File"
    }
    if ($cert.NotBefore -gt [DateTime]::Now -or $cert.NotAfter -le [DateTime]::Now) {
        throw "Authenticode certificate outside its validity period for $File"
    }
    Write-Host "Verified Authenticode: $(Split-Path -Leaf $File) signer SHA256=$ExpectedSha256"
}
