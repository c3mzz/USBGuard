param(
    [string]$OutPath = ""
)

$ErrorActionPreference = "Stop"

$cscPath = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $cscPath)) {
    Write-Error "Could not find C# compiler at $cscPath"
    exit 1
}

$rootDir = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([string]::IsNullOrWhiteSpace($OutPath)) {
    $outExe = Join-Path $rootDir "USBGuard.exe"
} else {
    if ([System.IO.Path]::IsPathRooted($OutPath)) {
        $outExe = $OutPath
    } else {
        $outExe = Join-Path (Get-Location).Path $OutPath
    }
    $outDir = Split-Path -Parent $outExe
    if (-not [string]::IsNullOrWhiteSpace($outDir) -and -not (Test-Path $outDir)) {
        New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    }
}

$srcFiles = @(Get-ChildItem -Path (Join-Path $rootDir "src") -Filter "*.cs" | Sort-Object Name | ForEach-Object { $_.FullName })

if (-not $srcFiles -or $srcFiles.Count -eq 0) {
    Write-Error "No .cs source files found in src\"
    exit 1
}

if (Test-Path $outExe) {
    $locked = $false
    $stream = $null
    try {
        $stream = [System.IO.File]::Open(
            $outExe,
            [System.IO.FileMode]::Open,
            [System.IO.FileAccess]::ReadWrite,
            [System.IO.FileShare]::None)
    } catch [System.IO.IOException] {
        $locked = $true
    } finally {
        if ($null -ne $stream) {
            $stream.Dispose()
        }
    }

    if ($locked) {
        Write-Host ""
        Write-Host ("ERROR: Cannot overwrite '{0}' because the file is locked by a running process." -f $outExe) -ForegroundColor Red
        Write-Host "If USBGuard is currently running in the system tray, right-click its tray icon and select 'Exit', then re-run build.ps1." -ForegroundColor Yellow
        Write-Host "Tip: To compile to a separate path without stopping USBGuard, pass -OutPath, e.g.:" -ForegroundColor Yellow
        Write-Host "  powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -OutPath .\USBGuard_test.exe" -ForegroundColor Cyan
        exit 1
    }
}

$cscArgs = @(
    "/nologo",
    "/target:winexe",
    "/optimize+",
    "/platform:anycpu",
    "/out:$outExe",
    "/reference:System.dll",
    "/reference:System.Core.dll",
    "/reference:System.Drawing.dll",
    "/reference:System.Windows.Forms.dll",
    "/reference:System.Runtime.Serialization.dll",
    "/reference:System.Xml.dll"
) + $srcFiles

Write-Host ("Compiling {0}..." -f $outExe)
$cscOutput = & $cscPath @cscArgs 2>&1
$exitCode = $LASTEXITCODE
if ($cscOutput) {
    $cscOutput | ForEach-Object { Write-Host $_ }
}
if ($exitCode -ne 0) {
    $joined = ($cscOutput | Out-String)
    if ($joined -match "CS0016") {
        Write-Host ""
        Write-Host ("ERROR: Output file '{0}' is locked. Exit the running USBGuard tray app first, or pass -OutPath <path>." -f $outExe) -ForegroundColor Yellow
    }
    Write-Error "Compilation failed with exit code $exitCode"
    exit $exitCode
}

$fileInfo = Get-Item $outExe
Write-Host ("Build succeeded: {0} ({1:N0} bytes)" -f $fileInfo.FullName, $fileInfo.Length)
exit 0
