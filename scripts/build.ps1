[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$solution = Join-Path (Split-Path $PSScriptRoot -Parent) 'SecuroLauncher.slnx'

dotnet build $solution --configuration $Configuration -m:1
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)." }

dotnet test $solution --configuration $Configuration --no-build -m:1
if ($LASTEXITCODE -ne 0) { throw "Tests failed ($LASTEXITCODE)." }
