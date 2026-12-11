# Builds build\HWWidget.exe with the .NET Framework compiler that ships with Windows (nothing to install).
# Usage: powershell -ExecutionPolicy Bypass -File build.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dir = Join-Path $root 'build'
New-Item -ItemType Directory -Force $dir | Out-Null
Add-Type -AssemblyName System.Drawing
function PngBytes($sz){
  $bmp=New-Object System.Drawing.Bitmap $sz,$sz; $g=[System.Drawing.Graphics]::FromImage($bmp); $g.SmoothingMode='AntiAlias'; $g.Clear([System.Drawing.Color]::Transparent)
  $f=$sz/16.0; $d=7*$f; $w=$sz-1
  $p=New-Object System.Drawing.Drawing2D.GraphicsPath; $p.AddArc(0.5,0.5,$d,$d,180,90); $p.AddArc($w-$d+0.5,0.5,$d,$d,270,90); $p.AddArc($w-$d+0.5,$w-$d+0.5,$d,$d,0,90); $p.AddArc(0.5,$w-$d+0.5,$d,$d,90,90); $p.CloseFigure()
  $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(0,120,212))),$p)
  $pen=New-Object System.Drawing.Pen ([System.Drawing.Color]::White),(1.6*$f); $pen.LineJoin='Round'; $pen.StartCap='Round'; $pen.EndCap='Round'
  $pts=@((3,10.5),(5.5,10.5),(7.5,5),(9.5,12),(11,8),(13,8)) | % { New-Object System.Drawing.PointF ($_[0]*$f),($_[1]*$f) }
  $g.DrawLines($pen,[System.Drawing.PointF[]]$pts); $g.Dispose()
  $ms=New-Object IO.MemoryStream; $bmp.Save($ms,[System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose(); ,$ms.ToArray() }
$sizes=16,24,32,48,64,256; $imgs=$sizes | % { ,(PngBytes $_) }
$ms=New-Object IO.MemoryStream; $bw=New-Object IO.BinaryWriter $ms
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count); $off=6+16*$sizes.Count
for($i=0;$i -lt $sizes.Count;$i++){ $s=$sizes[$i]; $b=if($s -ge 256){0}else{$s}; $bw.Write([byte]$b); $bw.Write([byte]$b); $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$imgs[$i].Length); $bw.Write([uint32]$off); $off+=$imgs[$i].Length }
foreach($im in $imgs){ $bw.Write($im) }; $bw.Flush(); [IO.File]::WriteAllBytes("$dir\hwwidget.ico",$ms.ToArray())
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /win32icon:"$dir\hwwidget.ico" /out:"$dir\HWWidget.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll /r:System.Core.dll "$root\src\HWWidget.cs"
if ($LASTEXITCODE -eq 0) { Write-Host "Built $dir\HWWidget.exe" }
exit $LASTEXITCODE
