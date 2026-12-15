#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string] $RootCertificate,
    [ValidateNotNullOrEmpty()][string] $ApiBaseUrl = 'https://api.kitopia.top:5111',
    [ValidateNotNullOrEmpty()][string] $LegacyBaseUrl = 'https://update.kitopia.top'
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $RootCertificate).ProviderPath
$project = Join-Path $PSScriptRoot 'VerifyDeployment.csproj'
& dotnet run --project $project --configuration Release -- $root $ApiBaseUrl $LegacyBaseUrl
exit $LASTEXITCODE
