# Installs wkvm, the Olve.WebKVM CLI, and olve (the shared sign-in of the Olve CLIs), from
# __WKVM_BASE_URL__ (the server that served this script).
#   irm __WKVM_BASE_URL__/install.ps1 | iex
# $env:WKVM_INSTALL_DIR picks the directory (default %LOCALAPPDATA%\Programs\wkvm), which is added to the user PATH.
$ErrorActionPreference = 'Stop'
if ([Environment]::Is64BitOperatingSystem -ne $true -or $env:PROCESSOR_ARCHITECTURE -eq 'ARM64') {
  throw 'Only Windows x64 is published.'
}
$dest = if ($env:WKVM_INSTALL_DIR) { $env:WKVM_INSTALL_DIR } else { Join-Path $env:LOCALAPPDATA 'Programs\wkvm' }
New-Item -ItemType Directory -Force -Path $dest | Out-Null
# olve is the shared sign-in of the Olve CLIs (`olve login`), for instances on the central Dex.
foreach ($cli in 'wkvm', 'olve') {
  $exe = Join-Path $dest "$cli.exe"
  Write-Host "Downloading __WKVM_BASE_URL__/download/$cli-win-x64.exe ..."
  Invoke-WebRequest -UseBasicParsing -Uri "__WKVM_BASE_URL__/download/$cli-win-x64.exe" -OutFile "$exe.tmp"
  # A running exe (a `wkvm watch`, say) can't be overwritten but can be renamed: it goes aside first, and the
  # copies nothing runs any more are removed.
  Get-ChildItem -Path $dest -Filter "$cli.exe.*.old" | Remove-Item -Force -ErrorAction SilentlyContinue
  if (Test-Path $exe) { Move-Item -Force $exe "$exe.$([DateTime]::UtcNow.Ticks).old" }
  Move-Item -Force "$exe.tmp" $exe
}
$path = [Environment]::GetEnvironmentVariable('Path', 'User')
if (($path -split ';') -notcontains $dest) {
  [Environment]::SetEnvironmentVariable('Path', "$path;$dest", 'User')
  Write-Host "Added $dest to your user PATH (open a new terminal)."
}
foreach ($cli in 'wkvm', 'olve') {
  $exe = Join-Path $dest "$cli.exe"
  Write-Host "Installed $(& $exe --version) to $exe"
}
