#requires -Version 7.6
using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.X509Certificates
using namespace System.Text.Json
using namespace Kitopia.Feature.Downloads

param([string]$ToolDirectory = (Join-Path $PSScriptRoot 'bin/Release/net10.0'))
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$entry = Join-Path $ToolDirectory 'ReleaseCertificates.ps1'
$dll = Join-Path $ToolDirectory 'ReleaseCertificates.dll'
Add-Type -Path $dll
if (-not [MLDsa]::IsSupported) { throw 'This test requires native ML-DSA.' }

function Assert-Condition([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

# Exercise the actual PowerShell entry point with ephemeral answers to its masked prompts.
function Read-Host([string]$Prompt, [switch]$AsSecureString) {
    if (-not $AsSecureString) { throw 'Unmasked prompt.' }
    $purpose = ($Prompt -replace '^Confirm ', '').Split(' ')[0]
    return ConvertTo-SecureString $answers[$purpose] -AsPlainText -Force
}

function Invoke-Operation([hashtable]$Options, [string]$ExpectedError = '') {
    $failed = $false
    try { $result = & $entry -Directory $directory @Options }
    catch { $failed = $true; $result = $_.Exception.Message }
    foreach ($secret in $answers.Values) {
        Assert-Condition (-not ([string]$result).Contains($secret)) 'Output included a password.'
    }
    if ($ExpectedError) {
        Assert-Condition ($failed -and $result -match $ExpectedError) "Expected failure matching '$ExpectedError', got $result"
    }
    elseif ($failed) { throw $result }
}

function Get-VerifiedPolicy {
    $envelope = [JsonSerializer]::Deserialize([IO.File]::ReadAllText($policyPath), [SignedEnvelope], [ArtifactProtocol]::Json)
    return $verifier.VerifyPolicy($envelope)
}

function Set-TestPolicy([long]$Version, [int]$ExpiryDays) {
    $now = [DateTimeOffset]::UtcNow
    $policy = [TrustPolicy]::new($Version, $now.AddDays(-2), $now.AddDays($ExpiryDays), $revoked, $artifacts, 1234)
    $signed = [ArtifactProtocol]::SignPolicy($policy, $root, $key)
    [IO.File]::WriteAllText($policyPath, [JsonSerializer]::Serialize($signed, [SignedEnvelope], [ArtifactProtocol]::Json))
}

function Assert-RenewalRejected([bool]$Recover = $false) {
    $before = (Get-FileHash -LiteralPath $policyPath).Hash
    Invoke-Operation @{Renew = $true; RecoverExpired = $Recover} 'Release certificate operation failed'
    Assert-Condition ((Get-FileHash -LiteralPath $policyPath).Hash -eq $before) 'Failed renewal modified the original.'
    Assert-Condition (-not (Test-Path -LiteralPath "$policyPath.tmp")) 'Temporary policy was left behind.'
}

$answers = @{}
foreach ($name in 'root', 'client', 'plugin', 'scenario', 'log') {
    $answers[$name] = '临时-' + [Convert]::ToHexString([RandomNumberGenerator]::GetBytes(24))
}
$sandbox = [IO.Directory]::CreateTempSubdirectory('Kitopia-ReleaseCertificates-').FullName
$directory = Join-Path $sandbox 'offline materials'
$policyPath = Join-Path $directory 'policy.signed.json'
$verifier = $key = $null
try {
    $logPassword = $answers.log
    $answers.log = 'too-short'
    Invoke-Operation @{Initialize = $true} 'too short'
    $answers.log = $answers.plugin
    Invoke-Operation @{Initialize = $true} 'distinct passwords'
    Assert-Condition (-not (Test-Path -LiteralPath $directory)) 'Duplicate passwords left a directory.'
    $answers.log = $logPassword
    Invoke-Operation @{Initialize = $true; ValidDays = 366}
    Assert-Condition ((Get-ChildItem -LiteralPath $directory -Force).Count -eq 11) 'Unexpected file count.'
    $root = [IO.File]::ReadAllBytes((Join-Path $directory 'root.der'))
    $key = [MLDsa]::ImportEncryptedPkcs8PrivateKey($answers.root, [IO.File]::ReadAllBytes((Join-Path $directory 'root.p8')))
    $verifier = [ArtifactProtocol]::new($root)
    Assert-Condition (-not (Get-ChildItem -LiteralPath $sandbox -Filter '*.tmp')) 'Temporary directory was left behind.'
    $policy = Get-VerifiedPolicy
    Assert-Condition ($policy.Version -eq 1 -and $policy.MinimumClientSequence -eq 0 -and
        $policy.RevokedCertificates.Length -eq 0 -and $policy.RevokedArtifacts.Length -eq 0 -and
        ($policy.ExpiresAt - $policy.IssuedAt).TotalDays -eq 366) 'Unexpected initial policy.'
    Invoke-Operation @{Initialize = $true} 'new directory'
    foreach ($name in 'client', 'plugin', 'scenario', 'log') {
        $cert = [X509CertificateLoader]::LoadCertificateFromFile((Join-Path $directory "$name.der"))
        $leaf = [MLDsa]::ImportEncryptedPkcs8PrivateKey($answers[$name], [IO.File]::ReadAllBytes((Join-Path $directory "$name.p8")))
        try {
            $eku = $cert.Extensions['2.5.29.37'].EnhancedKeyUsages
            Assert-Condition ($eku.Count -eq 1 -and $eku[0].Value -eq [ArtifactProtocol]::Purpose($name)) "Wrong $name EKU."
            Assert-Condition ([Convert]::ToBase64String($cert.PublicKey.ExportSubjectPublicKeyInfo()) -ceq
                [Convert]::ToBase64String($leaf.ExportSubjectPublicKeyInfo())) "Wrong $name key."
            $years = if ($name -eq 'client') { 2 } else { 1 }
            Assert-Condition ([Math]::Abs(($cert.NotAfter.ToUniversalTime() - [DateTime]::UtcNow.AddYears($years)).TotalMinutes) -lt 5) "Wrong $name lifetime."
        }
        finally { $leaf.Dispose(); $cert.Dispose() }
    }
    $issue = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $issue.UseShellExecute = $false
    foreach ($arg in $dll, 'issue', (Join-Path $directory 'root'), 'log', (Join-Path $sandbox 'reissued')) { $issue.ArgumentList.Add($arg) }
    $issue.Environment['KITOPIA_ROOT_PASSWORD'] = $answers.root
    $issue.Environment['KITOPIA_SIGNER_PASSWORD'] = $answers.log
    $process = [Diagnostics.Process]::Start($issue)
    try { $process.WaitForExit(); Assert-Condition ($process.ExitCode -eq 0) 'Standalone log issuance failed.' }
    finally { $process.Dispose() }

    $revoked = [string[]]@(('A' * 64), ('b' * 64))
    $artifacts = [guid[]]@([guid]::NewGuid(), [guid]::NewGuid())
    Set-TestPolicy 77 1
    Assert-RenewalRejected $true
    $originalPassword = $answers.root
    $answers.root = $answers.log
    Assert-RenewalRejected
    $answers.root = $originalPassword
    [IO.File]::WriteAllText("$policyPath.tmp", 'reserved')
    Invoke-Operation @{Renew = $true} 'Release certificate operation failed'
    Assert-Condition ([IO.File]::ReadAllText("$policyPath.tmp") -eq 'reserved') 'Clobbered another renewal.'
    [IO.File]::Delete("$policyPath.tmp")
    foreach ($expired in $false, $true) {
        if ($expired) { Set-TestPolicy 77 -1; Assert-RenewalRejected }
        $original = [IO.File]::ReadAllBytes($policyPath)
        $signed = [JsonSerializer]::Deserialize([IO.File]::ReadAllText($policyPath), [SignedEnvelope], [ArtifactProtocol]::Json)
        $signed.Signature[0] = $signed.Signature[0] -bxor 1
        [IO.File]::WriteAllText($policyPath, [JsonSerializer]::Serialize($signed, [SignedEnvelope], [ArtifactProtocol]::Json))
        Assert-RenewalRejected $expired
        [IO.File]::WriteAllBytes($policyPath, $original)
        $rootPath = Join-Path $directory 'root.der'
        $wrongRoot = $root.Clone()
        $wrongRoot[-1] = $wrongRoot[-1] -bxor 1
        [IO.File]::WriteAllBytes($rootPath, $wrongRoot)
        Assert-RenewalRejected $expired
        [IO.File]::WriteAllBytes($rootPath, $root)
        Invoke-Operation @{Renew = $true; RecoverExpired = $expired; ValidDays = 30}
        $policy = Get-VerifiedPolicy
        Assert-Condition ($policy.Version -eq 78 -and $policy.MinimumClientSequence -eq 1234 -and
            ($policy.ExpiresAt - $policy.IssuedAt).TotalDays -eq 30 -and
            ($policy.RevokedCertificates -join ',') -ceq ($revoked -join ',') -and
            ($policy.RevokedArtifacts -join ',') -eq ($artifacts -join ',')) 'Renewal changed protected fields.'
    }
    Set-TestPolicy ([long]::MaxValue) 1
    Assert-RenewalRejected
}
finally {
    if ($key) { $key.Dispose() }
    if ($verifier) { $verifier.Dispose() }
    [IO.Directory]::Delete($sandbox, $true)
}
'PASS: isolated initialization, log issuance, renewal, expired recovery, rejection cases and cleanup.'
