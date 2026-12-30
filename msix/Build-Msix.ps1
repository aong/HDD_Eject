<#
.SYNOPSIS
  Builds a self-contained Microsoft Store MSIX package for SafeEject.
.EXAMPLE
  .\msix\Build-Msix.ps1 -PackageName "12345YourName.SafeEject" -Publisher "CN=XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX" -PublisherDisplayName "Your Name"
#>
param(
    [string]$PackageName = "SafeEject.ExternalHDDEject",
    [string]$Publisher = "CN=SafeEjectDeveloper",
    [string]$PublisherDisplayName = "Aong Ch",
    [string]$Version = "2.0.0.0"
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$staging = Join-Path $PSScriptRoot 'staging'
$assetsOut = Join-Path $staging 'Assets'
$outputDir = Join-Path $PSScriptRoot 'output'
$srcIcon = Join-Path $root 'SafeEject\Assets\app_icon.png'

# Locate Windows SDK makeappx.exe
$makeappx = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin' -Filter 'makeappx.exe' -Recurse -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -like '*\x64\*' } |
    Sort-Object FullName -Descending |
    Select-Object -First 1

if (-not $makeappx) {
    throw "makeappx.exe not found. Please install Windows 10/11 SDK."
}

Write-Host "1/4 Publishing self-contained .NET 8 app (win-x64)..." -ForegroundColor Cyan
if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
New-Item -ItemType Directory -Force -Path $staging, $assetsOut, $outputDir | Out-Null

# Publish self-contained (non-single-file is best practice for MSIX so Windows delta-updates efficiently)
dotnet publish (Join-Path $root 'SafeEject\SafeEject.csproj') `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=false `
    -p:Version=2.0.0 `
    -o $staging

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

Write-Host "2/4 Generating Microsoft Store visual assets..." -ForegroundColor Cyan
Add-Type -AssemblyName System.Drawing
$srcBmp = [System.Drawing.Bitmap]::FromFile($srcIcon)

function Save-CenteredAsset([string]$outPath, [int]$w, [int]$h, [double]$iconScale = 0.80, [bool]$fillBg = $false) {
    $bmp = New-Object System.Drawing.Bitmap($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality

    if ($fillBg) {
        $g.Clear([System.Drawing.Color]::FromArgb(255, 11, 17, 32)) # #0B1120
    } else {
        $g.Clear([System.Drawing.Color]::Transparent)
    }

    $side = [int]([Math]::Min($w, $h) * $iconScale)
    $x = [int](($w - $side) / 2)
    $y = [int](($h - $side) / 2)
    $g.DrawImage($srcBmp, $x, $y, $side, $side)
    $g.Dispose()
    $bmp.Save($outPath, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

# Required MSIX / Microsoft Store tiles & logos
Save-CenteredAsset (Join-Path $assetsOut 'StoreLogo.png') 50 50 0.90 $false
Save-CenteredAsset (Join-Path $assetsOut 'StoreLogo.scale-200.png') 100 100 0.90 $false
Save-CenteredAsset (Join-Path $assetsOut 'StoreLogo.scale-400.png') 200 200 0.90 $false

Save-CenteredAsset (Join-Path $assetsOut 'Square44x44Logo.png') 44 44 0.88 $false
Save-CenteredAsset (Join-Path $assetsOut 'Square44x44Logo.scale-200.png') 88 88 0.88 $false
Save-CenteredAsset (Join-Path $assetsOut 'Square44x44Logo.targetsize-24_altform-unplated.png') 24 24 0.92 $false
Save-CenteredAsset (Join-Path $assetsOut 'Square44x44Logo.targetsize-48_altform-unplated.png') 48 48 0.92 $false
Save-CenteredAsset (Join-Path $assetsOut 'Square44x44Logo.targetsize-256_altform-unplated.png') 256 256 0.92 $false

Save-CenteredAsset (Join-Path $assetsOut 'Square150x150Logo.png') 150 150 0.72 $false
Save-CenteredAsset (Join-Path $assetsOut 'Square150x150Logo.scale-200.png') 300 300 0.72 $false

Save-CenteredAsset (Join-Path $assetsOut 'Wide310x150Logo.png') 310 150 0.72 $false
Save-CenteredAsset (Join-Path $assetsOut 'SplashScreen.png') 620 300 0.55 $true

$srcBmp.Dispose()

Write-Host "3/4 Writing AppxManifest.xml..." -ForegroundColor Cyan
$manifestTemplate = Get-Content (Join-Path $PSScriptRoot 'AppxManifest.xml') -Raw -Encoding UTF8
$manifestFinal = $manifestTemplate.
    Replace('__PACKAGE_NAME__', $PackageName).
    Replace('__PUBLISHER__', $Publisher).
    Replace('__PUBLISHER_DISPLAY_NAME__', $PublisherDisplayName).
    Replace('__VERSION__', $Version)

[System.IO.File]::WriteAllText((Join-Path $staging 'AppxManifest.xml'), $manifestFinal, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "4/4 Packing MSIX with makeappx.exe..." -ForegroundColor Cyan
$msixPath = Join-Path $outputDir "SafeEject_${Version}_x64.msix"
if (Test-Path $msixPath) { Remove-Item $msixPath -Force }

& $makeappx.FullName pack /d $staging /p $msixPath /o
if ($LASTEXITCODE -ne 0) { throw "makeappx pack failed." }

Write-Host "SUCCESS: $msixPath" -ForegroundColor Green
Get-Item $msixPath | Select-Object FullName, Length, LastWriteTime
