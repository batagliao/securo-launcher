[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'src/SecuroLauncher/SecuroLauncher.csproj'
$output = Join-Path $root 'artifacts/win-x64'

& (Join-Path $PSScriptRoot 'build.ps1')
dotnet publish $project --configuration Release --runtime win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=embedded `
    --output $output
if ($LASTEXITCODE -ne 0) { throw "Publish failed ($LASTEXITCODE)." }

$executable = Join-Path $output 'SecuroLauncher.exe'
$hash = (Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath (Join-Path $output 'SHA256SUMS.txt') -Value "$hash  SecuroLauncher.exe" -Encoding ascii
Write-Output $executable
