# From src/native on Windows x64:
# pwsh -NoProfile -File .\build.ps1
# Requires MSVC x64 (C++17) and the Windows 10/11 desktop SDK.
# A portable MSVC installation can be selected with
# -ToolsRoot 'D:\path\VC\Tools\MSVC\14.xx.xxxxx'
# Alternatively use the official LLVM-MinGW UCRT x86_64 distribution.
# Tested zip https://github.com/mstorsjo/llvm-mingw/releases/download/20261215/llvm-mingw-20261215-ucrt-x86_64.zip
# SHA256 3a8a99a53ba23f48e8f9c41214e3170a97aeb1b0b7d9dd2eb4e2c514669a2797
# pwsh -NoProfile -File .\build.ps1 -LlvmMingwRoot D:\tools\llvm-mingw-20261215-ucrt-x86_64
# The DLL uses a statically linked C++ runtime and Windows system libraries only.
[CmdletBinding()]
param(
    [string]$LlvmMingwRoot,
    [string]$ToolsRoot = $env:VCToolsInstallDir,
    [string]$KitsRoot = "${env:ProgramFiles(x86)}\Windows Kits\10",
    [string]$SdkVersion = '',
    [string]$TemporaryDirectory = (Join-Path ([System.IO.Path]::GetTempPath()) 'LocalLensComposition')
)
$ErrorActionPreference = 'Stop'
$scratch = [System.IO.Directory]::CreateDirectory($TemporaryDirectory).FullName
if ($LlvmMingwRoot) {
    $bin = Join-Path $LlvmMingwRoot 'bin'
    $out = Join-Path $scratch 'LocalLensComposition.dll'
    $oldTemp = $env:TEMP
    $oldTmp = $env:TMP
    try {
        $env:TEMP = $env:TMP = $scratch
        & "$bin\clang++.exe" --target=x86_64-w64-mingw32 -std=c++17 -O2 -Wall -Wextra -static -shared -s -D_WIN32_WINNT=0x0A00 -DWINVER=0x0A00 "$PSScriptRoot\Composition.cpp" -o $out -ldcomp -ld3d11 -luser32
        if ($LASTEXITCODE -ne 0) { throw "clang++ failed with code $LASTEXITCODE" }
        $libs = & "$bin\llvm-objdump.exe" -p $out | Select-String 'DLL Name:'
        if ($LASTEXITCODE -ne 0 -or !$libs) { throw 'Could not verify the linked DLL.' }
        $libs
        if ($libs -match 'libc\+\+|libunwind|libwinpthread|libgcc') { throw 'Unexpected dynamic compiler runtime dependency.' }
        Copy-Item -LiteralPath $out -Destination "$PSScriptRoot\LocalLensComposition.dll" -Force
        Get-FileHash -LiteralPath "$PSScriptRoot\LocalLensComposition.dll"
    } finally {
        $env:TEMP = $oldTemp
        $env:TMP = $oldTmp
    }
    return
}
if (-not $ToolsRoot) {
    $locator = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path -LiteralPath $locator) {
        $install = & $locator -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if ($install) {
            $ToolsRoot = Get-ChildItem -LiteralPath (Join-Path $install 'VC\Tools\MSVC') -Directory |
                Sort-Object { [Version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty FullName
        }
    }
}
if (-not $ToolsRoot) { throw 'MSVC was not found. Install the C++ x64 tools or specify -ToolsRoot.' }
if (-not $SdkVersion) {
    $SdkVersion = Get-ChildItem -LiteralPath "$KitsRoot\Include" -Directory |
        Where-Object { Test-Path -LiteralPath "$KitsRoot\Lib\$($_.Name)\um\x64\dcomp.lib" } |
        Sort-Object { [Version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty Name
}
if (-not $SdkVersion) { throw 'The Windows desktop x64 SDK was not found.' }
$bin = "$ToolsRoot\bin\Hostx64\x64"
$headers = "$KitsRoot\Include\$SdkVersion"
$libraries = "$KitsRoot\Lib\$SdkVersion"
$arguments = @(
    '/nologo', '/std:c++17', '/EHsc', '/O2', '/MT', '/W4', '/utf-8', '/guard:cf', '/LD',
    '/D_WIN32_WINNT=0x0A00', '/DWINVER=0x0A00',
    "/I$ToolsRoot\include", "/I$headers\ucrt", "/I$headers\shared", "/I$headers\um", "/I$headers\winrt",
    "/Fo$scratch\Composition.obj", "/Fe$scratch\LocalLensComposition.dll",
    "$PSScriptRoot\Composition.cpp",
    '/link', '/MACHINE:X64', '/INCREMENTAL:NO', '/GUARD:CF', '/DYNAMICBASE', '/NXCOMPAT',
    "/IMPLIB:$scratch\LocalLensComposition.lib", "/LIBPATH:$ToolsRoot\lib\x64",
    "/LIBPATH:$libraries\um\x64", "/LIBPATH:$libraries\ucrt\x64",
    'user32.lib', 'kernel32.lib', 'dcomp.lib', 'd3d11.lib'
)
$oldPath = $env:PATH
$oldTemp = $env:TEMP
$oldTmp = $env:TMP
try {
    $env:PATH = "$bin;$oldPath"
    $env:TEMP = $env:TMP = $scratch
    & "$bin\cl.exe" @arguments
    if ($LASTEXITCODE -ne 0) { throw "cl.exe failed with code $LASTEXITCODE" }
    & "$bin\link.exe" /dump /dependents "$scratch\LocalLensComposition.dll"
    if ($LASTEXITCODE -ne 0) { throw 'Could not verify the linked DLL.' }
    Copy-Item -LiteralPath "$scratch\LocalLensComposition.dll" -Destination "$PSScriptRoot\LocalLensComposition.dll" -Force
    Get-FileHash -LiteralPath "$PSScriptRoot\LocalLensComposition.dll"
} finally {
    $env:PATH = $oldPath
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
}
