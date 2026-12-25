# Cambios

Las versiones publicadas se describen en las
[releases de GitHub](https://github.com/JOSETRA44/jaravi/releases). Este fichero
recoge lo que aún no se ha publicado.

## Sin publicar

### Dependencias
- El SDK de MCP sale de preview: `ModelContextProtocol.AspNetCore`
  `2.0.0-preview.1` → `2.4.1`, la última estable que aún publica `net8.0` (la
  2.5.0 solo publica `net10.0`/`net11.0`). Las tools, sus anotaciones, el
  progreso y los transportes stdio y HTTP no cambian. El SDK estable dejó de
  omitir los campos `null` en los resultados de las tools; Jaravi los sigue
  omitiendo, así que la respuesta que lee un cliente es la misma de antes.
  `tools/list` sale ahora en orden de declaración y ya no lleva los campos
  experimentales `cacheScope`/`ttlMs` del preview.

### Integración continua
- El CI corre también en macOS (job `macos`, runner de GitHub con Apple
  silicon): restaura en modo bloqueado, compila, ejecuta las dos suites y
  empaqueta la herramienta, la instala desde cero y la arranca, igual que en
  Linux. Hasta ahora macOS solo se había razonado, no ejecutado.
- Dos tests nuevos solo para macOS: el Scope Gate trata como el mismo
  directorio dos rutas que solo difieren en mayúsculas (el sistema de ficheros
  por defecto también), y un proceso en segundo plano que Jaravi no puede
  encontrar se avisa en el log como posiblemente vivo, en vez de callarse.

### Diagnóstico y skill
- `doctor` pone una línea `Fix:` con el comando o el archivo y la clave exactos
  bajo cada problema o aviso, y `doctor --json` añade `findings` (`code`,
  `severity`, `subject`, `message`, `fix`), `warnings` y un `fix` por perfil.
  Los campos existentes y los códigos de salida no cambian: solo los hallazgos
  `problem` (registro ausente o inválido, directorio fuera del Scope Gate)
  hacen que salga con 1.
- La skill `jaravi-orchestrator` empieza por un enrutador según la intención,
  sigue con un bucle de trabajo que dice cuándo parar y preguntar, y fija un
  contrato numerado (C1–C12) cuyas citas comprueba `SkillContractTests`. Se
  corrigen dos datos obsoletos: `workdir` no es obligatorio, y la lista de
  clientes registrables es la de `jaravi-mcp install`.

### Correcciones
- `doctor --json` con un `agents.json` que no es JSON válido ya devuelve el
  informe, con el hallazgo `agents-file-invalid` y su arreglo. Antes salía con
  1 dejando la salida estándar vacía y una sola línea en stderr.
- `doctor` ya no propone `install --refresh-agents` cuando el registro en uso
  viene de `JARAVI_AGENTS` o del directorio de trabajo: ese comando reescribe la
  copia de usuario, y la diferencia seguía ahí después de ejecutarlo.
- Cancelar una llamada desde un cliente MCP ya detiene al sub-agente también en
  el camino por defecto (cliente → `jaravi-mcp` por stdio → hub). El hub atiende
  cada petición HTTP por separado, así que el `notifications/cancelled` que el
  relay reenviaba nunca llegaba a la llamada en curso, y el sub-agente seguía
  corriendo. Ahora el relay aborta la petición HTTP de esa llamada, el hub lo
  ve y `run_agent` mata la sesión. Las demás llamadas en curso no se tocan, y
  la llamada cancelada no recibe respuesta, como pide el spec.
- En macOS, `$XDG_CONFIG_HOME` se ignoraba: la configuración iba siempre a
  `~/Library/Application Support/jaravi/`, aunque el README prometía
  `$XDG_CONFIG_HOME/jaravi/` (lo detectó el CI de macOS). Ahora, si la variable
  está definida y es una ruta absoluta, manda en macOS igual que en Linux. Sin
  la variable, macOS sigue en `~/Library/Application Support/jaravi/`, la
  carpeta donde ya escribe la 0.13.0; no se mueve nada. Linux y Windows no
  cambian. Quien defina `XDG_CONFIG_HOME` en una Mac con config previa debe
  copiar su `agents.json` a la carpeta nueva.

## 0.13.0 — 2026-12-17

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
- Un proceso que el sub-agente deja en segundo plano ya no mantiene abierta su
  sesión. Antes, si heredaba su salida, la sesión no terminaba hasta que ese
  proceso acababa (indefinidamente con un servidor de desarrollo) y una sesión
  matada no liberaba sus reservas de rutas. Ahora Jaravi espera como mucho 2 s
  tras la salida del sub-agente.
- En Linux, matar una sesión (timeout, atasco, `kill`) detiene también los
  procesos que el sub-agente dejó lanzados aunque ya no cuelguen de él; antes
  sobrevivían al kill del árbol. Lo mismo con los que bloquean el final de una
  sesión. En Windows y macOS la sesión termina, pero esos procesos pueden seguir
  vivos.
- `Engine:DefaultTimeoutSeconds` ya se respeta. Estaba documentado pero las
  tools MCP y el CLI enviaban siempre 1800. Ahora, si no se pasa `timeoutSec` o
  `--timeout`, manda la configuración (1800 por defecto).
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
  directorio desde el que se lanzaba Jaravi. Ahora va siempre a la carpeta de
  configuración del sistema (en Linux `~/.config/jaravi/` o
  `$XDG_CONFIG_HOME/jaravi/`; en macOS `~/Library/Application Support/jaravi/`,
  y `$XDG_CONFIG_HOME` no se respetaba hasta la siguiente versión).
