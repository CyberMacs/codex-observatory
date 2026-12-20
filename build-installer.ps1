param([Parameter(Mandatory=$true)][string]$PayloadDir, [string]$DotnetPath = 'dotnet')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
[xml]$properties = Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props')
$Version = $properties.Project.PropertyGroup.WorkTankVersion
$output = Join-Path ([System.IO.Path]::GetTempPath()) ('observatory-installer-publish-' + [guid]::NewGuid().ToString('N'))
& $DotnetPath publish (Join-Path $root 'Installer\OpenAIWorkTank.Installer.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true "-p:PayloadDir=$PayloadDir" -o $output
if ($LASTEXITCODE -ne 0) { throw 'Installer publish failed.' }
$built = Join-Path $output 'OpenAIWorkTank-Setup.exe'
if (-not (Test-Path $built)) { throw 'A telepítő .exe nem készült el.' }
Copy-Item $built (Join-Path $root "Final\OpenAIWorkTank-Setup-v$Version.exe") -Force
Write-Host 'Kesz telepito:' (Join-Path $root "Final\OpenAIWorkTank-Setup-v$Version.exe")
