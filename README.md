<img width="1600" height="534" alt="101293" src="https://github.com/user-attachments/assets/277f9cab-21ae-4704-931d-f9aff342a6a6" />
<p align="center">
  <a href="https://www.nuget.org/packages/Jaravi.McpServer">
    <img src="https://img.shields.io/nuget/v/Jaravi.McpServer?style=flat-square&logo=nuget&logoColor=white" alt="NuGet">
  </a>
  <a href="https://github.com/JOSETRA44/jaravi/actions/workflows/ci.yml">
    <img src="https://github.com/JOSETRA44/jaravi/actions/workflows/ci.yml/badge.svg?branch=main" alt="CI">
  </a>
  <img src="https://img.shields.io/badge/.NET-8-512BD4?style=flat-square&logo=dotnet&logoColor=white" alt=".NET 8">
  <img src="https://img.shields.io/badge/MCP-Server-2563EB?style=flat-square" alt="MCP Server">
  <a href="https://github.com/JOSETRA44/jaravi/blob/main/LICENSE">
    <img src="https://img.shields.io/github/license/JOSETRA44/jaravi?style=flat-square" alt="License">
  </a>
  <a href="https://github.com/JOSETRA44/jaravi/commits/main">
    <img src="https://img.shields.io/github/last-commit/JOSETRA44/jaravi?style=flat-square" alt="Last Commit">
  </a>
</p>

# Jaravi: agentes de código como subagentes, con solo el resumen de vuelta

Jaravi es una herramienta de línea de comandos y un servidor MCP, escrita en
C#/.NET, que lanza agentes de código (Claude Code, Codex, OpenCode, Gemini CLI,
Qwen Code, GitHub Copilot CLI y otros) como subagentes en tu máquina. Cuando
terminan, te devuelve un resumen corto de cada ejecución (código de salida,
duración, errores y últimas líneas) en lugar de toda su salida.

**Para quién es:** para quien ya trabaja con un agente de código y quiere que
ese agente reparta tareas entre otros agentes (auditar, migrar, revisar,
trabajar en paralelo) sin llenar su ventana de contexto con la salida completa
de cada uno. También se puede usar directamente desde la terminal.

**Instalación** (necesita el SDK de .NET 8 o posterior, que trae `dotnet tool`):

```bash
dotnet tool install -g Jaravi.McpServer   # instala el comando jaravi-mcp
jaravi-mcp install                        # lo registra en tus clientes MCP y crea el alias jaravi
jaravi run --agent codex --task "audita src/ y lista los fallos"
```

**Plataformas:** Windows, Linux y macOS. Los perfiles de fábrica traen la línea
de lanzamiento de cada sistema y Jaravi elige la que toca al cargar
`agents.json`, así que no hay que editar nada para empezar. El CI compila y
ejecuta los tests en Windows, Linux y macOS (runner de GitHub con Apple
silicon) en cada cambio; en Linux y macOS también empaqueta la herramienta, la
instala desde cero y la arranca. Límites: ningún CI usa CLIs de agentes reales
(Claude Code, Codex…), solo procesos de prueba, y Jaravi no
sabe encontrar ni detener lo que un sub-agente deja en segundo plano (solo en
Linux; ver [Garantías anti-colapso](#garantías-anti-colapso)). Detalles en
[Diferencias por plataforma](#diferencias-por-plataforma).

**In English:** Jaravi is a .NET command-line tool and MCP server that runs
coding agents (Claude Code, Codex, OpenCode, Gemini CLI, Qwen Code, GitHub
Copilot CLI) as sub-agents and hands back a short summary of each run instead
of its full output, so the orchestrating agent keeps its context window small.
Install it with `dotnet tool install -g Jaravi.McpServer`.

Creado por **José Gabriel Huanaco Muñoz** ([@JOSETRA44](https://github.com/JOSETRA44)) · Licencia MIT

📖 **[Documentación completa](https://josetra44.github.io/jaravi/)** — conceptos,
referencia del CLI y de las tools, API REST y notas de ingeniería.

---

## El problema

Un sub-agente que audita un repositorio produce entre mil y cincuenta mil líneas
para llegar a tres hallazgos. Si esas líneas viajan al contexto del agente que
orquesta, la ventana se agota antes que la tarea.

La respuesta habitual es pedirle al modelo, por prompt, que no lea demasiado. Eso
funciona hasta que deja de funcionar. Jaravi lo resuelve **estructuralmente**: el
tope vive en el servidor, y ninguna llamada puede devolver más de 500 líneas por
mucho que quien llame insista.

```
1 284 líneas  ──►  [ Scope Gate · sanitizador ANSI · ring buffer · tope 500 ]  ──►  12 líneas
   sub-agente                        Jaravi.Engine                              tu contexto
```

## Instalación

```bash
dotnet tool install -g Jaravi.McpServer   # deja el comando jaravi-mcp
jaravi-mcp install                        # se registra en tus CLIs y añade el alias 'jaravi'
jaravi doctor                             # ya puedes usar el nombre corto
```

`install` toca tres superficies, y las tres hacen falta por razones distintas:

1. **La config MCP de cada cliente instalado** —Claude Code, Codex, OpenCode,
   Gemini, Qwen, Copilot— con el esquema exacto de cada uno y sin borrar los
   servidores que ya tuvieras. Esto arregla la **próxima** sesión.
2. **Los ficheros de instrucciones** que esos agentes leen al arrancar
   (`AGENTS.md`, `CLAUDE.md`, `GEMINI.md`…), en un bloque entre marcadores. Esto
   es lo que rescata la sesión **actual**.
3. **El alias `jaravi`**, porque es el nombre que un agente prueba primero.

| Opción | Efecto |
|---|---|
| `--dry-run` | Enseña qué tocaría sin escribir un byte |
| `--scope project` | Limita los cambios a este repositorio |
| `--refresh-agents` | Toma el `agents.json` de esta versión; el tuyo queda como `.bak` |
| `uninstall` | Revierte las dos superficies por completo |

Cada fichero modificado deja un `.jaravi.bak` al lado.

> **En Windows el alias se instala dos veces, a propósito.** Un `.cmd` solo es un
> comando para cmd.exe y PowerShell. La shell en la que un agente escribe suele
> ser Git Bash, que resuelve el `PATH` por reglas POSIX y no encuentra un `.cmd`
> por su nombre desnudo. Así que `install` escribe también un script sin
> extensión al lado, y `jaravi` funciona en las tres shells.

### Instalación manual

```bash
dotnet pack Jaravi.McpServer -c Release -o nupkg
dotnet tool install -g Jaravi.McpServer --add-source ./nupkg
```

Registro manual en un cliente MCP, sin rutas absolutas:

```json
{ "mcpServers": { "jaravi": { "type": "stdio", "command": "jaravi-mcp", "args": ["--stdio"] } } }
```

## Empieza aquí

Nada de esto necesita registro MCP, reinicio ni servidor corriendo.

```bash
jaravi doctor                                   # ¿está usable aquí?
jaravi agents                                   # qué CLIs hay instalados
jaravi run --agent codex --task "audita src/"   # delega y recoge un resumen
```

```text
session 7f3a2c · codex · C:\src\api
✔ exit 0 · 47 s · 1 284 líneas absorbidas · 12 devueltas

3 hallazgos
· src/api/auth.ts:88     token sin expiración
· src/api/users.ts:142   SQL concatenado
· src/api/index.ts:12    CORS abierto a *
```

Las 1 284 líneas siguen ahí —en el ring buffer de la sesión, y enteras en el
Control Center—. Simplemente no se te imponen.

### Desde un cliente MCP

Dos argumentos bastan; todo lo demás tiene valor por defecto.

```text
run_agent(agent: "codex", task: "audita src/api y lista los fallos")
```

`agent` es el id del perfil que devuelve `list_agents`. `workdir` toma por
defecto el directorio del servidor y se valida igual contra el Scope Gate.
`profile` se acepta como alias de `agent`.

### Trabajo largo o en paralelo

`run` bloquea, y bloquear mucho es mala idea dentro de un cliente MCP. Para
tareas de minutos, levanta un servidor y separa el lanzamiento de la recogida:

```bash
jaravi-mcp --http &                                        # sostiene las sesiones
ID=$(jaravi spawn --agent opencode --task "migra los tests" --quiet)
jaravi await "$ID" --wait 600
jaravi logs "$ID" --tail 40 --grep "error|fail"
```

> **Los comandos se adjuntan a un Jaravi que ya esté corriendo.** Si hay una
> instancia viva —la de tu cliente MCP incluida—, el CLI la conduce: las sesiones
> que lances desde la shell son **las mismas** que ve el agente jefe por
> `list_sessions` y el usuario en el Control Center. Si no hay ninguna, `run`
> levanta un motor privado que dura lo que dura el comando.

### Encadenar sin leer el intermedio

El motor inyecta un extracto acotado del resultado previo en el task del
siguiente; el intermedio no pasa nunca por quien orquesta.

```bash
ID=$(jaravi spawn --agent codex --task "audita src/api" --quiet)
jaravi await "$ID"
jaravi run --agent claude --task "arregla lo que encontró" --input-from "$ID"
```

`--input-kind summary|tail|errors` (por defecto `summary`, que es el acotado),
`--input-tail N`, `--input-grep RE`. Y `--claims "src/Auth/**"` con
`--on-conflict reject|queue` reserva rutas en exclusiva para que dos sesiones en
paralelo no se pisen.

## Equipos de agentes (de cualquier proveedor)

Delegar manda trabajo y espera. Un **equipo** hace que agentes de distintos
proveedores trabajen *juntos*: cada miembro sabe quién lidera y quiénes son sus
compañeros, se hablan directamente sin que nadie haga de intermediario,
comparten tablero de tareas (dependencias, leases de rutas) y decisiones, y se
revisan entre ellos (implementar → revisar → corregir, con escalado al líder).

```text
team_create(name: "parser", as: "lead", objective: "reescribir el parser")
team_spawn(agent: "gemini", name: "impl", role: "implementer", task: "…")
team_spawn(agent: "claude", name: "rev", role: "reviewer", task: "revisa lo que te asignen")
task_create(title: "Tokenizer", owner: "impl", verifier: "role:reviewer")
```

**Recibido no es lo mismo que guardado.** Cada mensaje lleva un recibo por
destinatario:

- *delivered*: ya está en su contexto, como turno nuevo de una sesión viva o vía hook;
- *queued*: está a mitad de turno y lo recibe al terminarlo;
- *stored*: solo lo verá si revisa su inbox.

Las sesiones vivas usan el protocolo nativo de cada agente: ACP para Gemini,
Antigravity, OpenCode, Copilot y Qwen; stream-json para Claude; app-server
para Codex.

**Agentes arrancados por fuera** se unen desde su propia terminal, totalmente
interactivos:

```bash
jaravi team launch parser --as alice --role tester -- claude
```

Todo vive en un **hub por usuario** que arranca solo (`jaravi hub status`): un
mismo mundo para todos los agentes y clientes, que sobrevive a reiniciarlos.
Detalle en [`jaravi-docs/Jaravi Teams.md`](jaravi-docs/Jaravi%20Teams.md).

## Códigos de salida

Único canal estructurado que un llamador de shell tiene siempre.

| Código | Significado |
|---|---|
| `0` | Terminó bien: el sub-agente salió con 0 |
| `1` | Error de Jaravi (perfil, Scope Gate, config, transporte) |
| `2` | Uso incorrecto |
| `3` | No terminó bien: el sub-agente salió con código distinto de 0, o lo detuvo Jaravi (su `--timeout`, el detector de atascos, un `kill`, o `run` sin servidor al agotar `--wait`) |
| `4` | **No ha terminado** (sigue corriendo o espera entrada) — no es un fallo; recógelo con `jaravi await <id>` |

La separación entre `3` y `4` es deliberada: *«no ha terminado»* no es *«ha
fallado»*, y confundirlos es el malentendido más caro sobre este sistema. Añade
`--json` a cualquier comando para salida parseable; el código de salida es el
mismo en ambos formatos, y el campo `state` dice qué pasó (`Completed`,
`Failed`, `Killed`…).

Un sub-agente detenido nunca sale con `0`. Antes, uno que mataba su propio
`--timeout` podía salir con `0`, porque en ese instante aún no tenía código de
salida y la falta de código se leía como éxito.

Cancelar un comando (Ctrl+C, o SIGTERM/SIGHUP, que es lo que envía un agente
padre al agotar su timeout) detiene también al sub-agente que lanzó en modo
standalone y a todos sus procesos hijos, y sale con `1` y `jaravi: cancelled.`.
Una segunda señal fuerza la salida inmediata. Si el comando estaba conectado a
un servidor, la sesión sigue en el servidor: consúltala con `jaravi sessions` o
detenla con `jaravi kill <id>`.

## Tools MCP

Once tools de sesiones, todas anotadas: seis son de solo lectura y una sola es destructiva,
así que cualquier cliente sabe sin preguntar cuáles son seguras.

| Tool | Qué hace |
|---|---|
| `list_agents` | Los perfiles disponibles. Empieza por aquí. |
| `reload_agents` | Re-lee `agents.json` en vivo, sin reiniciar |
| `spawn_agent` | Lanza y devuelve el `sessionId` al instante |
| `run_agent` | Spawn + await + summary en una sola llamada |
| `send_input` | Escribe en el stdin del sub-agente |
| `get_status` | Estado compacto: fase, uptime, exit code, últimas líneas |
| `list_sessions` | Todas las sesiones y su estado, incluida la cola |
| `read_output` | Output acotado, con `tail`, `grep` y `sinceSeq` |
| `await_session` | Bloquea hasta estado terminal, reportando progreso |
| `get_summary` | Digest: exit code, duración y errores extraídos |
| `kill_agent` | Mata el árbol de procesos completo |

Y trece de equipo:

| Tool | Qué hace |
|---|---|
| `team_create` / `team_join` | Crear o unirse a un equipo. Devuelve el *charter* con el líder, los compañeros y cómo alcanzarlos |
| `team_spawn` | Incorpora un agente instalado como miembro vivo |
| `team_status` | Digest acotado: presencia, tablero, decisiones, recibos |
| `team_send` / `team_ask` / `team_inbox` | Mensajes directos con recibo; pregunta y espera; bandeja con ack |
| `task_create` / `task_claim` / `task_update` / `task_complete` | Tablero con dependencias, leases y revisión |
| `decision_record` / `lease_paths` | Decisiones heredables; arriendo de rutas |

`read_output` tiene un **tope duro de 500 líneas del lado del servidor**
(`Engine:MaxReadLines`). Pedir 50 000 devuelve 500: el límite no depende de que
quien llama se porte bien.

**Más allá de las tools**, de las seis superficies del protocolo MCP, Jaravi
cubre cinco. Dos recursos (`jaravi://agents`, `jaravi://sessions`) más tres
plantillas por sesión; dos prompts (`delegate_task`, `audit_then_fix`); progreso
real cada 5 s en las llamadas que esperan; y cancelación limpia que mata el árbol
antes de propagarse. *Sampling* se descartó a propósito: delegaría en el cliente
exactamente la parte que Jaravi existe para no delegar.

## Sub-agentes soportados

11 perfiles de fábrica: `claude`, `codex`, `opencode`, `gemini`, `qwen`,
`copilot`, `deepcode`, `mimo`, `antigravity`, más dos demos (`echo-demo`,
`flood-demo`). La matriz con el estado de verificación de cada uno está en la
[documentación](https://josetra44.github.io/jaravi/docs/agentes).

**Patrón universal:** casi todo CLI de agente moderno es un paquete npm con modo
one-shot (`-p` / `run`) y un flag de auto-aprobación, y se lanza con
`closeStdin: true`. Cómo se invoca depende del sistema:

- **Windows:** vía `node <entry.js>`, no el shim `.cmd` de npm, que pasa por
  cmd.exe y destroza los argumentos multilínea.
- **Linux y macOS:** por su nombre (`codex`, `gemini`…), tal como npm lo deja
  en el `PATH`. Allí el lanzador de npm es un enlace a un script con *shebang*
  y recibe los argumentos tal cual, saltos de línea incluidos.

### Diferencias por plataforma

Cada perfil tiene una línea de lanzamiento base (`command` y `args`, que en los
perfiles de fábrica es la de Windows) y, si hace falta, un bloque `platforms`
con lo que cambia en otros sistemas:

```jsonc
{
  "id": "codex",
  "command": "node",
  "args": ["{npmRoot}\\@openai\\codex\\bin\\codex.js", "exec", "{task}"],
  "platforms": {
    "unix": { "command": "codex", "args": ["exec", "{task}"],
              "live": { "args": ["app-server"] } }
  },
  "unattendedArgs": ["--full-auto"]
}
```

- Claves válidas: `windows`, `linux`, `macos` y `unix` (Linux y macOS). Gana la
  más específica: en una Mac, `macos` antes que `unix`. Si ninguna encaja, se
  usa la línea base.
- Solo cambian `command`, `args` y el `command`/`args` del bloque `live`. Los
  flags (`unattendedArgs`), el entorno y los timeouts son del agente, no del
  sistema, y se comparten.
- Una clave mal escrita (`"linx"`) hace fallar la carga con un mensaje que nombra
  el perfil, en vez de ignorarse sin avisar.
- Para ajustar un perfil a tu máquina, edita su entrada para tu sistema en tu
  `agents.json` (ver [Configuración](#configuración)) y llama a `reload_agents`
  o vuelve a ejecutar el comando.

Qué hacen los perfiles de fábrica en Linux y macOS: los dos demos usan
`/bin/sh`; `antigravity` usa `agy` y `opencode` usa `opencode`; el resto, el
nombre del comando que instala su paquete npm. `claude` es igual en los tres
sistemas.

**Qué está probado en cada sistema** (CI en cada cambio, ver
[Desarrollo](#desarrollo)):

| | Windows | Linux | macOS |
|---|---|---|---|
| Compila y pasa las dos suites de tests | sí | sí | sí |
| Dashboard (WPF) | sí | no aplica | no aplica |
| Paquete instalado desde cero y arrancado | solo instala, al publicar | sí | sí |
| Procesos reales de prueba (spawn, timeout, kill del árbol, salida masiva) | `cmd.exe` | `/bin/sh` | `/bin/sh` |
| Detener lo que el sub-agente dejó en segundo plano | no | sí | no |
| CLIs de agentes reales (Claude Code, Codex…) | no automatizado | no automatizado | no automatizado |

- **Procesos huérfanos.** Si un sub-agente lanza algo en segundo plano y luego
  sale o lo matan, esa sesión termina igual (espera como mucho 2 s a su salida)
  y libera sus reservas de rutas. Pero solo en Linux Jaravi encuentra ese
  proceso y lo detiene; en Windows y macOS puede seguir vivo, y el log de la
  sesión lo dice (`may still be running`). En macOS lo comprueba un test.
- **Mayúsculas en rutas.** El Scope Gate compara sin distinguirlas en Windows y
  macOS, porque su sistema de ficheros por defecto tampoco las distingue; en un
  volumen APFS sensible a mayúsculas se compararía con demasiada holgura. En
  Linux se distinguen.
- **Lo que no cubre el CI de macOS:** los CLIs de agentes reales (necesitan
  cuentas y claves), el arranque automático del hub detrás de un terminal que se
  cierra, y las versiones de macOS distintas de la del runner de GitHub.

`jaravi doctor` dice qué perfiles pueden arrancar en esta máquina. Para cada uno
que no puede, explica por qué: el comando no está en el `PATH`, la ruta no
existe, o el intérprete (`node`) está pero el script que ejecutaría no. También
dice qué `agents.json` está en uso. Si tu copia se creó con una versión anterior
y sus perfiles difieren de los de fábrica, `doctor` lo detecta y propone
`jaravi-mcp install --refresh-agents`, que guarda tu fichero como `.bak`. Esa
propuesta solo aparece para tu copia de usuario; si el registro viene de
`JARAVI_AGENTS` o del directorio de trabajo, `doctor` te dice qué fusionar.

Cada problema o aviso de `doctor` lleva debajo una línea `Fix:` con el comando
o el archivo y la clave exactos, y `doctor --json` devuelve lo mismo en
`findings` (`code`, `severity`, `subject`, `message`, `fix`). Solo los hallazgos
`problem` hacen que salga con `1`; los `warning` (un CLI que no tienes, un
cliente sin registrar, un registro distinto del de fábrica) no.

### Añadir uno nuevo

Una entrada declarativa en `agents.json`, sin tocar código:

```jsonc
{
  "id": "mi-cli",
  "command": "{npmRoot}/mi-cli/bin/mi-cli.exe",  // {home} {appData} {localAppData} {npmRoot}
  "args": ["run", "{task}"],                     // {task} {workdir}
  "unattendedArgs": ["--yes"],                   // inyectados si unattended=true
  "env": { "CI": "true" },
  "closeStdin": true,                            // CLIs one-shot que leen stdin hasta EOF
  "io": "pipe"                                   // "pty" reservado para ConPTY (post-MVP)
}
```

Luego `reload_agents` lo activa en vivo — sin reiniciar el servidor, que en modo
stdio mataría la conexión del agente jefe. Un fichero mal formado se rechaza y el
catálogo activo sobrevive intacto. Los placeholders de ruta se expanden al cargar,
así que el registro es portable entre máquinas. Si el CLI se lanza distinto en
Linux o macOS, añade un bloque `platforms` (ver
[Diferencias por plataforma](#diferencias-por-plataforma)).

## Arquitectura

Clean Architecture con cuatro proyectos. Las dependencias apuntan siempre hacia
adentro: el dominio no sabe que existe Kestrel, y el motor no sabe que existe MCP.

```
Agente jefe   ──  MCP (stdio o Streamable HTTP)  ──►  Jaravi.McpServer (Kestrel)
Control Center ──  WS /ws/events + REST /api     ──►         │
                                                      Jaravi.Engine  ──► sub-procesos
                                                             │
                                                        Jaravi.Core
```

| Proyecto | Rol |
|---|---|
| `Jaravi.Core` | Dominio puro: modelos, eventos, puertos. Cero dependencias. |
| `Jaravi.Engine` | El motor: procesos (pipe I/O), SessionManager, event bus, ring buffer, ClaimRegistry, Scope Gate, sanitizador ANSI. |
| `Jaravi.McpServer` | Host headless: tools MCP, recursos, prompts, **CLI de shell**, WebSocket de telemetría, REST y el Control Center embebido. |
| `Jaravi.Dashboard` | GUI WPF (MVVM) observadora; solo consume HTTP y WebSocket. |
| `Jaravi.Engine.Tests` | xUnit: tests del motor, incluidos E2E contra procesos reales. |
| `Jaravi.McpServer.Tests` | xUnit: tests de contrato sobre la superficie publicada y sobre el CLI. |

## Modos de operación

`jaravi-mcp` decide su modo antes de arrancar ASP.NET:

| Invocación | Modo | Por qué |
|---|---|---|
| `--help` / `--version` | ninguno | responde y sale |
| un verbo (`run`, `agents`…) | CLI | ni MCP ni servidor web |
| `--stdio` | stdio forzado | para configs de clientes MCP |
| `--http` | HTTP forzado | para el Control Center y scripting REST |
| sin nada | **auto** | `stdin` es pipe → stdio; es terminal → HTTP |

**stdout es sagrado en todos los modos:** solo lleva JSON-RPC. Todo log va a
stderr, y en stdio se silencia el ruido del framework. Apuntar cualquier cliente
MCP al ejecutable desnudo funciona a la primera.

En stdio, Kestrel sigue sirviendo WebSocket y REST — eso es lo que permite que el
CLI se adjunte a la instancia que lanzó tu cliente MCP.

### Endpoints

| Ruta | Propósito |
|---|---|
| `GET /mcp` | Endpoint MCP (modo HTTP) |
| `WS /ws/events` | Eventos: `sessionStarted`, `sessionStateChanged`, `logBatchEmitted`, `sessionExited` |
| `GET /api/agents`, `/api/sessions`, `/api/sessions/{id}` | Consulta |
| `GET /api/sessions/{id}/logs`, `/api/sessions/{id}/summary` | Output paginado y digest |
| `POST /api/sessions`, `/api/sessions/{id}/kill`, `/api/sessions/{id}/input` | Control |
| `GET /api/instances` | Instancias vivas (poda los PID muertos) |
| `GET /healthz` · `GET /readyz` | Liveness · readiness (este último toca el motor) |
| `GET /` | Control Center embebido |
| `GET /swagger` | OpenAPI, para guionizar sin lidiar con JSON-RPC |

> `/healthz` responde desde un literal y sigue en 200 aunque el motor esté
> bloqueado, así que no sirve para decidir si una instancia es usable. `/readyz`
> resuelve el registro y el gestor de sesiones: un 200 ahí significa que el motor
> responde. Es lo que sondea el CLI antes de adjuntarse.

### Control Center

Al arrancar, Kestrel sirve un Control Center web en la raíz — embebido en el
ejecutable, sin wwwroot en disco, sin build step. Muestra en vivo las tarjetas de
sesión con estado, tiempo, tokens, líneas y exit code; un panel de locks con qué
rutas tiene reclamadas cada sesión y quién está en cola detrás; y una consola de
logs por sesión. Permite spawn y kill desde el navegador.

Empuja por el WebSocket `/ws/events`, cuyo bus con *drop-oldest* garantiza que
una pestaña lenta jamás frene al motor. El banner de arranque va a **stderr** con
la URL exacta, que es crítico cuando el puerto cae a uno efímero:

```
  ===== Jaravi Control Center =====
    open:  http://localhost:5210
    repo:  C:\Users\USER\source
  ================================
```

## Garantías anti-colapso

- **Scope Gate**: el `workdir` se valida contra `Engine:AllowedRoots` antes de
  arrancar el proceso. La comprobación es consciente de segmentos: `C:\src\app`
  no es ancestro de `C:\src\application`.
- **Ring buffer** de 10 000 líneas por sesión + tope duro de lectura de 500.
- **Deadline duro** por sesión (`Engine:DefaultTimeoutSeconds`, o `timeoutSec` /
  `--timeout` si se pasa) con `Kill(entireProcessTree: true)`.
- **Lo que el sub-agente deja en segundo plano no bloquea su sesión.** Cuando el
  sub-agente sale, Jaravi espera como mucho 2 s a que se cierre su salida; si un
  proceso que dejó lanzado la mantiene abierta, la sesión termina igual. En
  Linux, además, Jaravi encuentra esos procesos (aunque ya no cuelguen del
  sub-agente) y los detiene, igual que al matar la sesión. En Windows y macOS
  todavía no sabe encontrarlos: la sesión termina, pero ese proceso puede seguir
  vivo, y el log de la sesión lo avisa (`may still be running`). Lo hace por la
  etiqueta de entorno de `/proc`, que macOS y Windows no tienen.
- **Logs sanitizados** sin secuencias ANSI, para que lo almacenado sea texto
  determinista y comparable.
- **Nada corre invisible**: toda sesión es listable, inspeccionable y matable.

Lo que Jaravi **no** garantiza: los sub-agentes editan de verdad, con la
auto-aprobación de su propia CLI y las credenciales que el usuario ya tenía.
Jaravi acota *dónde* pueden escribir, no *qué* escriben. Trata sus ediciones como
las tuyas: acotadas al workdir que pasaste, y revisables después.

## Configuración

```text
%APPDATA%\jaravi\                       (Windows)
~/.config/jaravi/                       (Linux)
~/Library/Application Support/jaravi/   (macOS)
$XDG_CONFIG_HOME/jaravi/                (Linux y macOS, si la variable está definida y es una ruta absoluta; en Windows se ignora)
  ├── agents.json        perfiles de sub-agente
  ├── appsettings.json   límites del motor y Scope Gate
  └── instances/<pid>.json
```

| Clave de `appsettings.json` | Por defecto | Qué hace |
|---|---|---|
| `Engine:AllowedRoots` | el repositorio actual | Lista blanca del Scope Gate |
| `Engine:MaxConcurrentSessions` | `8` | Procesos hijos vivos a la vez |
| `Engine:MaxReadLines` | `500` | Tope duro de `read_output` |
| `Engine:LogBufferCapacity` | `10000` | Ring buffer por sesión |
| `Engine:DefaultTimeoutSeconds` | `1800` | Deadline de cada sesión a la que no se le pasa uno (`timeoutSec` en las tools, `--timeout` en el CLI) |

| Variable de entorno | Efecto |
|---|---|
| `JARAVI_URL` | Dirección a la que bindear. Gana a `ASPNETCORE_URLS` y a `Urls` |
| `JARAVI_AGENTS` | Ruta a un `agents.json` concreto |
| `JARAVI_NPM_ROOT` | Fija la raíz global de npm y evita sondearla (útil donde npm es lento) |

En Linux y macOS la carpeta se crea aunque su padre no exista todavía. Antes, en
ese caso, Jaravi escribía su configuración en una carpeta `jaravi/` dentro del
directorio desde el que se lanzaba. En macOS el defecto no es `~/.config`: es
`~/Library/Application Support/jaravi/`, donde ya escribía la 0.13.0, y no se
mueve; solo `$XDG_CONFIG_HOME` lo cambia. Si lo defines en una Mac después de
haber usado Jaravi, copia tu `agents.json` a la carpeta nueva.

Si el puerto está ocupado, el servidor cae a uno efímero y lo anuncia en el
banner de stderr y en `/api/instances`, en vez de fallar. Eso permite instancias
concurrentes, una por repositorio.

## Desarrollo

```bash
dotnet build jaravi.sln                        # la solución entera (en Windows)
dotnet test Jaravi.Engine.Tests                # motor
dotnet test Jaravi.McpServer.Tests             # servidor MCP y CLI
dotnet run --project Jaravi.McpServer          # modo HTTP: /mcp y Control Center en :5210
dotnet run --project Jaravi.Dashboard          # GUI observadora (WPF, solo Windows)
```

En Linux y macOS, compila y prueba los dos proyectos de tests en vez de la
solución: el Dashboard es WPF y solo compila para Windows. Los tests que
dependen de `cmd.exe` o de rutas con letra de unidad salen como *skipped* fuera
de Windows; los que dependen de `/proc` solo corren en Linux, y los propios de
macOS (sistema de ficheros por defecto, aviso de procesos que no se pueden
detener) solo en macOS. El resto usa `/bin/sh` como proceso hijo. Cada *skip*
dice su motivo en el informe de tests.

**Integración continua.** [`ci.yml`](.github/workflows/ci.yml) corre en cada
push y pull request: en Windows compila la solución entera y ejecuta todos los
tests; en Linux y en macOS (job `macos`, runner con Apple silicon) ejecuta las
mismas suites y además empaqueta la herramienta, la instala y la arranca. Las restauraciones usan los `packages.lock.json`
(`--locked-mode`), y `Directory.Build.props` hace que una vulnerabilidad alta o
crítica en cualquier dependencia, directa o transitiva, rompa el build. Si
cambias un `PackageReference`, ejecuta `dotnet restore` y commitea los lock
files.

El sitio público (`docs/`) se construye aparte; ver `docs/site/README.md`.

### La skill del orquestador

`.claude/skills/jaravi-orchestrator` es lo primero que lee el agente jefe:
empieza por un enrutador según lo que quiere hacer (diagnosticar, delegar,
paralelizar, encadenar, montar un equipo), sigue con un bucle de trabajo que
dice cuándo parar y preguntar al usuario, y fija un contrato numerado de reglas
(C1–C12). Cada regla cita la tool, el comando, el test o el código que la hace
cierta, y `SkillContractTests` falla si alguna cita deja de existir. Se
distribuye por el store universal `~/.agents/skills/`:

```bash
npx skills add JOSETRA44/jaravi@jaravi-orchestrator -g -y
```

## Si un agente se niega a usarlo

Tres causas distintas, cada una con su respuesta. Todas comparten la misma forma:
**una capacidad que no está en la superficie que el agente inspecciona primero,
para ese agente no existe.**

| Dice | Causa | Respuesta |
|---|---|---|
| «No me consta que esté autorizado» | El handshake MCP no decía nada | Desde v0.8.0 el servidor se presenta: por qué su uso está autorizado y cuáles son sus límites reales |
| «No existe un comando `jaravi`» | El binario no tenía subcomandos | Desde v0.9.0 es un CLI completo; `install` deja el alias en las tres shells |
| «No puedo registrar un MCP a mitad de sesión» | Cierto, y no se arregla desde el servidor | `install` escribe también en el fichero de instrucciones que el agente ya está leyendo |

Si las tools existen pero fallan, empieza por `jaravi doctor` y mira la sección
*mcp clients*. Recuerda que los clientes leen su config MCP **solo al arrancar**:
tras registrar, reinicia el cliente. El CLI no necesita reinicio ninguno.

## Documentación

La guía completa —conceptos, referencia del CLI y de las tools, API REST,
configuración y las notas de ingeniería de cada ronda— está en
**[josetra44.github.io/jaravi](https://josetra44.github.io/jaravi/)**.

Las notas de ingeniería cubren el porqué de las decisiones que más cuestan de
adivinar leyendo el código: cómo se blindó la ciudadanía MCP, por qué se
descartaron *sampling* y *elicitation*, qué garantiza el instalador cuando edita
ficheros ajenos, y por qué los tests de contrato afirman sobre lo que el SDK
publica al cable y no sobre lo que devuelven nuestros métodos.

## Roadmap

- `ConPtyIoStrategy` (ConPTY) detrás de `IAgentProcessFactory` + teclas simbólicas
  en `send_input`, para CLIs que exigen un TTY real.
- Persistencia NDJSON opcional de logs por sesión.

## Licencia

MIT. Ver [LICENSE](LICENSE).
