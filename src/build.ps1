$ErrorActionPreference='Stop'
$fx=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path -LiteralPath "$fx\csc.exe")) { $fx=Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
Push-Location -LiteralPath $PSScriptRoot
try {
    Add-Type -AssemblyName System.Drawing
    $images = [System.Collections.Generic.List[byte[]]]::new()
    $sizes = 16,24,32,48,64,128,256
    foreach($n in $sizes) {
        $b = [Drawing.Bitmap]::new($n,$n)
        $g = [Drawing.Graphics]::FromImage($b)
        $g.SmoothingMode=[Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.ScaleTransform(($n/32.0),($n/32.0))
        $rect=[Drawing.Drawing2D.GraphicsPath]::new()
        $rect.AddArc(0,0,18,18,180,90);$rect.AddArc(14,0,18,18,270,90)
        $rect.AddArc(14,14,18,18,0,90);$rect.AddArc(0,14,18,18,90,90);$rect.CloseFigure()
        $base=[Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(100,83,218))
        $g.FillPath($base,$rect)
        $p=[Drawing.Pen]::new([Drawing.Color]::White,2.5)
        $p.StartCap='Round'; $p.EndCap='Round'
        $g.DrawArc($p,6,6,20,20,214,307)
        $g.DrawLine($p,6,5,6,11);$g.DrawLine($p,6,11,12,11)
        $g.DrawLine($p,16,10,16,16);$g.DrawLine($p,16,16,21,19)
        $g.FillEllipse([Drawing.Brushes]::Aquamarine,4,17,5,5)
        $s=[IO.MemoryStream]::new()
        $b.Save($s,[Drawing.Imaging.ImageFormat]::Png)
        $images.Add($s.ToArray())
        $s.Dispose();$g.Dispose();$b.Dispose();$p.Dispose();$base.Dispose();$rect.Dispose()
    }
    $ico=[IO.BinaryWriter]::new([IO.File]::Create((Join-Path $PSScriptRoot 'watch.ico')))
    try {
        $ico.Write([uint16]0);$ico.Write([uint16]1);$ico.Write([uint16]$sizes.Length)
        $offset=6+16*$sizes.Length
        for ($i=0;$i -lt $sizes.Length;$i++) {
            $ico.Write([byte]($sizes[$i]%256));$ico.Write([byte]($sizes[$i]%256));$ico.Write([uint16]0)
            $ico.Write([uint16]1);$ico.Write([uint16]32)
            $ico.Write([int]$images[$i].Length);$ico.Write([int]$offset);$offset+=$images[$i].Length
        }
        foreach($img in $images){ $ico.Write([byte[]]$img) }
    } finally { $ico.Dispose() }
    $refs = @('/r:System.Web.Extensions.dll','/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:System.Xaml.dll',"/r:$fx\WPF\WindowsBase.dll","/r:$fx\WPF\PresentationCore.dll","/r:$fx\WPF\PresentationFramework.dll")
    & "$fx\csc.exe" /nologo /target:winexe /platform:anycpu /optimize+ /win32icon:watch.ico /resource:Panel.xaml,Panel.xaml /resource:watch.ico,watch.ico /out:..\CodexResetReminder.exe @refs App.cs News.cs Quota.cs Pacific.cs Reminders.cs
    if ($LASTEXITCODE -ne 0) {throw 'Build failed.'}
    Get-Item -LiteralPath '..\CodexResetReminder.exe' | Select-Object FullName,Length,LastWriteTime
} finally { Pop-Location }
