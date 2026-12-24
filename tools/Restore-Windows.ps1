# Restore only binary dependencies. Tracked sources, dictionaries and settings are never overwritten.
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$Archive)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$path = (Resolve-Path -LiteralPath $Archive).ProviderPath
$sha = '423dfd9431c946befdbe1f871db1f35971ea10320b4f2b4e090e01daa92cbd1a'
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash -ne $sha) {
    throw 'Expected the original LocalLens-Windows-x64.zip from v1.0.0.'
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
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($path)
try {
    foreach ($pair in $files.GetEnumerator()) {
        $entry = $zip.GetEntry('LocalLens/app/' + $pair.Key)
        if ($null -eq $entry) { throw "Missing $($pair.Key)" }
        $dest = Join-Path $src $pair.Value
        if ([IO.File]::Exists($dest)) {
            Write-Output "Already present: $($pair.Value)"
            continue
        }
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest))
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$dest,$false)
        Write-Output "Restored $($pair.Value)"
    }
} finally { $zip.Dispose() }
