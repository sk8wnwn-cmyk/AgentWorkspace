param([switch]$InstallerTools)
$ErrorActionPreference = 'Stop'
$bootstrapRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$sdkTarget = Join-Path $bootstrapRoot '.tools/dotnet'
$sdkExe = Join-Path $sdkTarget 'dotnet.exe'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
if (-not (Test-Path -LiteralPath $sdkExe)) {
    $releases = Invoke-RestMethod -Uri 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json'
    $release = $releases.releases | Where-Object { $_.sdk.version -eq '10.0.404' } | Select-Object -First 1
    $archive = $release.sdk.files | Where-Object { $_.rid -eq 'win-x64' -and $_.name -like '*.zip' } | Select-Object -First 1
    if (-not $archive) { throw '指定SDK未在官方发布元数据中找到。' }
    New-Item -ItemType Directory -Force -Path $sdkTarget | Out-Null
    $archivePath = Join-Path $bootstrapRoot '.tools/dotnet-sdk.zip'
    Invoke-WebRequest -Uri $archive.url -OutFile $archivePath -TimeoutSec 600
    if ((Get-FileHash -LiteralPath $archivePath -Algorithm SHA512).Hash -ne $archive.hash) { throw 'SDK SHA512不匹配。' }
    Expand-Archive -LiteralPath $archivePath -DestinationPath $sdkTarget -Force
}
& $sdkExe --version
if ($InstallerTools -and -not (Test-Path -LiteralPath (Join-Path $bootstrapRoot '.tools/wix/wix.exe'))) {
    & $sdkExe tool install wix --version 5.0.2 --tool-path (Join-Path $bootstrapRoot '.tools/wix') --add-source 'https://api.nuget.org/v3/index.json'
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
if ($InstallerTools) {
    Push-Location -LiteralPath $bootstrapRoot
    try {
        foreach ($extension in 'UI', 'BootstrapperApplications', 'Util') {
            & (Join-Path $bootstrapRoot '.tools/wix/wix.exe') extension add "WixToolset.$extension.wixext/5.0.2"
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        }
    } finally { Pop-Location }
}
