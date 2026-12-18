<#
.SYNOPSIS
    Generates deterministic multi-resolution ICO and MSIX PNG brand assets for LDR (Local Device Remote).
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
}

Add-Type -AssemblyName System.Drawing

function Draw-LdrIconBitmap {
    param(
        [int]$Width,
        [int]$Height,
        [bool]$WideBanner = $false
    )

    $bmp = New-Object System.Drawing.Bitmap($Width, $Height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    $g.Clear([System.Drawing.Color]::Transparent)

    $bgRect = New-Object System.Drawing.RectangleF(0, 0, $Width, $Height)
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $bgRect,
        [System.Drawing.Color]::FromArgb(255, 11, 21, 41),   # Dark Navy #0B1529
        [System.Drawing.Color]::FromArgb(255, 22, 46, 92),   # Deep Blue #162E5C
        45.0)

    $radius = [Math]::Max(4.0, [Math]::Min($Width, $Height) * 0.20)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $pad = [Math]::Max(1.0, [Math]::Min($Width, $Height) * 0.04)
    $rx = $pad
    $ry = $pad
    $rw = $Width - 2 * $pad
    $rh = $Height - 2 * $pad
    $d = $radius * 2
    $path.AddArc($rx, $ry, $d, $d, 180, 90)
    $path.AddArc($rx + $rw - $d, $ry, $d, $d, 270, 90)
    $path.AddArc($rx + $rw - $d, $ry + $rh - $d, $d, $d, 0, 90)
    $path.AddArc($rx, $ry + $rh - $d, $d, $d, 90, 90)
    $path.CloseFigure()

    $g.FillPath($bgBrush, $path)

    $borderWidth = [Math]::Max(1.0, [Math]::Min($Width, $Height) * 0.03)
    $borderPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(220, 56, 139, 253), $borderWidth)
    $g.DrawPath($borderPen, $path)

    # Compute square glyph region
    $glyphSize = if ($WideBanner) { $Height * 0.72 } else { [Math]::Min($Width, $Height) * 0.76 }
    $gx = if ($WideBanner) { $Height * 0.18 } else { ($Width - $glyphSize) / 2.0 }
    $gy = ($Height - $glyphSize) / 2.0

    # Back monitor (remote host)
    $stroke = [Math]::Max(1.5, $glyphSize * 0.065)
    $bluePen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 59, 130, 246), $stroke)
    $cyanPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 56, 189, 248), $stroke)
    $greenBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 34, 197, 94))
    $screenFill = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(215, 15, 35, 72))

    # Monitor frame
    $mw = $glyphSize * 0.78
    $mh = $glyphSize * 0.54
    $mx = $gx + ($glyphSize - $mw) / 2.0
    $my = $gy + $glyphSize * 0.10
    $g.FillRectangle($screenFill, $mx, $my, $mw, $mh)
    $g.DrawRectangle($cyanPen, $mx, $my, $mw, $mh)

    # Stand
    $standW = $glyphSize * 0.34
    $standY = $my + $mh + $glyphSize * 0.11
    $centerX = $gx + $glyphSize / 2.0
    $g.DrawLine($bluePen, $centerX, $my + $mh, $centerX, $standY)
    $g.DrawLine($bluePen, $centerX - $standW / 2.0, $standY, $centerX + $standW / 2.0, $standY)

    # Bidirectional LAN arrows inside screen
    if ($glyphSize -ge 24) {
        $arrowStroke = [Math]::Max(1.2, $glyphSize * 0.055)
        $arrowPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 147, 197, 253), $arrowStroke)
        $arrowPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $arrowPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $ax1 = $mx + $mw * 0.22
        $ax2 = $mx + $mw * 0.78
        $ay1 = $my + $mh * 0.36
        $ay2 = $my + $mh * 0.66
        $head = $mw * 0.12

        # Top arrow ->
        $g.DrawLine($arrowPen, $ax1, $ay1, $ax2, $ay1)
        $g.DrawLine($arrowPen, $ax2 - $head, $ay1 - $head * 0.65, $ax2, $ay1)
        $g.DrawLine($arrowPen, $ax2 - $head, $ay1 + $head * 0.65, $ax2, $ay1)

        # Bottom arrow <-
        $g.DrawLine($arrowPen, $ax2, $ay2, $ax1, $ay2)
        $g.DrawLine($arrowPen, $ax1 + $head, $ay2 - $head * 0.65, $ax1, $ay2)
        $g.DrawLine($arrowPen, $ax1 + $head, $ay2 + $head * 0.65, $ax1, $ay2)
        $arrowPen.Dispose()
    }

    # Online green indicator dot
    $dotSize = [Math]::Max(3.0, $glyphSize * 0.14)
    $g.FillEllipse($greenBrush, $mx + $mw - $dotSize * 0.65, $my - $dotSize * 0.35, $dotSize, $dotSize)

    # Optional text on Wide banner
    if ($WideBanner) {
        $titleFont = New-Object System.Drawing.Font("Segoe UI", [float]($Height * 0.24), [System.Drawing.FontStyle]::Bold)
        $subFont = New-Object System.Drawing.Font("Segoe UI", [float]($Height * 0.095), [System.Drawing.FontStyle]::Regular)
        $whiteBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
        $mutedBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(220, 148, 163, 184))
        $tx = $gx + $glyphSize + $Height * 0.10
        $g.DrawString("LDR", $titleFont, $whiteBrush, $tx, $Height * 0.24)
        $g.DrawString("Local Device Remote", $subFont, $mutedBrush, $tx + 2, $Height * 0.56)
        $titleFont.Dispose()
        $subFont.Dispose()
        $whiteBrush.Dispose()
        $mutedBrush.Dispose()
    }

    $bgBrush.Dispose()
    $borderPen.Dispose()
    $bluePen.Dispose()
    $cyanPen.Dispose()
    $greenBrush.Dispose()
    $screenFill.Dispose()
    $path.Dispose()
    $g.Dispose()
    return $bmp
}

function Save-MultiSizeIco {
    param(
        [string]$OutputPath,
        [int[]]$Sizes = @(16, 32, 48, 256)
    )

    $pngBuffers = New-Object System.Collections.Generic.List[byte[]]
    foreach ($sz in $Sizes) {
        $bmp = Draw-LdrIconBitmap -Width $sz -Height $sz
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $pngBuffers.Add($ms.ToArray())
        $ms.Dispose()
        $bmp.Dispose()
    }

    $dir = Split-Path -Parent $OutputPath
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }

    $fs = [System.IO.File]::Create($OutputPath)
    $bw = New-Object System.IO.BinaryWriter($fs)
    try {
        # ICONDIR header (6 bytes)
        $bw.Write([UInt16]0)             # Reserved
        $bw.Write([UInt16]1)             # Type = 1 (ICO)
        $bw.Write([UInt16]$Sizes.Count)  # Count

        $offset = 6 + (16 * $Sizes.Count)
        for ($i = 0; $i -lt $Sizes.Count; $i++) {
            $sz = $Sizes[$i]
            $buf = $pngBuffers[$i]
            $bw.Write([byte]$(if ($sz -ge 256) { 0 } else { $sz })) # Width
            $bw.Write([byte]$(if ($sz -ge 256) { 0 } else { $sz })) # Height
            $bw.Write([byte]0)                                      # ColorCount
            $bw.Write([byte]0)                                      # Reserved
            $bw.Write([UInt16]1)                                    # Planes
            $bw.Write([UInt16]32)                                   # BitCount
            $bw.Write([UInt32]$buf.Length)                          # BytesInRes
            $bw.Write([UInt32]$offset)                              # ImageOffset
            $offset += $buf.Length
        }

        foreach ($buf in $pngBuffers) {
            $bw.Write($buf)
        }
    }
    finally {
        $bw.Dispose()
        $fs.Dispose()
    }
}

$appIconPath = Join-Path $RepoRoot "src\RemoteDesk.App\Assets\ldr.ico"
$installerIconPath = Join-Path $RepoRoot "installer\RemoteDesk.Installer\Assets\ldr.ico"
$msixAssetsDir = Join-Path $RepoRoot "installer\msix\Assets"

Save-MultiSizeIco -OutputPath $appIconPath
Save-MultiSizeIco -OutputPath $installerIconPath

if (-not (Test-Path $msixAssetsDir)) {
    New-Item -ItemType Directory -Path $msixAssetsDir -Force | Out-Null
}

$pngSpecs = @(
    @{ Name = "StoreLogo.png";        W = 50;  H = 50;  Wide = $false },
    @{ Name = "Square44x44Logo.png";  W = 44;  H = 44;  Wide = $false },
    @{ Name = "Square150x150Logo.png";W = 150; H = 150; Wide = $false },
    @{ Name = "Wide310x150Logo.png";  W = 310; H = 150; Wide = $true  }
)

foreach ($spec in $pngSpecs) {
    $bmp = Draw-LdrIconBitmap -Width $spec.W -Height $spec.H -WideBanner $spec.Wide
    $outFile = Join-Path $msixAssetsDir $spec.Name
    $bmp.Save($outFile, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

Write-Output "Generated LDR icon & MSIX visual assets successfully."
