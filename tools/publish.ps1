param([string]$SourceCommit)

. (Join-Path $PSScriptRoot 'Use-Toolchain.ps1')
[string[]]$sourceVersion = if ($SourceCommit) { "-p:SourceRevisionId=$SourceCommit" } else { @() }
python (Join-Path $PSScriptRoot 'prepare_fonts.py') --check
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$version = ([xml](Get-Content -LiteralPath 'Directory.Build.props' -Raw)).Project.PropertyGroup.Version
$output = Join-Path $script:AgentWorkspaceRoot "artifacts/publish/AgentWorkspace-$version-win-x64"
if (Test-Path -LiteralPath $output) {
    $publishBoundary = [System.IO.Path]::GetFullPath((Join-Path $script:AgentWorkspaceRoot 'artifacts/publish')) + [System.IO.Path]::DirectorySeparatorChar
    $resolvedOutput = (Resolve-Path -LiteralPath $output).Path
    $previousOutput = $resolvedOutput + '-previous-' + (Get-Date -Format 'yyyyMMddHHmmssfff')
    if (-not $resolvedOutput.StartsWith($publishBoundary,[System.StringComparison]::OrdinalIgnoreCase) -or
        -not ([System.IO.Path]::GetFullPath($previousOutput)).StartsWith($publishBoundary,[System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'Publish move targets are outside the verified artifact directory.'
    }
    Move-Item -LiteralPath $resolvedOutput -Destination $previousOutput
}
New-Item -ItemType Directory -Force -Path $output | Out-Null
Set-Content -LiteralPath (Join-Path $output '.publishing-incomplete') -Value 'Do not distribute until publishing completes.'
& $script:AgentWorkspaceDotnet publish 'src/AgentWorkspace.Desktop/AgentWorkspace.Desktop.csproj' -c Release -r win-x64 --self-contained true -p:PublishTrimmed=false -o $output -v minimal @sourceVersion
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
# Compare separate publishes before sharing one self-contained runtime between processes.
$stage = Join-Path $output ('.worker-' + [Guid]::NewGuid().ToString('N'))
& $script:AgentWorkspaceDotnet publish 'src/AgentWorkspace.Worker/AgentWorkspace.Worker.csproj' -c Release -r win-x64 --self-contained true -p:PublishTrimmed=false -o $stage -v minimal @sourceVersion
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$stage = (Get-Item -LiteralPath $stage).FullName
$root = (Get-Item -LiteralPath $output).FullName
if ((Split-Path $stage -Parent) -ne $root -or (Split-Path $stage -Leaf) -notmatch '^\.worker-[a-f0-9]{32}$' -or
    ((Get-Item $stage).Attributes -band [IO.FileAttributes]::ReparsePoint) -or (Get-ChildItem $output -Recurse -Force -Attributes ReparsePoint)) {
    throw 'Invalid worker publishing directory.'
}
$sharedBytes = 0L
$sharedCount = 0
foreach ($file in (Get-ChildItem -LiteralPath $stage -Recurse -Force -File)) {
    $relative = $file.FullName.Substring($stage.Length + 1)
    $target = [IO.Path]::GetFullPath((Join-Path $root $relative))
    if (!$target.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid runtime destination.' }
    if (Test-Path -LiteralPath $target) {
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $target).Hash) {
            throw "Conflicting runtime file $relative"
        }
        $sharedCount++
        $sharedBytes += $file.Length
    } else {
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $target
    }
}
Remove-Item -LiteralPath $stage -Recurse -Force
Write-Output "Shared $sharedCount files ($sharedBytes bytes)."
foreach ($docName in @('USER_GUIDE.md','DEPLOYMENT.md')) { Copy-Item -LiteralPath (Join-Path $script:AgentWorkspaceRoot "docs/$docName") -Destination (Join-Path $output $docName) }
$guideImages = Join-Path $output 'ui'
New-Item -ItemType Directory -Force -Path $guideImages | Out-Null
foreach ($match in [regex]::Matches((Get-Content (Join-Path $output 'USER_GUIDE.md') -Raw), '!\[[^\]]*\]\(ui/([\w.-]+\.png)\)')) {
    Copy-Item -LiteralPath (Join-Path $script:AgentWorkspaceRoot ("docs/ui/" + $match.Groups[1].Value)) -Destination $guideImages
}
python (Join-Path $PSScriptRoot 'generate_notices.py') $output
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Remove-Item -LiteralPath (Join-Path $output '.publishing-incomplete')
Get-FileHash -LiteralPath (Join-Path $output 'AgentWorkspace.exe') -Algorithm SHA256
