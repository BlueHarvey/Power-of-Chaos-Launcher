[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [string]$VisualStudioDirectory,
    [string]$WindowsSdkDirectory = (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10'),
    [string]$ToolsetVersion = '14.41.34120',
    [string]$WindowsSdkVersion = '10.0.22621.0'
)
# Builds and runs only the authored synthetic C fixture. It never loads a game or provider DLL.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:OS -ne 'Windows_NT') { throw 'The native bitmap fixture requires Windows.' }
$bitmapOutput = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $bitmapOutput) { throw 'OutputDirectory must be a fresh directory.' }
$bitmapAncestor = Split-Path $bitmapOutput -Parent
while ($bitmapAncestor) {
    if ((Test-Path -LiteralPath $bitmapAncestor) -and ((Get-Item -LiteralPath $bitmapAncestor).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'OutputDirectory cannot traverse a directory link.' }
    $bitmapNext = Split-Path $bitmapAncestor -Parent
    if ($bitmapNext -eq $bitmapAncestor) { break }
    $bitmapAncestor = $bitmapNext
}
$bitmapRepo = (& git -C $PSScriptRoot rev-parse --show-toplevel 2>$null)
if ($LASTEXITCODE -ne 0) { throw 'Run this tool from a source checkout with Git available.' }
$bitmapRepo = [IO.Path]::GetFullPath([string]$bitmapRepo)
if ($bitmapOutput.Equals($bitmapRepo, [StringComparison]::OrdinalIgnoreCase)) { throw 'OutputDirectory cannot be the repository root.' }
if ($bitmapOutput.StartsWith($bitmapRepo.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    & git -C $PSScriptRoot check-ignore -- (Join-Path $bitmapOutput 'bitmap-output-check') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Build output inside the repository must be gitignored.' }
}
if ([string]::IsNullOrWhiteSpace($VisualStudioDirectory)) {
    $bitmapVswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $bitmapVswhere -PathType Leaf)) { throw 'Supply VisualStudioDirectory or install Visual Studio C++ build tools.' }
    $VisualStudioDirectory = (& $bitmapVswhere -latest -version '[17.0,18.0)' -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($VisualStudioDirectory)) { throw 'Visual Studio 2022 x86 C++ tools were not found.' }
}
$bitmapVc = Join-Path $VisualStudioDirectory ('VC\Tools\MSVC\' + $ToolsetVersion)
$bitmapBin = Join-Path $bitmapVc 'bin\Hostx64\x86'
$bitmapCompiler = Join-Path $bitmapBin 'cl.exe'
$bitmapLinker = Join-Path $bitmapBin 'link.exe'
$bitmapSdkInclude = Join-Path $WindowsSdkDirectory ('Include\' + $WindowsSdkVersion)
$bitmapSdkLib = Join-Path $WindowsSdkDirectory ('Lib\' + $WindowsSdkVersion)
$bitmapSource = Join-Path $PSScriptRoot 'card_bitmap_test.c'
$bitmapProduction = Join-Path $PSScriptRoot '..\src\pochd_cards.c'
$bitmapHeader = Join-Path $PSScriptRoot '..\src\pochd.h'
$bitmapRequired = @($bitmapCompiler, $bitmapLinker, (Join-Path $bitmapBin 'c1.dll'), (Join-Path $bitmapSdkInclude 'um\windows.h'), $bitmapSource, $bitmapProduction, $bitmapHeader)
foreach ($bitmapRequiredPath in $bitmapRequired) { if (-not (Test-Path -LiteralPath $bitmapRequiredPath -PathType Leaf)) { throw ('Required build input missing: ' + $bitmapRequiredPath) } }
New-Item -ItemType Directory -Path $bitmapOutput | Out-Null
$bitmapLog = Join-Path $bitmapOutput 'test.log'

function Invoke-BitmapTool([string]$FilePath, [string[]]$ToolArguments) {
    foreach ($bitmapArgument in $ToolArguments) { if ($bitmapArgument.IndexOfAny([char[]]@('"', "`r", "`n")) -ge 0) { throw 'Unsupported quote or newline in a tool argument.' } }
    $bitmapInfo = [Diagnostics.ProcessStartInfo]::new()
    $bitmapInfo.FileName = $FilePath
    $bitmapInfo.Arguments = (($ToolArguments | ForEach-Object { '"' + $_ + '"' }) -join ' ')
    $bitmapInfo.WorkingDirectory = $bitmapOutput
    $bitmapInfo.UseShellExecute = $false
    $bitmapInfo.CreateNoWindow = $true
    $bitmapInfo.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $bitmapInfo.RedirectStandardOutput = $true
    $bitmapInfo.RedirectStandardError = $true
    foreach ($bitmapKey in @('CL', '_CL_', 'LINK', '_LINK_', 'INCLUDE', 'LIB', 'LIBPATH')) { $bitmapInfo.EnvironmentVariables.Remove($bitmapKey) }
    $bitmapInfo.EnvironmentVariables['PATH'] = $bitmapBin + ';' + $bitmapInfo.EnvironmentVariables['PATH']
    $bitmapProcess = [Diagnostics.Process]::Start($bitmapInfo)
    $bitmapStdout = $bitmapProcess.StandardOutput.ReadToEndAsync()
    $bitmapStderr = $bitmapProcess.StandardError.ReadToEndAsync()
    if (-not $bitmapProcess.WaitForExit(60000)) { $bitmapProcess.Kill(); throw 'Synthetic bitmap tool timed out.' }
    [IO.File]::AppendAllText($bitmapLog, $FilePath + ' ' + $bitmapInfo.Arguments + [Environment]::NewLine + $bitmapStdout.Result + $bitmapStderr.Result)
    if ($bitmapProcess.ExitCode -ne 0) { throw ('Bitmap tool failed with exit ' + $bitmapProcess.ExitCode + '; inspect ' + $bitmapLog) }
}
$bitmapObject = Join-Path $bitmapOutput 'card_bitmap_test.obj'
$bitmapExe = Join-Path $bitmapOutput 'card_bitmap_test.exe'
$bitmapIncludes = @(('/I' + (Join-Path $bitmapVc 'include')), ('/I' + (Join-Path $bitmapSdkInclude 'ucrt')), ('/I' + (Join-Path $bitmapSdkInclude 'shared')), ('/I' + (Join-Path $bitmapSdkInclude 'um')))
Invoke-BitmapTool $bitmapCompiler (@('/nologo', '/c', '/TC', '/std:c11', '/W4', '/WX', '/O2', '/MT', '/Brepro', '/D_CRT_SECURE_NO_WARNINGS', ('/Fo' + $bitmapObject)) + $bitmapIncludes + @($bitmapSource))
Invoke-BitmapTool $bitmapLinker @('/nologo', '/MACHINE:X86', '/SUBSYSTEM:CONSOLE', '/INCREMENTAL:NO', '/OPT:REF', '/OPT:ICF', '/DYNAMICBASE', '/NXCOMPAT', '/Brepro', ('/LIBPATH:' + (Join-Path $bitmapVc 'lib\x86')), ('/LIBPATH:' + (Join-Path $bitmapSdkLib 'um\x86')), ('/LIBPATH:' + (Join-Path $bitmapSdkLib 'ucrt\x86')), ('/OUT:' + $bitmapExe), $bitmapObject, 'kernel32.lib')
Invoke-BitmapTool $bitmapExe @()
$bitmapFiles = @($bitmapSource, $bitmapProduction, $bitmapHeader, $PSCommandPath, $bitmapExe, $bitmapCompiler, $bitmapLinker, (Join-Path $bitmapBin 'c1.dll'), (Join-Path $bitmapSdkInclude 'um\windows.h'))
$bitmapManifest = foreach ($bitmapFile in $bitmapFiles) { $bitmapItem = Get-Item -LiteralPath $bitmapFile; [ordered]@{name=$bitmapItem.Name; path=$bitmapItem.FullName; length=$bitmapItem.Length; sha256=(Get-FileHash -LiteralPath $bitmapItem.FullName -Algorithm SHA256).Hash.ToLowerInvariant()} }
[ordered]@{kind='SyntheticCardBitmapRegression'; architecture='x86'; toolset=$ToolsetVersion; sdk=$WindowsSdkVersion; result='PASS'; files=@($bitmapManifest)} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $bitmapOutput 'test-receipt.json') -Encoding UTF8
Get-Content -LiteralPath $bitmapLog | Select-Object -Last 1
"Receipt: $(Join-Path $bitmapOutput 'test-receipt.json')"
