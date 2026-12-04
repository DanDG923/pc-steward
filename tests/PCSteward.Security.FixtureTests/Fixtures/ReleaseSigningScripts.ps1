[CmdletBinding()]
param([Parameter(Mandatory)][string]$RepositoryRoot, [Parameter(Mandatory)][string]$WorkRoot)

# ADR-034 §3 and §5 fixture for scripts/PCStewardReleaseSigning.ps1, run under Windows PowerShell 5.1 and pwsh 7 by
# ReleaseSigningScriptTests. Creates throwaway self-signed certificates in CurrentUser\My (never trusted, deleted at the
# end), and writes results.json: each certificate's DER and the script's pin for it, and what Test-PCStewardPinnedSignature
# says about signed, tampered, wrongly pinned, unsigned and non-code-signing files.
$ErrorActionPreference = 'Stop'
# The edition's own modules plus the system ones, where New-SelfSignedCertificate (PKI) lives for both editions.
$env:PSModulePath = (Join-Path $PSHOME 'Modules') + ';' + (Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\Modules')
Import-Module PKI
. (Join-Path $RepositoryRoot 'scripts\PCStewardReleaseSigning.ps1')

function Get-Outcome([scriptblock]$Action) {
    try { [pscustomobject]@{ accepted = $true; value = [string](& $Action) } }
    catch { [pscustomobject]@{ accepted = $false; value = $_.Exception.Message } }
}

$created = [Collections.Generic.List[string]]::new()
try {
    $certificates = [ordered]@{}
    foreach ($spec in @(
            @{ Name = 'rsa3072'; Arguments = @{ Type = 'CodeSigningCert'; KeyAlgorithm = 'RSA'; KeyLength = 3072 } },
            @{ Name = 'rsa2048'; Arguments = @{ Type = 'CodeSigningCert'; KeyAlgorithm = 'RSA'; KeyLength = 2048 } },
            @{ Name = 'ecdsa256'; Arguments = @{ Type = 'CodeSigningCert'; KeyAlgorithm = 'ECDSA_nistP256' } },
            @{ Name = 'notCodeSigning'; Arguments = @{ Type = 'Custom'; KeyAlgorithm = 'RSA'; KeyLength = 2048; TextExtension = @('2.5.29.37={text}1.3.6.1.5.5.7.3.1') } })) {
        $arguments = $spec.Arguments
        $certificate = New-SelfSignedCertificate @arguments -Subject ('CN=PC Steward fixture ' + $spec.Name + ' ' + [Guid]::NewGuid().ToString('N')) -CertStoreLocation 'Cert:\CurrentUser\My' -KeyExportPolicy NonExportable -HashAlgorithm SHA256 -NotAfter (Get-Date).AddDays(1)
        $created.Add($certificate.Thumbprint)
        $certificates[$spec.Name] = Get-Item -LiteralPath ('Cert:\CurrentUser\My\' + $certificate.Thumbprint)
    }
    $pins = [ordered]@{}
    foreach ($name in $certificates.Keys) { $pins[$name] = [ordered]@{ der = [Convert]::ToBase64String($certificates[$name].RawData); pin = Get-PCStewardKeyPin -CertificateDer $certificates[$name].RawData } }

    $primary = $certificates['rsa3072']
    $primaryPin = $pins['rsa3072'].pin
    function New-SignedProbe([string]$Name, $Certificate) {
        $path = Join-Path $WorkRoot "$Name.ps1"
        [IO.File]::WriteAllText($path, "# probe $Name`r`n'probe'`r`n", [Text.UTF8Encoding]::new($true))
        $null = Set-AuthenticodeSignature -FilePath $path -Certificate $Certificate -HashAlgorithm SHA256
        $path
    }
    $signed = New-SignedProbe 'signed' $primary
    $tampered = New-SignedProbe 'tampered' $primary
    $content = [IO.File]::ReadAllText($tampered)
    [IO.File]::WriteAllText($tampered, $content.Replace("'probe'", "'other'"), [Text.UTF8Encoding]::new($true))
    $otherKey = New-SignedProbe 'other-key' $certificates['rsa2048']
    $unsigned = Join-Path $WorkRoot 'unsigned.ps1'
    [IO.File]::WriteAllText($unsigned, "'probe'`r`n", [Text.UTF8Encoding]::new($true))
    $notCodeSigning = Join-Path $WorkRoot 'not-code-signing.ps1'
    [IO.File]::WriteAllText($notCodeSigning, "'probe'`r`n", [Text.UTF8Encoding]::new($true))
    # PowerShell may refuse to sign with a server-auth-only certificate; the file is then unsigned, which is also a refusal.
    $serverSigned = $null
    try { $serverSigned = Set-AuthenticodeSignature -FilePath $notCodeSigning -Certificate $certificates['notCodeSigning'] -HashAlgorithm SHA256 } catch { $serverSigned = $null }

    $checks = [ordered]@{
        signed = Get-Outcome { Test-PCStewardPinnedSignature -Path $signed -Pins @($primaryPin) }
        signedEitherPin = Get-Outcome { Test-PCStewardPinnedSignature -Path $signed -Pins @($pins['ecdsa256'].pin, $primaryPin) }
        tampered = Get-Outcome { Test-PCStewardPinnedSignature -Path $tampered -Pins @($primaryPin) }
        otherKey = Get-Outcome { Test-PCStewardPinnedSignature -Path $otherKey -Pins @($primaryPin) }
        unsigned = Get-Outcome { Test-PCStewardPinnedSignature -Path $unsigned -Pins @($primaryPin) }
        notCodeSigning = Get-Outcome { Test-PCStewardPinnedSignature -Path $notCodeSigning -Pins @($pins['notCodeSigning'].pin) }
        wrongCertificatePin = Get-Outcome { Invoke-PCStewardReleaseSigning -PayloadRoot $WorkRoot -Certificate $primary -Pin $pins['rsa2048'].pin -ProductVersion '0.1.0' -MsiPath (Join-Path $WorkRoot 'never.msi') }
    }
    $badDer = Get-Outcome { Get-PCStewardKeyPin -CertificateDer ([byte[]](0x30, 0x03, 0x02, 0x01, 0x01)) }

    # Council review SC-3: the release script's approved-image check (Windows PowerShell 5.1 only, like the release script and
    # the integrity helper). A copied catalog-signed system program stands in for an unsigned apphost: it has no embedded
    # signature, so Windows can sign it.
    $images = $null
    if ($PSVersionTable.PSEdition -eq 'Desktop') {
        . (Join-Path $RepositoryRoot 'scripts\OwnerOnlyPayloadIntegrity.ps1')
        $system = [Environment]::SystemDirectory
        function New-ImagePayload([string]$Name, [bool]$SwapDesktop) {
            $root = Join-Path $WorkRoot $Name
            New-Item -ItemType Directory -Path $root | Out-Null
            foreach ($leaf in @('PCSteward.ElevatedHelper.exe', 'PCSteward.Desktop.exe')) { Copy-Item -LiteralPath (Join-Path $system 'whoami.exe') -Destination (Join-Path $root $leaf) }
            if ($SwapDesktop) {
                # One byte of section data changed: still a well-formed program Windows signs, but not the approved image.
                $path = Join-Path $root 'PCSteward.Desktop.exe'
                $bytes = [IO.File]::ReadAllBytes($path); $bytes[$bytes.Length - 1] = $bytes[$bytes.Length - 1] -bxor 1; [IO.File]::WriteAllBytes($path, $bytes)
            }
            $root
        }
        $approved = @{
            'PCSteward.Desktop.exe' = [PCSteward.Deployment.PayloadIntegrity]::GetUnsignedImage((Join-Path $system 'whoami.exe'))
            'PCSteward.ElevatedHelper.exe' = [PCSteward.Deployment.PayloadIntegrity]::GetUnsignedImage((Join-Path $system 'whoami.exe'))
        }
        # The same primitive the signing function calls, on a signed copy of the approved image.
        $matching = New-ImagePayload 'images-match' $false
        $null = Set-AuthenticodeSignature -FilePath (Join-Path $matching 'PCSteward.Desktop.exe') -Certificate $primary -HashAlgorithm SHA256
        $matchOutcome = Get-Outcome { [PCSteward.Deployment.PayloadIntegrity]::AssertSignedImage((Join-Path $matching 'PCSteward.Desktop.exe'), $approved['PCSteward.Desktop.exe']); 'match' }
        # A changed program in place of the approved Desktop image is refused straight after its signature: no MSI.
        $swapped = New-ImagePayload 'images-swapped' $true
        $swapMsi = Join-Path $WorkRoot 'swapped.msi'
        $swapOutcome = Get-Outcome { Invoke-PCStewardReleaseSigning -PayloadRoot $swapped -Certificate $primary -Pin $primaryPin -ProductVersion '0.1.0' -MsiPath $swapMsi -ApprovedImages $approved }
        # An approval that does not name both executables is refused before anything is signed.
        $partial = New-ImagePayload 'images-partial' $false
        $partialOutcome = Get-Outcome { Invoke-PCStewardReleaseSigning -PayloadRoot $partial -Certificate $primary -Pin $primaryPin -ProductVersion '0.1.0' -MsiPath (Join-Path $WorkRoot 'partial.msi') -ApprovedImages @{ 'PCSteward.Desktop.exe' = $approved['PCSteward.Desktop.exe'] } }
        $images = [ordered]@{
            match = $matchOutcome
            swapped = $swapOutcome
            swappedMsiWritten = (Test-Path -LiteralPath $swapMsi)
            partial = $partialOutcome
            partialSignedAnything = @(foreach ($leaf in @('PCSteward.Desktop.exe', 'PCSteward.ElevatedHelper.exe')) { [string](Get-AuthenticodeSignature -LiteralPath (Join-Path $partial $leaf)).SignatureType }) -contains 'Authenticode'
        }
    }
    $results = [ordered]@{ edition = $PSVersionTable.PSEdition; pins = $pins; checks = $checks; badDer = $badDer; notCodeSigningSigned = [bool]($serverSigned -and $serverSigned.SignerCertificate); images = $images }
    [IO.File]::WriteAllText((Join-Path $WorkRoot 'results.json'), ($results | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
    Write-Output 'PASS: release signing fixtures ran'
}
finally {
    foreach ($thumbprint in $created) { Remove-Item -LiteralPath ('Cert:\CurrentUser\My\' + $thumbprint) -DeleteKey -ErrorAction SilentlyContinue }
}
