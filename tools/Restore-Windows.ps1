# Restore only binary dependencies. Tracked sources, dictionaries and settings are never overwritten.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$Archive)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$path = (Resolve-Path -LiteralPath $Archive).ProviderPath
$sha = 'e6245b460262a06a048b3b4ef59cda15de57678ddc5d605cf94fe2f57c6337a9'
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash -ne $sha) {
    throw 'Expected the original LocalLens-Windows-x64.zip from v1.1.0.'
}
$src = Join-Path $PSScriptRoot '..\src'
$files = [ordered]@{
    'engine/node.exe' = 'engine/node.exe'
    'engine/lexicalShortlist.bin' = 'engine/lexicalShortlist.bin'
    'engine/model.bin' = 'engine/model.bin'
    'engine/vocab.bin' = 'engine/vocab.bin'
    'engine/worker/bergamot-translator-worker.wasm' = 'engine/worker/bergamot-translator-worker.wasm'
    'tessdata/eng.traineddata' = 'tessdata/eng.traineddata'
    'LocalLensComposition.dll' = 'native/LocalLensComposition.dll'
}
$expected = @{}
foreach ($row in Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Windows-models.sha256')) {
    if ($row -notmatch '^([a-f0-9]{64})  ((?:tiny|refiner)/[a-zA-Z0-9_./-]+)$' -or $row.Contains('..')) { throw 'Invalid model file list' }
    $name = $Matches[2]
    $files[$name] = $name
    $expected[$name] = $Matches[1]
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($path)
try {
    foreach ($pair in $files.GetEnumerator()) {
        $entry = $zip.GetEntry('LocalLens/app/' + $pair.Key)
        if ($null -eq $entry) { throw "Missing $($pair.Key)" }
        $dest = Join-Path $src $pair.Value
        if ([IO.File]::Exists($dest)) {
            if ($expected.ContainsKey($pair.Key) -and (Get-FileHash -LiteralPath $dest).Hash -ne $expected[$pair.Key]) {
                throw "A different file already exists at $($pair.Value). Use a clean checkout."
            }
            Write-Output "Already present: $($pair.Value)"
            continue
        }
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest))
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$dest,$false)
        Write-Output "Restored $($pair.Value)"
    }
} finally { $zip.Dispose() }
