# Crea (o reemplaza) el acceso directo de inicio de Windows para ClaudeMiniWidget.
# Para quitarlo: borra "Claude Mini Widget.lnk" de shell:startup.
$exe = Join-Path $PSScriptRoot 'ClaudeMiniWidget.exe'
$lnk = Join-Path ([Environment]::GetFolderPath('Startup')) 'Claude Mini Widget.lnk'
$ws = New-Object -ComObject WScript.Shell
$sc = $ws.CreateShortcut($lnk)
$sc.TargetPath = $exe
$sc.WorkingDirectory = $PSScriptRoot
$sc.Description = 'Uso de Claude y sesiones activas'
$sc.Save()
"Acceso directo creado: $lnk"
