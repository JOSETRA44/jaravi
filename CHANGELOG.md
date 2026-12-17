# Cambios

Las versiones publicadas se describen en las
[releases de GitHub](https://github.com/JOSETRA44/jaravi/releases). Este fichero
recoge lo que aún no se ha publicado.

## Sin publicar

### Linux y macOS de fábrica
- Los perfiles de `agents.json` pueden traer una línea de lanzamiento por
  sistema en un bloque `platforms` (claves `windows`, `linux`, `macos`, `unix`).
  Los perfiles de fábrica la traen para Linux y macOS: los demos usan
  `/bin/sh` y los CLIs de npm se lanzan por su nombre en el `PATH`. En Windows
  no cambia nada de lo que se lanza.
- Si ya tenías una copia de `agents.json` creada con una versión anterior,
  `jaravi doctor` lo detecta y propone `jaravi-mcp install --refresh-agents`
  (tu fichero queda como `agents.json.jaravi.bak`).

### Diagnóstico
- `doctor` y `agents` ya no dan por instalado un perfil `node <script.js>`
  cuyo script no existe (antes salía `ok` y fallaba al lanzar). `doctor`
  explica la causa de cada `MISS` y dice qué `agents.json` editar.
- Lanzar un perfil cuyo comando no existe da un mensaje que nombra el agente,
  el comando y el arreglo, en vez del error genérico del sistema que parecía
  un problema del directorio de trabajo.

### Correcciones
- Los códigos de salida del CLI (`run`, `await`, `status`) se deciden por el
  estado de la sesión. Un sub-agente detenido por su `--timeout`, por el
  detector de atascos o por un `kill` sale con `3`; antes podía salir con `0`
  (éxito) porque aún no tenía código de salida. `run` sin servidor que agota
  `--wait` y detiene la sesión también sale con `3` (antes `4`, que invitaba a
  hacer `await` de una sesión que ya no existía). Una sesión que espera entrada
  sale con `4` (antes `0`).
- Cancelar `jaravi-mcp run` (Ctrl+C, SIGTERM, SIGHUP) detiene el sub-agente y
  sus procesos hijos, y sale con `1` (`jaravi: cancelled.`). Antes seguían
  corriendo huérfanos.
- Una espera cancelada ya no se presenta como timeout. Antes, cuando un cliente
  MCP cancelaba `run_agent`, la tool seguía en bucle hasta `maxWaitSec`,
  devolvía `timedOut: true` y dejaba corriendo al sub-agente que debía detener.
- En Linux y macOS, si `~/.config` no existía, la configuración (`agents.json`,
  `hub.json`, `hub.db`) se escribía en una carpeta `jaravi/` dentro del
  directorio desde el que se lanzaba Jaravi. Ahora va siempre a
  `~/.config/jaravi/` (o `$XDG_CONFIG_HOME/jaravi/`).
