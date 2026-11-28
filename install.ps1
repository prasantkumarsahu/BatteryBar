# Installs BatteryBar for the current user (no admin rights needed) and starts it.
$ErrorActionPreference = 'Stop'
$dir = "$env:LOCALAPPDATA\Programs\BatteryBar"
$exe = "$dir\BatteryBar.exe"

Get-Process BatteryBar -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300

New-Item -ItemType Directory -Force $dir | Out-Null
Copy-Item "$PSScriptRoot\BatteryBar.exe", "$PSScriptRoot\uninstall.ps1" $dir -Force

# Start Menu shortcut
$shell = New-Object -ComObject WScript.Shell
$lnk = $shell.CreateShortcut("$env:APPDATA\Microsoft\Windows\Start Menu\Programs\BatteryBar.lnk")
$lnk.TargetPath = $exe
$lnk.WorkingDirectory = $dir
$lnk.Save()

# Start with Windows: a sign-in task (also removes the older, slower Run-key entry)
$p = Start-Process $exe -ArgumentList '--startup', 'on' -Wait -PassThru
if ($p.ExitCode -ne 0) { Write-Warning "Could not create the startup task" }

# Listing in Settings > Apps > Installed apps
$arp = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\BatteryBar'
New-Item $arp -Force | Out-Null
Set-ItemProperty $arp DisplayName 'BatteryBar'
Set-ItemProperty $arp DisplayVersion '1.0.0'
Set-ItemProperty $arp DisplayIcon $exe
Set-ItemProperty $arp InstallLocation $dir
Set-ItemProperty $arp UninstallString "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$dir\uninstall.ps1`""
Set-ItemProperty $arp NoModify 1 -Type DWord
Set-ItemProperty $arp NoRepair 1 -Type DWord

Start-Process $exe
Write-Host "Installed to $dir"
