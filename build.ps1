param(
    [string]$AppDir = $(if ($env:POE2_APP_DIR) { $env:POE2_APP_DIR } else { Join-Path ([Environment]::GetFolderPath('Desktop')) '新建文件夹' })
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$ProjDir   = $PSScriptRoot
$SrcDir    = "$ProjDir\src"
$ResDir    = "$ProjDir\resources"
$OutDir    = "$ProjDir\out"
$OrigDir   = $AppDir
$OrigDll   = "$OrigDir\欣艺流放之路剧情工具.dll"
$Runtime   = "$OrigDir\runtime"
$NetCore   = "$Runtime\shared\Microsoft.NETCore.App\8.0.10"
$WinDesk   = "$Runtime\shared\Microsoft.WindowsDesktop.App\8.0.10"
$Csc       = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'

New-Item -ItemType Directory -Force -Path $ResDir, $OutDir | Out-Null

# Step 1: Extract exact verbatim .g.resources from original DLL once
$gResPath = "$ResDir\欣艺流放之路剧情工具.g.resources"
if (-not (Test-Path -LiteralPath $gResPath)) {
    Write-Output "Extracting verbatim .g.resources from original DLL..."
    $extCs = "$ProjDir\extract_res.cs"
    $extDll = "$ProjDir\extract_res.dll"
    $extRc = "$ProjDir\extract_res.runtimeconfig.json"
    @'
using System;
using System.IO;
using System.Reflection;

class Program {
    static int Main(string[] args) {
        var asm = Assembly.LoadFrom(args[0]);
        foreach (var name in asm.GetManifestResourceNames()) {
            Console.WriteLine("Resource: " + name);
            if (name.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase)) {
                using var s = asm.GetManifestResourceStream(name);
                using var fs = File.Create(args[1]);
                s!.CopyTo(fs);
                Console.WriteLine("Extracted " + fs.Length + " bytes to " + args[1]);
            }
        }
        return 0;
    }
}
'@ | Set-Content -LiteralPath $extCs -Encoding UTF8
    Copy-Item -LiteralPath "$OrigDir\欣艺流放之路剧情工具.runtimeconfig.json" -Destination $extRc -Force
    $coreRefs = Get-ChildItem -LiteralPath $NetCore -Filter '*.dll' | Where-Object { $_.Name -notmatch '^(api-ms|clr|coreclr|dbgshim|host|mscor|ucrt|vcruntime|System\.Private\.CoreLib)' -and $_.Name -notlike '*Native*' }
    $refArgs = @("/r:$NetCore\System.Private.CoreLib.dll", "/r:$NetCore\System.Runtime.dll", "/r:$NetCore\System.Console.dll", "/r:$NetCore\System.IO.FileSystem.dll", "/r:$NetCore\System.Runtime.Loader.dll")
    & $Csc /nologo /nostdlib /target:exe /langversion:12 /out:$extDll $refArgs $extCs
    if ($LASTEXITCODE -ne 0) { throw "extract_res compile failed" }
    & "$Runtime\dotnet.exe" $extDll $OrigDll $gResPath
    if ($LASTEXITCODE -ne 0) { throw "extract_res run failed" }
}

# Step 2: Build response file for csc.exe
$rsp = "$ProjDir\build.rsp"
$lines = New-Object System.Collections.Generic.List[string]
$lines.Add('/nologo')
$lines.Add('/nostdlib')
$lines.Add('/target:winexe')
$lines.Add('/langversion:12')
$lines.Add('/nullable:enable')
$lines.Add('/optimize+')
$lines.Add('/unsafe+')
$lines.Add('/utf8output')
$lines.Add("/out:`"$OutDir\欣艺流放之路剧情工具.dll`"")
$lines.Add("/resource:`"$gResPath`",欣艺流放之路剧情工具.g.resources")

# Add .NET 8 WindowsDesktop FIRST (so real WindowsBase.dll wins over Core facade), then Core managed assemblies
$seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
foreach ($folder in @($WinDesk, $NetCore)) {
    foreach ($f in Get-ChildItem -LiteralPath $folder -Filter '*.dll') {
        $n = $f.Name
        if ($n -match '^(api-ms-|clr|coreclr|dbgshim|host|mscor|msquic|ucrt|vcruntime|D3DCompiler|PenImc|PresentationNative|wpfgfx|System\.IO\.Compression\.Native|Microsoft\.DiaSymReader)') { continue }
        if ($n -like '*Native*.dll') { continue }
        if ($seen.Add($n)) {
            $lines.Add("/r:`"$($f.FullName)`"")
        }
    }
}

# Add all source files
foreach ($cs in Get-ChildItem -LiteralPath $SrcDir -Recurse -Filter '*.cs') {
    $lines.Add("`"$($cs.FullName)`"")
}

[System.IO.File]::WriteAllLines($rsp, $lines, [System.Text.UTF8Encoding]::new($false))

Write-Output "Compiling 欣艺流放之路剧情工具.dll ..."
& $Csc "@$rsp"
if ($LASTEXITCODE -ne 0) { throw "Compilation failed with exit code $LASTEXITCODE" }
Write-Output "Build succeeded! Output: $OutDir\欣艺流放之路剧情工具.dll ($((Get-Item -LiteralPath "$OutDir\欣艺流放之路剧情工具.dll").Length) bytes)"
