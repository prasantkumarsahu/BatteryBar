# Builds BatteryBar.exe using the C# compiler that ships with Windows.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
Add-Type -AssemblyName System.Drawing

# Draw a 256px PNG battery and wrap it in an .ico file.
$bmp = New-Object Drawing.Bitmap 256, 256
$g = [Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = 'AntiAlias'
$pen = New-Object Drawing.Pen ([Drawing.Color]::FromArgb(235, 240, 245)), 16
$g.DrawRectangle($pen, 16, 68, 200, 120)
$g.FillRectangle((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(235, 240, 245))), 224, 104, 20, 48)
$g.FillRectangle((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(70, 205, 130))), 36, 88, 120, 80)
$g.Dispose()
$ms = New-Object IO.MemoryStream
$bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
$png = $ms.ToArray()
$fs = [IO.File]::Create("$PSScriptRoot\BatteryBar.ico")
$w = New-Object IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]1)   # ICO header, one image
$w.Write([byte]0); $w.Write([byte]0); $w.Write([byte]0); $w.Write([byte]0)  # 256x256
$w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$png.Length); $w.Write([uint32]22)
$w.Write($png)
$w.Close()

$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpf = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\WPF"
& $csc /nologo /target:winexe /optimize+ /out:BatteryBar.exe /win32icon:BatteryBar.ico `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    /r:"$wpf\UIAutomationClient.dll" /r:"$wpf\UIAutomationTypes.dll" /r:"$wpf\WindowsBase.dll" BatteryBar.cs
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
Write-Host "Built $PSScriptRoot\BatteryBar.exe"
