$ErrorActionPreference = 'Stop'
$script:AgentWorkspaceRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$script:AgentWorkspaceDotnet = Join-Path $script:AgentWorkspaceRoot '.tools/dotnet/dotnet.exe'
if (-not (Test-Path -LiteralPath $script:AgentWorkspaceDotnet)) { throw '请先运行 tools/bootstrap.ps1 安装项目隔离SDK。' }
$env:DOTNET_ROOT = Split-Path -Parent $script:AgentWorkspaceDotnet
$env:NUGET_PACKAGES = Join-Path $script:AgentWorkspaceRoot '.nuget/packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
Set-Location -LiteralPath $script:AgentWorkspaceRoot
