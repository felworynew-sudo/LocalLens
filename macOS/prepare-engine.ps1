# Windows build helper. Only the two official Node archives are downloaded.
# External dependencies: Windows curl.exe and tar.exe. The app itself stays offline.
# Usage: .\prepare-engine.ps1 -OutputDirectory D:\Builds\LensMac [-Offline]
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][ValidateNotNullOrEmpty()][string]$OutputDirectory,
    [switch]$Offline
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory))
$source = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\src')).Path
$payload = Join-Path $root 'payload'
$utf8 = New-Object Text.UTF8Encoding($false)
$ver = 'v22.24.0'
$url = "https://nodejs.org/dist/$ver"
# https://nodejs.org/en/blog/release/v22.24.0
$expected = [ordered]@{
    'arm64' = '3c50870c74752340f1413be9b5005f1b1d71dbbe8e1a890a9425568614a75b5b'
    'x64' = 'c31d8e8e0312aa534472f9bbc08745cc00df11ec32038a29a52c34a486478741'
}
# The model checksum also appears in src/engine/models.json under models.en-ru.
$modelChecks = [ordered]@{
    'model.bin' = '184cb5cda528eeefc0f75f5d0035d787b71d74af135e3c5608d01ae02ecfb920'
    'lexicalShortlist.bin' = '4d91839726b960e70b6d05c53d0cffd16262832b1c0e1ea99d66f412dcc6a239'
    'vocab.bin' = '56ee63e14e8cb926c394242adc3ed7cc602644c3d33058cff2ce2959d52a6258'
    'worker/bergamot-translator-worker.wasm' = '95a2b58dd6773bf1b3f345d71f9149928b9f75f4ec9c9064c0b3e42c298671b2'
}

function Get-LensSHA256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}
function New-LensDirectory([string]$Path) {
    $dir = [IO.Directory]::CreateDirectory($Path)
    if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing linked staging directory $Path" }
}
function Copy-LensResource([string]$From, [string]$RelativePath) {
    $to = Join-Path $payload $RelativePath
    Copy-Item -LiteralPath $From -Destination $to -Force
    if ((Get-LensSHA256 $From) -ne (Get-LensSHA256 $to)) { throw "Copy failed for $RelativePath" }
    $manifest.Add($RelativePath)
}

New-LensDirectory $root
foreach ($dir in 'payload','payload/Resources','payload/Resources/engine','payload/Resources/engine/worker','payload/Resources/engine/notices') {
    New-LensDirectory (Join-Path $root $dir)
}
$manifest = [Collections.Generic.List[string]]::new()
$tar = (Get-Command tar.exe -CommandType Application | Select-Object -First 1).Source
foreach ($cpu in $expected.Keys) {
    $name = "node-$ver-darwin-$cpu"
    $tgz = Join-Path $root "$name.tar.gz"
    if (!(Test-Path -LiteralPath $tgz -PathType Leaf)) {
        if ($Offline) { throw "Missing $name.tar.gz in $root" }
        $download = "$tgz.download"
        & curl.exe --fail --silent --show-error --location --proto '=https' --proto-redir '=https' --max-time 300 --retry 2 -o $download "$url/$name.tar.gz"
        if ($LASTEXITCODE -ne 0) { throw "Node download failed for $cpu" }
        if ((Get-LensSHA256 $download) -ne $expected[$cpu]) { throw "Invalid downloaded Node archive $name" }
        Move-Item -LiteralPath $download -Destination $tgz
    }
    if ((Get-LensSHA256 $tgz) -ne $expected[$cpu]) { throw "Cached archive checksum mismatch for $tgz" }
    Write-Output "Verified $name.tar.gz"
    & $tar -xzf $tgz -C $root "$name/bin/node" "$name/LICENSE"
    if ($LASTEXITCODE -ne 0) { throw "Could not extract $name" }
    $node = Join-Path $root "$name/bin/node"
    $nodeStream = [IO.File]::OpenRead($node)
    try {
        $header = New-Object byte[] 8
        if ($nodeStream.Read($header,0,8) -ne 8) { throw 'Truncated Mach-O' }
        $prefix = if ($cpu -eq 'x64') { 'CF-FA-ED-FE-07-00-00-01' } else { 'CF-FA-ED-FE-0C-00-00-01' }
        if ([BitConverter]::ToString($header) -ne $prefix) { throw "Unexpected architecture for $node" }
    } finally { $nodeStream.Dispose() }
    $binaryName = if ($cpu -eq 'x64') { 'node-x86_64' } else { 'node-arm64' }
    Copy-LensResource $node $binaryName
    $license = Join-Path $root "$name/LICENSE"
    if ($cpu -eq 'arm64') {
        Copy-LensResource $license 'Resources/engine/notices/node.txt'
    } elseif ((Get-LensSHA256 $license) -ne (Get-LensSHA256 "$payload/Resources/engine/notices/node.txt")) {
        Copy-LensResource $license 'Resources/engine/notices/node-x86_64.txt'
    }
}

# Deliberately omit the Windows runtime, personal settings, OCR files and caches.
foreach ($wordlist in 'phrases.tsv','game.tsv','ui.tsv','game-ui.tsv') {
    Copy-LensResource "$source/$wordlist" "Resources/$wordlist"
}
foreach ($item in $modelChecks.Keys) {
    if ((Get-LensSHA256 "$source/engine/$item") -ne $modelChecks[$item]) { throw "Model or worker mismatch for $item" }
    Copy-LensResource "$source/engine/$item" "Resources/engine/$item"
}
foreach ($item in 'package.json','local.cjs','worker/translator-worker.js','worker/bergamot-translator-worker.js','notices/bergamot.txt') {
    Copy-LensResource "$source/engine/$item" "Resources/engine/$item"
}
if (![IO.File]::ReadAllText("$payload/Resources/engine/worker/translator-worker.js").Contains('pathToFileURL')) {
    throw 'Worker must support escaped bundle paths.'
}
$registry = [IO.File]::ReadAllText("$source/engine/models.json") | ConvertFrom-Json
$pair = $registry.models.'en-ru'
if ($pair.files.model.sha256 -ne $modelChecks['model.bin']) { throw 'Registry model does not match' }
$notice = @(
    "Node.js $ver. Official source and binaries at https://nodejs.org/en/blog/release/$ver",
    'The complete Node.js and third-party licenses are in node.txt.',
    'Bergamot Translator 0.4.9 and Mozilla English to Russian model. MPL 2.0, see bergamot.txt.',
    'Source and build instructions at https://github.com/browsermt/bergamot-translator',
    'Distribution at https://registry.npmjs.org/@browsermt/bergamot-translator/-/bergamot-translator-0.4.9.tgz',
    'The modified worker source is included in ../worker/translator-worker.js (Node file URL support).',
    'Model source registry and training at https://github.com/mozilla/translations',
    "$($registry.baseUrl)/$($pair.files.model.path)",
    "$($registry.baseUrl)/$($pair.files.lexicalShortlist.path)",
    "$($registry.baseUrl)/$($pair.files.vocab.path)"
)
$noticeFile = 'Resources/engine/notices/sources.txt'
[IO.File]::WriteAllText("$payload/$noticeFile", ($notice -join "`n") + "`n", $utf8)
$manifest.Add($noticeFile)
$records = foreach ($file in $manifest) { "$(Get-LensSHA256 "$payload/$file")  $file" }
[IO.File]::WriteAllText("$payload/checksums.sha256", ($records -join "`n") + "`n", $utf8)
$manifest.Add('checksums.sha256')
# An explicit archive list prevents accidental transfer of unrelated files.
$files = @($manifest | ForEach-Object { "payload/$_" })
$archive = Join-Path $root 'payload.tar.gz'
& $tar -czf "$archive.partial" -C $root @files
if ($LASTEXITCODE -ne 0) { throw 'Could not archive engine' }
$packed = @(& $tar -tzf "$archive.partial")
if ($LASTEXITCODE -ne 0 -or $packed.Count -ne $files.Count -or (Compare-Object $files $packed)) { throw 'Archive content differs' }
Move-Item -LiteralPath "$archive.partial" -Destination $archive -Force
Write-Output "SHA256 $(Get-LensSHA256 $archive)  $archive"
