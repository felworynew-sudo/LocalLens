# Called by Build-Windows.ps1 -Verify. All writes stay in its private directory.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)] [string] $Archive,
    [Parameter(Mandatory=$true)] [string] $Work
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$Work=(Resolve-Path -LiteralPath $Work).ProviderPath
if([IO.Path]::GetFileName($Work) -notmatch '^build-[0-9a-f]{32}$'){throw 'Not a generated test directory'}
$fixtureSource=Join-Path $Work 'SetupFixture.exe'
if(!(Test-Path -LiteralPath $fixtureSource -PathType Leaf)){throw 'Build the fixture installer first'}
$unicode=([char]0x041C).ToString()+[char]0x0438+[char]0x0440
$unpack=Join-Path $Work "ZIP $unicode #1 & (100%)"
$profileRoot=Join-Path $Work "Test $unicode #2 & (100%)"
$portable=Join-Path $unpack 'LocalLens'
$install=Join-Path $profileRoot 'Programs\LocalLens'
function Check-Release([bool] $Value,[string] $Description){
    if(!$Value){throw "FAILED $Description"}
    "OK $Description"
}
function Get-ReleaseFileHash([string] $File) {
    (Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash
}
function Start-ReleaseTest([string] $File,[string] $Arguments,[string] $InputLine = '',[int] $ExpectedExit=0){
    $start=New-Object Diagnostics.ProcessStartInfo
    $start.FileName=$File
    $start.WorkingDirectory=[IO.Path]::GetDirectoryName($File)
    $start.Arguments=$Arguments
    $start.UseShellExecute=$false
    $start.CreateNoWindow=$true
    $start.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
    $start.RedirectStandardOutput=$true
    $start.RedirectStandardError=$true
    $start.RedirectStandardInput=$true
    $start.StandardOutputEncoding=[Text.Encoding]::UTF8
    $start.StandardErrorEncoding=[Text.Encoding]::UTF8
    foreach($key in @($start.EnvironmentVariables.Keys)){
        if($key -match '^(LOCAL_?LENS|NODE_|DOTNET_STARTUP_HOOKS)'){$start.EnvironmentVariables.Remove($key)}
    }
    $start.EnvironmentVariables['LOCAL_LENS_FIXTURE']=$profileRoot
    $start.EnvironmentVariables['LOCAL_LENS_NO_CACHE']='1'
    $start.EnvironmentVariables['USERPROFILE']=$profileRoot
    $start.EnvironmentVariables['LOCALAPPDATA']=$profileRoot
    $start.EnvironmentVariables['APPDATA']=$profileRoot
    $start.EnvironmentVariables['TEMP']=$Work
    $start.EnvironmentVariables['TMP']=$Work
    $p=[Diagnostics.Process]::Start($start)
    try {
        $stdout=$p.StandardOutput.ReadToEndAsync()
        $stderr=$p.StandardError.ReadToEndAsync()
        if($InputLine){$p.StandardInput.WriteLine($InputLine)}
        $p.StandardInput.Close()
        $timeout=if([IO.Path]::GetFileName($File) -eq 'SetupFixture.exe'){600000}else{240000}
        if(!$p.WaitForExit($timeout)){
            if(!$p.HasExited){$p.Kill()}
            throw "Timed out $([IO.Path]::GetFileName($File))"
        }
        $p.WaitForExit()
        if($p.ExitCode -ne $ExpectedExit){
            $details=$stderr.Result.Substring(0,[Math]::Min(500,$stderr.Result.Length))
            throw "Unexpected exit code $($p.ExitCode) from $([IO.Path]::GetFileName($File)): $details"
        }
        $stdout.Result.Trim()
    } finally { $p.Dispose() }
}

'Extracting a separate copy for offline smoke tests...'
[IO.Compression.ZipFile]::ExtractToDirectory($Archive,$unpack)
$null=[IO.Directory]::CreateDirectory($profileRoot)
$reports=Get-Content -LiteralPath "$Work/payload.txt" -Encoding UTF8
Check-Release ((Test-Path -LiteralPath "$portable/app/LocalLens.exe") -and (Test-Path -LiteralPath "$portable/LocalLensSetup.exe")) 'portable app and installer in ZIP'
$excluded=@(Get-ChildItem -LiteralPath $portable -Recurse -File -Force|Where-Object {
    $_.Name -match '(?i)\.(?:pdb|log|config|pem|key|ini|ttf|jsonl)$|^(?:custom|model-cache|language|quick|settings|credentials|preferences)\.' -or
    $_.FullName.Substring($portable.Length) -match '(?i)[\\/](?:x86|work|obj|bin|\.git|cache|profile|packs)[\\/]'
})
Check-Release (@($excluded).Count -eq 0) 'no debug files, user config, personal cache or font without redistribution notice'

# The private fixture and release installer are built from the same source
# and manifest. Only the fixture has the directory override and unattended UI.
$fixture=Join-Path $portable 'SetupFixture.exe'
Copy-Item -LiteralPath $fixtureSource -Destination $fixture
$data=Join-Path $profileRoot 'LocalLens'
$null=[IO.Directory]::CreateDirectory($data)
[IO.File]::WriteAllText("$data/custom.tsv",'preserve')
$readme=Join-Path $portable 'README.txt'
$backup=[IO.File]::ReadAllBytes($readme)
try {
    [IO.File]::AppendAllText($readme,'invalid')
    $null=Start-ReleaseTest $fixture '' -ExpectedExit 4
    Check-Release (!(Test-Path -LiteralPath "$install/app/LocalLens.exe")) 'tampered payload rejected before install'
} finally {[IO.File]::WriteAllBytes($readme,$backup)}
$null=Start-ReleaseTest $fixture ''
Check-Release (Test-Path -LiteralPath "$install/app/LocalLens.exe") 'per-user installation'
$null=Start-ReleaseTest $fixture ''
Check-Release (Test-Path -LiteralPath "$install/app/LocalLens.exe") 'repeat installation'
$missing=0
foreach($line in $reports){
    $parts=$line.Split([char]9)
    $path=[IO.Path]::Combine($install,$parts[1])
    if(![IO.File]::Exists($path) -or (Get-ReleaseFileHash $path) -ne $parts[0]){$missing++}
}
Check-Release ($missing -eq 0) "all $(@($reports).Count) installed files match embedded manifest"
$links=@(Get-ChildItem -LiteralPath $profileRoot -Recurse -Filter '*.lnk' -File)
Check-Release ($links.Count -gt 0) 'Start menu shortcut created in fixture'

# The application itself and its UI checks are deliberately not run here.
$answer=Start-ReleaseTest "$install/app/engine/node.exe" 'local.cjs' '["The quiet forest is behind the old village."]'
Check-Release ($answer -match '[\u0400-\u04ff]') 'local English-Russian model in path containing Cyrillic, spaces, #, &, parentheses and %'

$answer=Start-ReleaseTest "$install/app/refiner/runtime/python.exe" '-I -B -u ../worker.py' '["The quiet forest is behind the old village."]'
Check-Release ($answer -match '[\u0400-\u04ff]') 'offline OPUS-MT refinement in installed copy'
Check-Release ((Test-Path -LiteralPath "$install/app/tiny/english.onnx") -and (Test-Path -LiteralPath "$install/app/tiny/characters.txt")) 'small label OCR model and alphabet present'

[IO.File]::WriteAllText("$install/foreign.txt",'unrelated')
$null=Start-ReleaseTest $fixture '--remove'
Check-Release (!(Test-Path -LiteralPath "$install/app/LocalLens.exe")) 'uninstall removes product files'
Check-Release ([IO.File]::ReadAllText("$data/custom.tsv") -eq 'preserve' -and [IO.File]::ReadAllText("$install/foreign.txt") -eq 'unrelated') 'uninstall preserves user data and unrelated files'
Check-Release (@(Get-ChildItem -LiteralPath $profileRoot -Recurse -Filter '*.lnk' -File).Count -eq 0) 'uninstall removes owned shortcut'
