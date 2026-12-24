# Builds InfiniDesktop.ico from icon-small.svg (16-32 px) and icon-large.svg (40-256 px): renders every size with headless
# Edge (transparent), stores 16-128 as 32-bit DIBs (what .NET Framework's Icon reads) and 256 as PNG. Previews in %TEMP%\InfiniDesktop-icon.
param([string]$Out = $PSScriptRoot)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$sp = Join-Path $env:TEMP 'InfiniDesktop-icon'; New-Item -ItemType Directory -Force $sp | Out-Null
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
$small = [IO.File]::ReadAllText("$Out\icon-small.svg")
$large = [IO.File]::ReadAllText("$Out\icon-large.svg")
$sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256
$x = 0; $items = @()
foreach ($s in $sizes) { $items += [pscustomobject]@{ Size = $s; X = $x }; $x += $s + 8 }
$width = $x; $height = 256
$body = ($items | ForEach-Object {
    $svg = if ($_.Size -le 32) { $small } else { $large }
    $svg = $svg -replace '<svg ', "<svg width=""$($_.Size)"" height=""$($_.Size)"" "
    "<div style=""position:absolute;left:$($_.X)px;top:0"">$svg</div>"
}) -join "`n"
$html = "<!doctype html><html><head><style>html,body{margin:0;background:transparent}</style></head><body>$body</body></html>"
[IO.File]::WriteAllText("$sp\icon-render.html", $html)
$ErrorActionPreference = 'Continue'
& $edge --headless=new --disable-gpu --hide-scrollbars --force-device-scale-factor=1 --default-background-color=00000000 "--window-size=$width,$height" "--screenshot=$sp\icon-strip.png" "file:///$($sp -replace '\\','/')/icon-render.html" 2>$null | Out-Null
Start-Sleep 2
$ErrorActionPreference = 'Stop'
$strip = [System.Drawing.Bitmap]::FromFile("$sp\icon-strip.png")
$pngs = @()
foreach ($it in $items) {
    $bmp = New-Object System.Drawing.Bitmap $it.Size, $it.Size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.DrawImage($strip, (New-Object System.Drawing.Rectangle 0, 0, $it.Size, $it.Size), (New-Object System.Drawing.Rectangle $it.X, 0, $it.Size, $it.Size), [System.Drawing.GraphicsUnit]::Pixel)
    $g.Dispose()
    $bmp.Save("$sp\icon-$($it.Size).png", [System.Drawing.Imaging.ImageFormat]::Png)
    $ms = New-Object IO.MemoryStream
    if ($it.Size -ge 256) { $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png) } # 256: PNG, as Windows expects
    else {
        # Smaller sizes: a classic 32-bit DIB (every reader, .NET Framework's Icon included, understands it).
        $s = $it.Size
        $bw = New-Object IO.BinaryWriter $ms
        $bw.Write([uint32]40); $bw.Write([int32]$s); $bw.Write([int32]($s * 2)); $bw.Write([uint16]1); $bw.Write([uint16]32)
        $bw.Write([uint32]0); $bw.Write([uint32]0); $bw.Write([int32]0); $bw.Write([int32]0); $bw.Write([uint32]0); $bw.Write([uint32]0)
        for ($y = $s - 1; $y -ge 0; $y--) { for ($x2 = 0; $x2 -lt $s; $x2++) { $c = $bmp.GetPixel($x2, $y); $bw.Write([byte]$c.B); $bw.Write([byte]$c.G); $bw.Write([byte]$c.R); $bw.Write([byte]$c.A) } }
        $maskRow = [int]([math]::Ceiling($s / 32.0) * 4) # the AND mask: all zero (the alpha channel decides)
        $bw.Write((New-Object byte[] ($maskRow * $s)))
        $bw.Flush()
    }
    $pngs += ,@($it.Size, $ms.ToArray())
    $bmp.Dispose()
}
$strip.Dispose()
# The .ico: header, one directory entry per size, then the PNG data.
$ico = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $ico
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$pngs.Count)
$offset = 6 + 16 * $pngs.Count
foreach ($p in $pngs) {
    $s = $p[0]; $data = $p[1]
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s }))); $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]0); $w.Write([byte]0); $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$data.Length); $w.Write([uint32]$offset)
    $offset += $data.Length
}
foreach ($p in $pngs) { $w.Write([byte[]]$p[1]) }
$w.Flush()
[IO.File]::WriteAllBytes("$Out\InfiniDesktop.ico", $ico.ToArray())
# A preview sheet: each size on a dark and a light background.
$sheet = New-Object System.Drawing.Bitmap ($width + 16), (2 * 256 + 48)
$g = [System.Drawing.Graphics]::FromImage($sheet)
$g.FillRectangle((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 0x1b, 0x1f, 0x27))), 0, 0, $sheet.Width, 280)
$g.FillRectangle((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 0xe9, 0xec, 0xf1))), 0, 280, $sheet.Width, $sheet.Height - 280)
foreach ($it in $items) {
    $img = [System.Drawing.Image]::FromFile("$sp\icon-$($it.Size).png")
    $g.DrawImageUnscaled($img, 8 + $it.X, 268 - $it.Size)
    $g.DrawImageUnscaled($img, 8 + $it.X, 280 + 268 - $it.Size)
    $img.Dispose()
}
$g.Dispose()
$sheet.Save("$sp\icon-sheet.png", [System.Drawing.Imaging.ImageFormat]::Png)
$sheet.Dispose()
"ico: $((Get-Item "$Out\InfiniDesktop.ico").Length) bytes, $($pngs.Count) sizes"
