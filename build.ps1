# Compila ClaudeMiniWidget.exe con el compilador de .NET Framework 4.8 que trae Windows.
# Cierra el widget antes de compilar. Los hooks de Claude Code ejecutan el exe a menudo,
# asi que se compila a un archivo temporal y se reemplaza con reintentos.
$ErrorActionPreference = 'Stop'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
Set-Location $PSScriptRoot
& $csc /nologo /target:winexe /optimize+ /codepage:65001 /out:ClaudeMiniWidget.new.exe `
    /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    /resource:src\fonts\Inter-Regular.ttf,Inter-Regular.ttf `
    /resource:src\fonts\Inter-SemiBold.ttf,Inter-SemiBold.ttf `
    src\Widget.cs
if ($LASTEXITCODE -ne 0) { throw "Compilacion fallida" }

for ($i = 1; $i -le 20; $i++) {
    try { Move-Item ClaudeMiniWidget.new.exe ClaudeMiniWidget.exe -Force; break }
    catch { if ($i -eq 20) { throw "El exe sigue en uso; cierra el widget y reintenta" }; Start-Sleep -Milliseconds 300 }
}
"OK: $PSScriptRoot\ClaudeMiniWidget.exe"
