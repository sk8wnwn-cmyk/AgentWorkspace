param([switch]$Desktop)
. (Join-Path $PSScriptRoot 'Use-Toolchain.ps1')
& (Join-Path $PSScriptRoot 'build.ps1')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$env:AGENTWORKSPACE_RUN_UI_TESTS = if ($Desktop) { '1' } else { '0' }
& $script:AgentWorkspaceDotnet test 'AgentWorkspace.sln' --no-build --no-restore -v minimal --logger 'trx;LogFilePrefix=run' --results-directory 'artifacts/test-results'
exit $LASTEXITCODE
