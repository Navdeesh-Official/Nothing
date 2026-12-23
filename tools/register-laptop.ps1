$ErrorActionPreference = 'Stop'
$executable = (Resolve-Path -LiteralPath (Join-Path $env:NOTHING_INSTALL_FOLDER 'Nothing.exe')).ProviderPath
$programs = [Environment]::GetFolderPath([Environment+SpecialFolder]::Programs)
$shortcutPath = Join-Path $programs 'Nothing.lnk'
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $executable
$shortcut.WorkingDirectory = Split-Path -Parent $executable
$shortcut.IconLocation = $executable + ',0'
$shortcut.Description = 'Nothing — AI desktop agent for Windows'
$shortcut.Save()
Write-Output "Start menu shortcut created at $shortcutPath"
