#requires -Version 7.0
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory, ParameterSetName = 'Initialize')][switch]$Initialize,
    [Parameter(Mandatory, ParameterSetName = 'Renew')][switch]$Renew,
    [Parameter(ParameterSetName = 'Renew')][switch]$RecoverExpired,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$Directory,
    [ValidateRange(1, 366)][int]$ValidDays = 365
)

$ErrorActionPreference = 'Stop'
$tool = Join-Path $PSScriptRoot 'ReleaseCertificates.dll'
if (-not (Test-Path -LiteralPath $tool -PathType Leaf)) {
    throw 'Run the script beside the published ReleaseCertificates.dll.'
}
$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Directory)
$start = [System.Diagnostics.ProcessStartInfo]::new('dotnet')
$start.UseShellExecute = $false
$start.RedirectStandardInput = $true
[void]$start.Environment.Remove('KITOPIA_ROOT_PASSWORD')
[void]$start.Environment.Remove('KITOPIA_SIGNER_PASSWORD')
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$start.StandardInputEncoding = [System.Text.UTF8Encoding]::new($false, $true)
$start.ArgumentList.Add($tool)
$start.ArgumentList.Add($PSCmdlet.ParameterSetName.ToLowerInvariant())
$start.ArgumentList.Add($target)
$start.ArgumentList.Add([string]$ValidDays)
if ($RecoverExpired) { $start.ArgumentList.Add('--recover-expired') }

$purposes = @('root')
if ($Initialize) {
    if (Test-Path -LiteralPath $target) { throw 'Initialization requires a new directory.' }
    $purposes += 'client', 'plugin', 'scenario', 'log'
}
elseif (-not $Renew) { throw 'Select -Initialize or -Renew.' }

# Keep passwords off the command line, output streams and process environment.
$passwords = [System.Collections.Generic.List[securestring]]::new()
try {
    foreach ($purpose in $purposes) {
        $secret = Read-Host -Prompt "$purpose password (at least 16 characters)" -AsSecureString
        $passwords.Add($secret)
        if ($secret.Length -lt 16) { throw 'Password is too short.' }
        if ($Initialize) {
            $confirmation = Read-Host -Prompt "Confirm $purpose password" -AsSecureString
            try {
                if (-not [string]::Equals([System.Net.NetworkCredential]::new('', $secret).Password,
                        [System.Net.NetworkCredential]::new('', $confirmation).Password)) {
                    throw 'Passwords do not match.'
                }
            }
            finally { $confirmation.Dispose() }
        }
    }
    $process = [System.Diagnostics.Process]::Start($start)
    try {
        try {
            foreach ($secret in $passwords) {
                $process.StandardInput.WriteLine([System.Net.NetworkCredential]::new('', $secret).Password)
            }
        }
        finally { $process.StandardInput.Close() }
        $errors = $process.StandardError.ReadToEndAsync()
        $result = $process.StandardOutput.ReadToEnd()
        $process.WaitForExit()
        $detail = $errors.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { throw "Release certificate operation failed. $detail" }
        $result.TrimEnd()
    }
    finally { $process.Dispose() }
}
finally {
    foreach ($secret in $passwords) { $secret.Dispose() }
}
