# Removes BatteryBar and everything install.ps1 added.
$dir = "$env:LOCALAPPDATA\Programs\BatteryBar"
Get-Process BatteryBar -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300
if (Test-Path "$dir\BatteryBar.exe") { Start-Process "$dir\BatteryBar.exe" -ArgumentList '--startup', 'off' -Wait }
schtasks.exe /Delete /F /TN BatteryBar 2>$null | Out-Null
Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name BatteryBar -ErrorAction SilentlyContinue
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\BatteryBar' -Recurse -ErrorAction SilentlyContinue
Remove-Item 'HKCU:\Software\BatteryBar' -Recurse -ErrorAction SilentlyContinue
Remove-Item "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\BatteryBar.lnk" -ErrorAction SilentlyContinue
Set-Location $env:TEMP
Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue
