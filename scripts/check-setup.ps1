# Installs, starts, updates and removes MatMail for real and looks at what is there afterwards. For the CI: on a computer with an installed MatMail it would remove that one.
param([Parameter(Mandatory)][string]$Setup)
$ErrorActionPreference = 'Stop'
$folder = "$env:LOCALAPPDATA\Programs\MatMail"; $exe = "$folder\MatMail.exe"
$link = [Environment]::GetFolderPath('Programs') + '\MatMail.lnk'; $desktop = [Environment]::GetFolderPath('DesktopDirectory') + '\MatMail.lnk'
$entry = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\MatMail'; $run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
function Assert($what, $isSo) { if (-not $isSo) { Get-Content "$env:LOCALAPPDATA\MatMail\logs\*" -ErrorAction SilentlyContinue | Out-Host; throw "Not so: $what" }; "ok  $what" }
function Invoke-MatMail($file, [string[]]$with) { $p = Start-Process $file $with -PassThru; $null = $p.Handle; if (-not $p.WaitForExit(90000)) { throw "$with does not end" }; Assert "$with ends with 0" ($p.ExitCode -eq 0) }
function Get-MatMail { Get-Process MatMail -ErrorAction SilentlyContinue | Where-Object Path -eq $exe }
Assert 'no MatMail is installed' (-not (Test-Path $folder))

Invoke-MatMail $Setup '--quiet', '--start'
Assert 'the program is there' (Test-Path $exe)
Assert 'both shortcuts are there' ((Test-Path $link) -and (Test-Path $desktop))
Assert 'it starts with the computer' ((Get-ItemProperty $run).MatMail -eq "`"$exe`" --background")
Assert 'Windows lists it' ((Get-ItemProperty $entry).DisplayName -eq 'MatMail')
Start-Sleep 8; $first = Get-MatMail
Assert 'it runs' (@($first).Count -eq 1)

Remove-Item $desktop
Invoke-MatMail $Setup '--update'
Start-Sleep 8; $second = Get-MatMail
Assert 'the old one ended and a new one runs' (@($second).Count -eq 1 -and $second.Id -ne $first.Id)
Assert 'an update does not bring the shortcut back' (-not (Test-Path $desktop))

Invoke-MatMail $exe '--uninstall', '--quiet'
Start-Sleep 10
Assert 'nothing runs' (-not (Get-MatMail))
Assert 'the program is gone' (-not (Test-Path $folder))
Assert 'shortcut, autostart and entry are gone' (-not (Test-Path $link) -and -not (Test-Path $entry) -and -not (Get-ItemProperty $run).MatMail)
