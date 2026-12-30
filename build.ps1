$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (!(Test-Path $csc)) { throw "未找到系统内置 .NET 4.x 编译器: $csc" }

$wpfDir = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\WPF"
$src = Join-Path $dir "CodexProxyFix.cs"
$manifest = Join-Path $dir "app.manifest"
$icoPath = Join-Path $dir "app.ico"
$out = Join-Path $dir "Codex连接助手.exe"

# 生成高质感多尺寸矢量风格 PNG-in-ICO 图标（16 / 32 / 48 / 256）
function New-AppIcon([string]$targetPath) {
    $sizes = @(16, 32, 48, 256)
    $pngList = New-Object System.Collections.Generic.List[byte[]]

    foreach ($sz in $sizes) {
        $bmp = New-Object System.Drawing.Bitmap($sz, $sz, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.Clear([System.Drawing.Color]::Transparent)

        $pad = [float]($sz * 0.06)
        $w = [float]($sz - $pad * 2)
        $rad = [float]($sz * 0.24)

        # 圆角矩形路径
        $gp = New-Object System.Drawing.Drawing2D.GraphicsPath
        $gp.AddArc($pad, $pad, $rad * 2, $rad * 2, 180, 90)
        $gp.AddArc($pad + $w - $rad * 2, $pad, $rad * 2, $rad * 2, 270, 90)
        $gp.AddArc($pad + $w - $rad * 2, $pad + $w - $rad * 2, $rad * 2, $rad * 2, 0, 90)
        $gp.AddArc($pad, $pad + $w - $rad * 2, $rad * 2, $rad * 2, 90, 90)
        $gp.CloseFigure()

        # Fluent 蓝紫渐变背景
        $rect = New-Object System.Drawing.RectangleF($pad, $pad, $w, $w)
        $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
            $rect,
            [System.Drawing.Color]::FromArgb(255, 37, 99, 235),
            [System.Drawing.Color]::FromArgb(255, 79, 70, 229),
            45.0
        )
        $g.FillPath($grad, $gp)

        # 白色极简连接拓扑 + 中心星芒
        $penW = [Math]::Max(1.4, [float]($sz * 0.075))
        $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(230, 255, 255, 255), $penW)
        $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round

        $cx = [float]($sz * 0.50)
        $cy = [float]($sz * 0.50)
        $lx = [float]($sz * 0.28)
        $rx = [float]($sz * 0.72)

        # 水平连接线
        $g.DrawLine($pen, $lx, $cy, $rx, $cy)

        # 左右两个白色节点圆
        $nr = [Math]::Max(1.5, [float]($sz * 0.09))
        $whiteBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
        $g.FillEllipse($whiteBrush, $lx - $nr, $cy - $nr, $nr * 2, $nr * 2)
        $g.FillEllipse($whiteBrush, $rx - $nr, $cy - $nr, $nr * 2, $nr * 2)

        # 中央青绿色畅通核心点
        $cr = [Math]::Max(2.0, [float]($sz * 0.135))
        $coreBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 52, 211, 153))
        $g.FillEllipse($coreBrush, $cx - $cr, $cy - $cr, $cr * 2, $cr * 2)
        if ($sz -ge 32) {
            $ringPen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, [Math]::Max(1.2, [float]($sz * 0.04)))
            $g.DrawEllipse($ringPen, $cx - $cr, $cy - $cr, $cr * 2, $cr * 2)
            $ringPen.Dispose()
        }

        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $pngList.Add($ms.ToArray())

        $ms.Dispose(); $coreBrush.Dispose(); $whiteBrush.Dispose(); $pen.Dispose(); $grad.Dispose(); $gp.Dispose(); $g.Dispose(); $bmp.Dispose()
    }

    # 打包成标准 .ico 文件
    $fs = [System.IO.File]::Open($targetPath, [System.IO.FileMode]::Create)
    $bw = New-Object System.IO.BinaryWriter($fs)
    $bw.Write([UInt16]0)                  # Reserved
    $bw.Write([UInt16]1)                  # Type = ICO
    $bw.Write([UInt16]$sizes.Count)       # Count

    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $s = $sizes[$i]
        $data = $pngList[$i]
        $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
        $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
        $bw.Write([byte]0)                # ColorCount
        $bw.Write([byte]0)                # Reserved
        $bw.Write([UInt16]1)              # Planes
        $bw.Write([UInt16]32)             # BitCount
        $bw.Write([UInt32]$data.Length)   # BytesInRes
        $bw.Write([UInt32]$offset)        # ImageOffset
        $offset += $data.Length
    }
    for ($i = 0; $i -lt $pngList.Count; $i++) {
        $bw.Write($pngList[$i])
    }
    $bw.Dispose(); $fs.Dispose()
}

New-AppIcon $icoPath

& $csc `
    /nologo `
    /target:winexe `
    /optimize+ `
    /utf8output `
    /win32icon:"$icoPath" `
    /win32manifest:"$manifest" `
    /out:"$out" `
    /reference:System.dll `
    /reference:System.Core.dll `
    /reference:System.Xaml.dll `
    /reference:"$wpfDir\PresentationCore.dll" `
    /reference:"$wpfDir\PresentationFramework.dll" `
    /reference:"$wpfDir\WindowsBase.dll" `
    "$src"

if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码: $LASTEXITCODE" }
$file = Get-Item $out
Write-Host ("编译成功: {0} ({1:N1} KB)" -f $file.FullName, ($file.Length / 1KB))
