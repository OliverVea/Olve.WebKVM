# Installs wkvm, the Olve.WebKVM CLI, from __WKVM_BASE_URL__ (the server that served this script).
#   irm __WKVM_BASE_URL__/install.ps1 | iex
# $env:WKVM_INSTALL_DIR picks the directory (default %LOCALAPPDATA%\Programs\wkvm), which is added to the user PATH.
$ErrorActionPreference = 'Stop'
if ([Environment]::Is64BitOperatingSystem -ne $true -or $env:PROCESSOR_ARCHITECTURE -eq 'ARM64') {
  throw 'Only Windows x64 is published.'
}
$dest = if ($env:WKVM_INSTALL_DIR) { $env:WKVM_INSTALL_DIR } else { Join-Path $env:LOCALAPPDATA 'Programs\wkvm' }
New-Item -ItemType Directory -Force -Path $dest | Out-Null
$exe = Join-Path $dest 'wkvm.exe'
Write-Host "Downloading __WKVM_BASE_URL__/download/wkvm-win-x64.exe ..."
Invoke-WebRequest -UseBasicParsing -Uri '__WKVM_BASE_URL__/download/wkvm-win-x64.exe' -OutFile "$exe.tmp"
# A running wkvm.exe (a `wkvm watch`, say) can't be overwritten but can be renamed: it goes aside first, and the
# copies nothing runs any more are removed.
Get-ChildItem -Path $dest -Filter 'wkvm.exe.*.old' | Remove-Item -Force -ErrorAction SilentlyContinue
if (Test-Path $exe) { Move-Item -Force $exe "$exe.$([DateTime]::UtcNow.Ticks).old" }
Move-Item -Force "$exe.tmp" $exe
$path = [Environment]::GetEnvironmentVariable('Path', 'User')
if (($path -split ';') -notcontains $dest) {
  [Environment]::SetEnvironmentVariable('Path', "$path;$dest", 'User')
  Write-Host "Added $dest to your user PATH (open a new terminal)."
}
Write-Host "Installed $(& $exe --version) to $exe"
