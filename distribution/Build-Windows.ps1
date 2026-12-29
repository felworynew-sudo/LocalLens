# Windows x64, Windows PowerShell 5.1 or later. No downloads or global changes.
# Usage: .\Build-Windows.ps1 -ScratchRoot D:\Temp\LocalLensBuild -Verify
[CmdletBinding()]
param(
    [string] $App = (Join-Path $PSScriptRoot '..\app'),
    [string] $ApplicationDll = '',
    [string] $Destination = $PSScriptRoot,
    [string] $ScratchRoot = (Join-Path ([IO.Path]::GetTempPath()) 'LocalLensBuild'),
    [switch] $Verify
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$App = (Resolve-Path -LiteralPath $App).ProviderPath
$Destination = [IO.Directory]::CreateDirectory($Destination).FullName
$ScratchRoot = [IO.Directory]::CreateDirectory($ScratchRoot).FullName
$archiveName = 'LocalLens-Windows-x64.zip'
$zipFile = Join-Path $Destination $archiveName
$stage = Join-Path $Destination ('.LocalLens-'+[guid]::NewGuid().ToString('N')+'.zip')
$work = [IO.Directory]::CreateDirectory((Join-Path $ScratchRoot ('build-'+[guid]::NewGuid().ToString('N')))).FullName
$compiler=Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Get-PackageHash([string] $Path) {
    $stream=[IO.File]::OpenRead($Path)
    try { [BitConverter]::ToString($hashProvider.ComputeHash($stream)).Replace('-','').ToLowerInvariant() }
    finally { $stream.Dispose() }
}
function Write-PackageEntry([string] $Name,[string] $Path) {
    # Hash the same bytes that reach the compressor, including when a
    # publisher is working on a newer app build in another directory.
    $entry=$zip.CreateEntry("LocalLens/$Name",[IO.Compression.CompressionLevel]::Fastest)
    $entry.LastWriteTime=[DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
    $sha=[Security.Cryptography.SHA256CryptoServiceProvider]::new()
    try {
        $source=[IO.File]::OpenRead($Path)
        try {
            $target=$entry.Open()
            try {
                $sink=[Security.Cryptography.CryptoStream]::new($target,$sha,[Security.Cryptography.CryptoStreamMode]::Write)
                try {
                    $source.CopyTo($sink)
                    $sink.FlushFinalBlock()
                    [BitConverter]::ToString($sha.Hash).Replace('-','').ToLowerInvariant()
                } finally { $sink.Dispose() }
            } finally { $target.Dispose() }
        } finally { $source.Dispose() }
    } finally { $sha.Dispose() }
}
function Assert-PublicFile([string] $Path) {
    # First-party files should contain neither developer-specific CodeView
    # debug paths nor build-machine profile names. This is a supplementary
    # check. The explicit payload list below is the primary boundary.
    $bytes=[IO.File]::ReadAllBytes($Path)
    foreach($encoding in @([Text.Encoding]::UTF8,[Text.Encoding]::Unicode)){
        $text=$encoding.GetString($bytes).Replace([string][char]0,'')
        if($text -match '(?i)[a-z]:[\\/](users|documents and settings)[\\/]' -or
            $text -match '(?im)\b(?:sk-[a-zA-Z0-9_-]{20,}|Bearer [a-z0-9_.-]{18,})' -or
            $text -match '(?im)^\s*(api_?key|access_token|password)\s*[:=]\s*[^ \r\n]{8,}'){
            throw "Check privacy and publish with PathMap before packaging: $([IO.Path]::GetFileName($Path))"
        }
    }
}
function Add-Payload([string] $Relative,[string] $Source) {
    if ($Relative -notmatch '^[A-Za-z0-9_-][A-Za-z0-9_.-]*(/[A-Za-z0-9_-][A-Za-z0-9_.-]*)*$') {throw "Invalid entry name $Relative"}
    if ($payload.ContainsKey($Relative)) {throw "Duplicate entry $Relative"}
    $file=[IO.FileInfo]::new($Source)
    if (!$file.Exists -or $file.Length -le 0 -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)){
        throw "Expected a normal file: $Relative"
    }
    $payload.Add($Relative,$file.FullName)
}
function New-Setup([string] $Output,[bool] $Fixture) {
    $flags=@('/nologo','/target:winexe','/platform:x64','/optimize+','/debug-','/codepage:65001',
        '/r:System.dll','/r:System.Core.dll','/r:System.Windows.Forms.dll','/r:System.Drawing.dll','/r:System.Security.dll',
        "/resource:$work\payload.txt,payload.txt","/out:$Output")
    if($Fixture){ $flags+='/define:FIXTURE' }
    & $compiler @flags (Join-Path $PSScriptRoot 'Setup.cs')
    if($LASTEXITCODE -ne 0){throw "Setup compilation failed ($LASTEXITCODE)"}
}
function Remove-OwnedBuild([string] $Path) {
    $full=[IO.Path]::GetFullPath($Path)
    if([IO.Path]::GetDirectoryName($full) -ne $ScratchRoot -or [IO.Path]::GetFileName($full) -notmatch '^build-[0-9a-f]{32}$'){
        throw 'Scratch path validation failed'
    }
    $queue=New-Object 'System.Collections.Generic.Queue[string]'
    $queue.Enqueue($full)
    while($queue.Count -gt 0){
        $dir=$queue.Dequeue()
        if([IO.File]::GetAttributes($dir) -band [IO.FileAttributes]::ReparsePoint){throw 'Refusing to remove a redirected folder'}
        foreach($child in [IO.Directory]::EnumerateDirectories($dir)){$queue.Enqueue($child)}
    }
    Remove-Item -LiteralPath $full -Recurse -Force
}

$hashProvider=[Security.Cryptography.SHA256CryptoServiceProvider]::new()
try {
    'Checking the Windows dependency set and license notices...'
    $payload=New-Object 'System.Collections.Generic.SortedDictionary[string,string]' ([StringComparer]::OrdinalIgnoreCase)
    $hashes=@{}
    # Pin the project dependency set so that a modified deps.json cannot
    # quietly add a private or unrelated binary to an archive.
    $depsFile=Join-Path $App 'LocalLens.deps.json'
    if((Get-PackageHash $depsFile) -ne '3ea266266ef4243b4bc71df0f1c30e3240df5d659bfe7c085ee466e2adc11a53' -or
       (Get-PackageHash (Join-Path $App 'LocalLens.runtimeconfig.json')) -ne '7f79c7361ad5e6f628e9e91b1c1b7a135dacd0aebb63e53dbf48d9344081e63e'){
        throw 'Dependencies or runtime options changed. Review the dependency list and license notices before updating hashes.'
    }
    $deps=Get-Content -LiteralPath $depsFile -Raw -Encoding UTF8|ConvertFrom-Json
    foreach($pkg in $deps.targets.'.NETCoreApp,Version=v9.0/win-x64'.PSObject.Properties){
        foreach($section in 'runtime','native'){
            $member=$pkg.Value.PSObject.Properties[$section]
            if($null -eq $member){continue}
            foreach($asset in $member.Value.PSObject.Properties){
                $name=[IO.Path]::GetFileName($asset.Name)
                if($name -eq 'createdump.exe'){continue}
                if($name -notmatch '^[a-zA-Z0-9_.-]+\.dll$'){throw "Unexpected dependency $name"}
                $inputFile=[IO.Path]::Combine($App,$name)
                if($name -eq 'LocalLens.dll' -and $ApplicationDll){
                    if([IO.Path]::GetFileName($ApplicationDll) -ne $name){throw 'Expected a published LocalLens.dll'}
                    $inputFile=$ApplicationDll
                }
                Add-Payload "app/$name" $inputFile
            }
        }
    }
    $resources=@('Microsoft.VisualBasic.Forms','PresentationCore','PresentationFramework','PresentationUI',
        'ReachFramework','System.Windows.Controls.Ribbon','System.Windows.Forms.Design','System.Windows.Forms.Primitives',
        'System.Windows.Forms','System.Windows.Input.Manipulations','System.Xaml','UIAutomationClient',
        'UIAutomationClientSideProviders','UIAutomationProvider','UIAutomationTypes','WindowsBase')
    foreach($lang in 'cs','de','es','fr','it','ja','ko','pl','pt-BR','ru','tr','zh-Hans','zh-Hant'){
        foreach($lib in $resources){
            $name="$lang/$lib.resources.dll"
            Add-Payload "app/$name" ([IO.Path]::Combine($App,$name))
        }
    }
    # No directory globbing. In particular no PDB, Vetor.ttf, user glossary,
    # cache, credentials, downloaded language packs, runtime logs or x86 OCR.
    $files=@('LocalLens.exe','LocalLensComposition.dll','LocalLens.deps.json','LocalLens.runtimeconfig.json',
        'phrases.tsv','game.tsv','game-ui.tsv','ui.tsv','x64/leptonica-1.82.0.dll','x64/tesseract50.dll','tessdata/eng.traineddata',
        'engine/node.exe','engine/local.cjs','engine/lexicalShortlist.bin','engine/model.bin','engine/vocab.bin',
        'engine/models.json','engine/package.json','engine/worker/translator-worker.js',
        'engine/worker/bergamot-translator-worker.js','engine/worker/bergamot-translator-worker.wasm',
        'tiny/characters.txt','tiny/LICENSE.txt','tiny/README.txt','refiner/worker.py','refiner/README-RU.txt',
        'engine/notices/bergamot.txt','engine/notices/node.txt','engine/notices/leptonica.txt','engine/notices/tesseract.txt')
    foreach($name in $files){Add-Payload "app/$name" ([IO.Path]::Combine($App,$name))}
    # Explicit, pinned model and runtime payload, shared with the source restore tool.
    $modelFiles = @{}
    foreach($row in Get-Content -LiteralPath (Join-Path $PSScriptRoot '../tools/Windows-models.sha256')){
        if($row -notmatch '^([a-f0-9]{64})  ((?:tiny|refiner)/[a-zA-Z0-9_./-]+)$' -or $row.Contains('..')){throw 'Invalid model file list'}
        $name = $Matches[2]
        $modelFiles["app/$name"]=$Matches[1]
        Add-Payload "app/$name" (Join-Path $App $name)
    }
    foreach($name in 'README.txt','THIRD-PARTY-NOTICES.txt','notices/dotnet.txt','notices/dotnet-desktop.txt',
        'notices/CTranslate2-LICENSE.txt','notices/SentencePiece-LICENSE.txt','notices/SentencePiece-darts_clone.txt','notices/Refiner-NOTICES.txt',
        'notices/dotnet-runtime-third-party.txt','notices/dotnet-reflection-third-party.txt','notices/dotnet-third-party.txt'){
        Add-Payload $name (Join-Path $PSScriptRoot $name)
    }
    foreach($name in 'LocalLens.exe','LocalLens.dll','LocalLensComposition.dll','phrases.tsv','game.tsv','game-ui.tsv','ui.tsv',
        'engine/local.cjs','engine/worker/translator-worker.js','engine/models.json','engine/package.json','refiner/worker.py'){
        Assert-PublicFile $payload["app/$name"]
    }
    if(-not [IO.File]::ReadAllText((Join-Path $App 'engine/worker/translator-worker.js')).Contains('pathToFileURL(__filename)')){
        throw 'Use the worker with support for special characters in folder names.'
    }

    "Packing and computing the manifest for $($payload.Count) files..."
    $zip=[IO.Compression.ZipFile]::Open($stage,[IO.Compression.ZipArchiveMode]::Create)
    try {
        $manifest=foreach($pair in $payload.GetEnumerator()){
            $sum=Write-PackageEntry $pair.Key $pair.Value
            if($modelFiles.ContainsKey($pair.Key) -and $modelFiles[$pair.Key] -ne $sum){ throw "Model dependency changed $($pair.Key)" }
            $hashes[$pair.Key]=$sum
            "$sum`t$($pair.Key)"
        }
        [IO.File]::WriteAllLines("$work\payload.txt",[string[]]$manifest,[Text.UTF8Encoding]::new($false))
        'Compiling the installer with the verified file list...'
        New-Setup "$work\LocalLensSetup.exe" $false
        Assert-PublicFile "$work\LocalLensSetup.exe"
        Add-Payload 'LocalLensSetup.exe' "$work\LocalLensSetup.exe"
        $hashes['LocalLensSetup.exe']=Write-PackageEntry 'LocalLensSetup.exe' "$work\LocalLensSetup.exe"
    } finally { $zip.Dispose() }
    'Checking ZIP entries against the embedded manifest...'
    $zip=[IO.Compression.ZipFile]::OpenRead($stage)
    try {
        if($zip.Entries.Count -ne $payload.Count){throw 'Incorrect archive entry count'}
        $sha=[Security.Cryptography.SHA256CryptoServiceProvider]::new()
        try {
            foreach($entry in $zip.Entries){
                $name=$entry.FullName.Substring('LocalLens/'.Length)
                if(-not $entry.FullName.StartsWith('LocalLens/') -or !$payload.ContainsKey($name)){
                    throw "Archive contains an unknown path: $name"
                }
                $stream=$entry.Open()
                try{$actual=[BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','')}
                finally{$stream.Dispose()}
                if($actual -ne $hashes[$name]){throw "Archive mismatch $name"}
            }
        } finally { $sha.Dispose() }
    } finally { $zip.Dispose() }
    if($Verify){
        New-Setup "$work\SetupFixture.exe" $true
        & (Join-Path $PSScriptRoot 'Test-Windows.ps1') -Archive $stage -Work $work
    }
    $zipSum=Get-PackageHash $stage
    if([IO.File]::Exists($zipFile)){
        $previous=Join-Path $Destination ('.LocalLens-replaced-'+[guid]::NewGuid().ToString('N')+'.zip')
        [IO.File]::Replace($stage,$zipFile,$previous)
        if((Get-PackageHash $zipFile) -ne $zipSum){throw "Check replaced archive. Backup retained at $previous"}
        Remove-Item -LiteralPath $previous -Force
    }
    else{[IO.File]::Move($stage,$zipFile)}
    [IO.File]::WriteAllText("$zipFile.sha256","$zipSum  $archiveName`r`n",[Text.Encoding]::ASCII)
    "Verified $($payload.Count) archive entries. LocalLens.dll $($hashes['app/LocalLens.dll'])"
    "Archive $zipFile ($((Get-Item -LiteralPath $zipFile).Length) bytes). SHA256 $zipSum"
}
finally{
    $hashProvider.Dispose()
    if(Test-Path -LiteralPath $stage){Remove-Item -LiteralPath $stage -Force}
    Remove-OwnedBuild $work
}
