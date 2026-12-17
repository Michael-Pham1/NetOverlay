# Builds bin\NetOverlay.exe with the C# compiler that ships with Windows
# (.NET Framework 4.x). No SDK or Visual Studio needed.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $csc)) { throw 'The .NET Framework 4 C# compiler (csc.exe) was not found.' }

Add-Type -AssemblyName System.Drawing

# ---- app icon: green signal bars on a dark rounded square ----
function New-IconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $r = [Math]::Max(2, [int]($size * 0.22))
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2; $e = $size - 1
    $path.AddArc(0, 0, $d, $d, 180, 90); $path.AddArc($e - $d, 0, $d, $d, 270, 90)
    $path.AddArc($e - $d, $e - $d, $d, $d, 0, 90); $path.AddArc(0, $e - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 22, 24, 28))), $path)
    $green = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 80, 230, 120))
    $pad = $size * 0.2; $gap = $size * 0.05
    $bw = ($size - 2 * $pad - 3 * $gap) / 4
    for ($i = 0; $i -lt 4; $i++) {
        $h = ($size - 2 * $pad) * (0.35 + 0.65 * $i / 3)
        $g.FillRectangle($green, [float]($pad + $i * ($bw + $gap)), [float]($size - $pad - $h), [float]$bw, [float]$h)
    }
    $g.Dispose()
    return $bmp
}

function Write-Ico([string]$file, [int[]]$sizes) {
    # Each image is stored as a 32-bit BMP (BGRA, bottom-up) plus a 1-bit AND mask.
    $images = foreach ($s in $sizes) {
        $bmp = New-IconBitmap $s
        $ms = New-Object System.IO.MemoryStream
        $w = New-Object System.IO.BinaryWriter $ms
        $maskStride = [int]([Math]::Ceiling($s / 32.0) * 4)
        $w.Write([int]40); $w.Write([int]$s); $w.Write([int]($s * 2)); $w.Write([int16]1); $w.Write([int16]32)
        $w.Write([int]0); $w.Write([int]($s * $s * 4 + $maskStride * $s)); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0)
        for ($y = $s - 1; $y -ge 0; $y--) {
            for ($x = 0; $x -lt $s; $x++) { $c = $bmp.GetPixel($x, $y); $w.Write([byte]$c.B); $w.Write([byte]$c.G); $w.Write([byte]$c.R); $w.Write([byte]$c.A) }
        }
        $w.Write((New-Object byte[] ($maskStride * $s)))
        $bmp.Dispose()
        ,@($s, $ms.ToArray())
    }
    $out = New-Object System.IO.BinaryWriter ([System.IO.File]::Create($file))
    $out.Write([int16]0); $out.Write([int16]1); $out.Write([int16]$images.Count)
    $offset = 6 + 16 * $images.Count
    foreach ($img in $images) {
        $s = $img[0]; $data = $img[1]
        $out.Write([byte]($s % 256)); $out.Write([byte]($s % 256)); $out.Write([byte]0); $out.Write([byte]0)
        $out.Write([int16]1); $out.Write([int16]32); $out.Write([int]$data.Length); $out.Write([int]$offset)
        $offset += $data.Length
    }
    foreach ($img in $images) { $out.Write([byte[]]$img[1]) }
    $out.Close()
}

$ico = Join-Path $root 'assets\NetOverlay.ico'
if (-not (Test-Path $ico)) {
    New-Item -ItemType Directory -Force (Split-Path $ico) | Out-Null
    Write-Ico $ico @(16, 24, 32, 48, 64, 128)
    Write-Host "Created $ico"
}

# ---- compile ----
$bin = Join-Path $root 'bin'
New-Item -ItemType Directory -Force $bin | Out-Null
$exe = Join-Path $bin 'NetOverlay.exe'
& $csc /nologo /target:winexe /optimize+ /codepage:65001 "/win32icon:$ico" "/out:$exe" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll (Join-Path $root 'src\NetOverlay.cs')
if ($LASTEXITCODE -ne 0) { throw "Build failed (csc exit code $LASTEXITCODE)." }
Write-Host "Built $exe"
