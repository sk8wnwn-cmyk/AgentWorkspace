param([switch]$Validation)

. (Join-Path $PSScriptRoot 'Use-Toolchain.ps1')
$wix = Join-Path $script:AgentWorkspaceRoot '.tools/wix/wix.exe'
if (-not (Test-Path -LiteralPath $wix)) { throw '请先运行 tools/bootstrap.ps1 -InstallerTools。' }

$version = ([xml](Get-Content -LiteralPath 'Directory.Build.props' -Raw)).Project.PropertyGroup.Version
$output = Join-Path $script:AgentWorkspaceRoot 'artifacts/installers'
$work = Join-Path $script:AgentWorkspaceRoot "artifacts/build/setup/$version"
$displayName = 'Agent Workspace'
$installDirectory = 'AgentWorkspace'
$upgradeCode = '{247BF21A-F5CA-4B12-9B6D-EA2FB88D1797}'
$suffix = ''
$identity = 'agentworkspace'
if ($Validation) {
    $displayName = 'Agent Workspace Installer Validation'
    $installDirectory = 'AgentWorkspaceInstallerValidation'
    $upgradeCode = '{E29831C2-7E10-47B6-855C-96F7B68DE9EF}'
    $suffix = '-validation'
    $identity = 'agentworkspace-validation'
    $output = Join-Path $work 'validation'
}
New-Item -ItemType Directory -Force -Path $work, $output | Out-Null
& (Join-Path $PSScriptRoot 'generate_setup_assets.ps1') -OutputDirectory $work

$generatorArgs = @((Join-Path $PSScriptRoot 'generate_msi.py'), '--bundle')
if ($Validation) { $generatorArgs += '--validation' }
python @generatorArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$authoring = if ($Validation) { 'packaging/AgentWorkspace.validation.bundle.generated.wxs' } else { 'packaging/AgentWorkspace.bundle.generated.wxs' }
$package = Select-Xml -LiteralPath $authoring -XPath '//w:Package' -Namespace @{ w = 'http://wixtoolset.org/schemas/v4/wxs' }
$productCode = $package.Node.ProductCode
$msi = Join-Path $work "$identity.msi"
& $wix build $authoring 'packaging/InstallerUI.wxs' -loc 'packaging/Installer.zh-CN.wxl' -arch x64 -ext 'WixToolset.UI.wixext/5.0.2' -culture zh-cn -cabcache (Join-Path $script:AgentWorkspaceRoot '.tools/wix-cabcache') -o $msi
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$installer = Join-Path $output "AgentWorkspace-$version-Setup$suffix.exe"
$defines = @(
    '-d', "DisplayName=$displayName", '-d', "Version=$version", '-d', "ProductCode=$productCode",
    '-d', "MsiSource=$msi", '-d', "BundleUpgradeCode=$upgradeCode", '-d', "InstallDirectory=$installDirectory",
    '-d', "AssetFolder=$work"
)
if ($Validation) { $defines += '-d', 'Validation=1' }
& $wix build 'packaging/Setup.wxs' -arch x64 -ext 'WixToolset.BootstrapperApplications.wixext/5.0.2' -ext 'WixToolset.Util.wixext/5.0.2' @defines -o $installer
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Get-FileHash -LiteralPath $installer -Algorithm SHA256 | Format-List
