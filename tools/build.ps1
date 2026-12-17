param([switch]$Locked)
. (Join-Path $PSScriptRoot 'Use-Toolchain.ps1')
$restoreOptions = @('restore','AgentWorkspace.sln')
if ($Locked) { $restoreOptions += '--locked-mode' }
& $script:AgentWorkspaceDotnet @restoreOptions
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& $script:AgentWorkspaceDotnet build 'AgentWorkspace.sln' --no-restore -v minimal
exit $LASTEXITCODE
