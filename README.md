# Claude Mini Widget

Widget ligero para Windows que muestra, en una ventana pequeña siempre visible:

- El uso de tu plan de Claude: ventana de **5 horas** y **semanal**, con el tiempo que falta para cada reinicio.
- Las **sesiones activas de Claude Code** con su título y estado (trabajando, esperando permiso, lista, inactiva).

Además pone un ícono en la bandeja con el porcentaje de la ventana de 5 h: verde por debajo de 70 %, ámbar desde 70 % y rojo desde 90 %.

> **Proyecto no oficial.** No está afiliado, patrocinado ni respaldado por Anthropic. "Claude" es una marca de Anthropic.

## Requisitos

- Windows 10/11 con .NET Framework 4.8 (viene con Windows).
- Claude Code con sesión iniciada en el equipo (`~/.claude/.credentials.json`).

No hace falta instalar ningún SDK: se compila con el `csc.exe` que trae Windows.

## Compilar

```powershell
.\build.ps1
```

Genera `ClaudeMiniWidget.exe` junto al script. Cierra el widget antes de recompilar.

## Usar

```powershell
.\ClaudeMiniWidget.exe
```

- Arrastra la ventana desde cualquier punto y redimensiónala desde los bordes. Recuerda posición y tamaño.
- Clic en el ícono de la bandeja: mostrar u ocultar. Clic derecho: actualizar o salir.
- Para que arranque con Windows: `.\install-startup.ps1` (crea un acceso directo en la carpeta de Inicio).

### Sesiones activas (hooks de Claude Code)

La lista de sesiones se alimenta de hooks. Agrégalos a `~/.claude/settings.json`, cambiando la ruta por la de tu exe:

```json
{
  "hooks": {
    "SessionStart":     [{ "hooks": [{ "type": "command", "command": "\"C:/ruta/ClaudeMiniWidget.exe\" hook SessionStart", "timeout": 5 }] }],
    "PreToolUse":       [{ "matcher": "AskUserQuestion|ExitPlanMode", "hooks": [{ "type": "command", "command": "\"C:/ruta/ClaudeMiniWidget.exe\" hook PreToolUse", "timeout": 5 }] }],
    "UserPromptSubmit": [{ "hooks": [{ "type": "command", "command": "\"C:/ruta/ClaudeMiniWidget.exe\" hook UserPromptSubmit", "timeout": 5 }] }],
    "PostToolUse":      [{ "hooks": [{ "type": "command", "command": "\"C:/ruta/ClaudeMiniWidget.exe\" hook PostToolUse", "timeout": 5 }] }],
    "Notification":     [{ "hooks": [{ "type": "command", "command": "\"C:/ruta/ClaudeMiniWidget.exe\" hook Notification", "timeout": 5 }] }],
    "Stop":             [{ "hooks": [{ "type": "command", "command": "\"C:/ruta/ClaudeMiniWidget.exe\" hook Stop", "timeout": 5 }] }],
    "SessionEnd":       [{ "hooks": [{ "type": "command", "command": "\"C:/ruta/ClaudeMiniWidget.exe\" hook SessionEnd", "timeout": 5 }] }]
  }
}
```

Si ya tienes hooks en esos eventos, agrega estas entradas a la lista en vez de reemplazarla.

## Cómo funciona

- **Límites:** consulta cada 2 minutos el mismo endpoint que usa `/usage` en Claude Code, con el token que Claude Code guarda localmente. El token solo se envía a `api.anthropic.com`. El endpoint **no está documentado** y puede cambiar sin aviso.
- **Sesiones:** cada hook escribe un archivo pequeño en `~/.claude/mini-widget/sessions/`. El título se lee del historial de la sesión. Las sesiones sin actividad en 12 h se descartan.
- **Estado local:** posición de la ventana y último uso consultado en `~/.claude/mini-widget/`.

## Licencia

Código bajo licencia [MIT](LICENSE).

## Créditos

- Fuente [Inter](https://github.com/rsms/inter) (SIL Open Font License 1.1), incluida en `src/fonts/` con su licencia. La licencia MIT no aplica a las fuentes.
