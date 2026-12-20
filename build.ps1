param([switch]$Installer, [string]$DotnetPath = 'dotnet')
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    [xml]$properties = Get-Content -LiteralPath .\Directory.Build.props
    $version = $properties.Project.PropertyGroup.WorkTankVersion
    $stage = Join-Path ([System.IO.Path]::GetTempPath()) ('observatory-publish-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force .\Final | Out-Null
    & $DotnetPath build .\OpenAIWorkTank.csproj -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    & $DotnetPath run --project .\Tests\OpenAIWorkTank.Tests.csproj -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
    & $DotnetPath publish .\OpenAIWorkTank.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o $stage
    if ($LASTEXITCODE -ne 0) { throw 'App publish failed.' }
    Copy-Item (Join-Path $stage 'OpenAIWorkTank.exe') ".\Final\OpenAIWorkTank-Portable-v$version.exe" -Force
    & $DotnetPath publish .\Cli\OpenAIWorkTank.Cli.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o (Join-Path $stage 'cli')
    if ($LASTEXITCODE -ne 0) { throw 'Quota CLI publish failed.' }
    Copy-Item (Join-Path $stage 'cli\CodexQuota.exe') (Join-Path $stage 'CodexQuota.exe')
    Copy-Item (Join-Path $stage 'CodexQuota.exe') ".\Final\CodexQuota-v$version.exe" -Force
    & $DotnetPath publish .\Uninstaller\OpenAIWorkTank.Uninstaller.csproj -c Release -r win-x64 --self-contained true -o (Join-Path $stage 'uninstaller')
    if ($LASTEXITCODE -ne 0) { throw 'Uninstaller publish failed.' }
    Copy-Item (Join-Path $stage 'uninstaller\Uninstall.exe') (Join-Path $stage 'Uninstall.exe')
    Copy-Item (Join-Path $stage 'Uninstall.exe') ".\Final\OpenAIWorkTank-Uninstall-v$version.exe" -Force
    if ($Installer) { & .\build-installer.ps1 -PayloadDir $stage -DotnetPath $DotnetPath }
} finally { Pop-Location }
