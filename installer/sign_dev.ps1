param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string[]]$Files,
    [string]$Subject = "CN=FNUpdater Dev",
    [string]$Thumbprint = "",
    [string]$TimestampUrl = "http://time.certum.pl",
    [string]$SignTool = "C:\Program Files (x86)\Windows Kits\10\bin\10.0.19041.0\x64\signtool.exe",
    [string]$CerOut = ""
)

$ErrorActionPreference = "Stop"
if (-not $CerOut) { $CerOut = Join-Path $PSScriptRoot "FNUpdater_Dev.cer" }
if (-not (Test-Path $SignTool)) { throw "signtool.exe not found at: $SignTool" }
if (-not $Files -or $Files.Count -eq 0) { throw "Pass one or more file paths to sign." }

if ($Thumbprint) {
    $normThumb = ($Thumbprint -replace '\s+', '').ToUpperInvariant()
    $cert = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -CodeSigningCert -ErrorAction SilentlyContinue |
        Where-Object { $_.Thumbprint -eq $normThumb -and $_.HasPrivateKey } |
        Select-Object -First 1
    if (-not $cert) {
        throw "Code signing certificate with thumbprint '$normThumb' and private key not found in CurrentUser\My or LocalMachine\My."
    }
    Write-Output "USING_CERT=$($cert.Subject) ISSUER=$($cert.Issuer) THUMBPRINT=$($cert.Thumbprint)"
} else {
    $cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert -ErrorAction SilentlyContinue |
        Where-Object { $_.Subject -eq $Subject -and $_.NotAfter -gt (Get-Date).AddDays(7) } |
        Sort-Object NotAfter -Descending |
        Select-Object -First 1

    if (-not $cert) {
        $cert = New-SelfSignedCertificate `
            -Type CodeSigningCert `
            -Subject $Subject `
            -CertStoreLocation "Cert:\CurrentUser\My" `
            -HashAlgorithm SHA256 `
            -KeyLength 2048 `
            -KeyUsage DigitalSignature `
            -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3") `
            -NotAfter (Get-Date).AddYears(3)
        Write-Output "CREATED_CERT=$($cert.Subject) THUMBPRINT=$($cert.Thumbprint)"
    } else {
        Write-Output "REUSED_CERT=$($cert.Subject) THUMBPRINT=$($cert.Thumbprint)"
    }

    Export-Certificate -Cert $cert -FilePath $CerOut -Force | Out-Null
    Write-Output "EXPORTED_PUBLIC_CER=$CerOut"
}

foreach ($f in $Files) {
    if (-not (Test-Path $f)) { throw "File not found: $f" }
    & $SignTool sign /sha1 $cert.Thumbprint /fd SHA256 /tr $TimestampUrl /td SHA256 $f
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "Timestamp server ($TimestampUrl) failed; retrying without timestamp for $f"
        & $SignTool sign /sha1 $cert.Thumbprint /fd SHA256 $f
        if ($LASTEXITCODE -ne 0) { throw "signtool sign failed for: $f" }
    }
    $sig = Get-AuthenticodeSignature -FilePath $f
    Write-Output ("SIGNED={0} | Status={1} | HasTimestamp={2} | Signer={3} | Timestamper={4}" -f (Split-Path $f -Leaf), $sig.Status, ($null -ne $sig.TimeStamperCertificate), $sig.SignerCertificate.Subject, $sig.TimeStamperCertificate.Subject)
}
