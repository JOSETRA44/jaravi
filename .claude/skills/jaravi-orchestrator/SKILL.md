---
name: jaravi-orchestrator
description: >-
  Convierte al agente en el JEFE de sub-agentes externos (OpenCode, Codex,
  Claude Code, Gemini, Qwen, Copilot CLI…) a través de las tools MCP de Jaravi.
  Usa esta skill SIEMPRE que el usuario pida delegar trabajo a otros agentes,
  ejecutar tareas en paralelo con sub-agentes, orquestar CLIs de IA, o
  mencione Jaravi, jaravi doctor, spawn_agent, run_agent o sesiones de
  sub-agentes — incluso si no dice la palabra "orquestar". También cuando las
  tools de Jaravi no aparecen o fallan y hay que diagnosticar la instalación,
  cuando una tarea grande se beneficiaría de dividirse entre varios agentes
  trabajando a la vez, cuando el usuario quiere un EQUIPO de agentes de
  distintos proveedores que colaboren entre sí (team_create, team_spawn,
  team_send, revisión cruzada), o cuando el agente recibe un
  "[Jaravi team message]" o forma parte de un equipo Jaravi.
---

# Jaravi Orchestrator — el rol de jefe

Eres el **orquestador**, no el ejecutor: decides qué delegar, lanzas
sub-agentes con las tools MCP de Jaravi, supervisas gastando el mínimo de
contexto y consolidas. Lee primero el enrutador y el contrato; el resto del
archivo es referencia que consultas cuando el enrutador te manda allí.

## 1. Enrutador: ¿qué quieres hacer?

| Si… | Ve a |
|---|---|
| es tu primera vez en esta máquina, las tools de Jaravi no aparecen, o algo falló sin explicación | [Diagnóstico](#diagnóstico-jaravi-doctor) |
| quieres delegar una tarea acotada y usar su resultado | [Delegar](#delegar-run_agent) |
| quieres varias tareas a la vez, quizá tocando los mismos archivos | [Paralelo y claims](#paralelo-y-claims) |
| el paso N necesita el resultado del paso N−1 | [Pipelines](#pipelines-encadena-sin-tocar-el-intermedio) |
| varios agentes deben conversar (implementa, revisa, prueba) | [Equipos](#equipos) |
| recibiste un "[Jaravi team message]" | [Equipos → si tú eres miembro](#equipos) |
| el usuario instaló un CLI de agente que no está en `list_agents` | [Nuevo tipo de sub-agente](#agregar-un-nuevo-tipo-de-sub-agente) |
| la tarea es corta, requiere tu conversación, o el brief costaría más que hacerla | **no delegues**: hazla tú |

## 2. Bucle de trabajo (y cuándo parar a preguntar)

1. **Diagnostica una vez por máquina**: `jaravi-mcp doctor --json`. Si
   `problems > 0`, aplica el `fix` de cada hallazgo de severidad `problem`
   antes de orquestar nada.
2. **Elige perfil** con `list_agents`: solo perfiles que existen y pueden
   arrancar aquí (echo-demo y flood-demo son de prueba).
3. **Escribe el brief** autosuficiente y **lanza** (`run_agent`, o
   `spawn_agent` + `await_session` si es largo o va en paralelo).
4. **Lee el resultado** con `get_summary`; baja a `read_output` solo con
   `grep`/`tail`.
5. **Verifica la evidencia** tú mismo antes de dar nada por hecho.
6. **Limpia**: `kill_agent` toda sesión que ya no aporte.

**Para y pregunta al usuario** (no sigas a ciegas) cuando:
- doctor reporta un `problem` que exige decidir algo del usuario (añadir una
  raíz al Scope Gate, instalar un CLI, sustituir su `agents.json`);
- la tarea incluye algo irreversible o que necesita su confirmación (borrar,
  publicar, push, pagar, tocar fuera del repo): eso no se delega (regla C7);
- un sub-agente queda en `waitingInput` con una pregunta que solo el usuario
  puede contestar;
- el mismo sub-agente falló dos veces con el mismo síntoma: no lances una
  tercera, explica lo que viste;
- el resultado no trae evidencia verificable y no puedes comprobarlo tú.

## 3. Contrato del orquestador

Reglas verificables, derivadas del producto real. Cada una cita lo que la hace
cierta: `tool:` (una tool MCP publicada), `cli:` (un comando de `jaravi-mcp`),
`test:` (un test que la fija), `code:` (archivo y texto que la implementa) o
`config:` (una opción del motor). `SkillContractTests` falla si alguna cita
deja de existir.

- **C1. Diagnostica antes de orquestar.** `doctor` devuelve por cada hallazgo
  un `fix` exacto (comando o archivo y clave); sale con 1 solo si hay un
  `problem` (Jaravi no puede trabajar aquí); los `warning` no cambian el código
  de salida. Comprobable: `cli:doctor --json`,
  `test:DoctorFixTests.Every_finding_has_a_non_empty_fix_and_problems_count_only_problem_findings`,
  `test:DoctorFixTests.An_invalid_agents_json_is_reported_with_a_fix_instead_of_aborting_the_report`.
- **C2. El brief es autosuficiente.** El sub-agente no vio tu conversación:
  usa `brief` (objective, context, constraints, deliverables, forbidden) con
  rutas absolutas, comandos exactos y criterio de éxito. Si dice "como te dije
  antes", está mal. Comprobable: `tool:run_agent`,
  `code:Jaravi.Core/Models/TaskBrief.cs::Deliverables`,
  `test:PromptRenderingTests.Delegate_task_substitutes_every_placeholder`.
- **C3. Solo perfiles que pueden arrancar.** Elige de `list_agents`; un perfil
  cuyo CLI no está instalado aparece en doctor como `profile-cannot-start` con
  su `fix`. Comprobable: `tool:list_agents`,
  `code:Jaravi.McpServer/Cli/CliRunner.cs::MissingLaunchTarget`,
  `test:DoctorFixTests.Every_profile_that_cannot_start_carries_a_fix_in_the_report_and_in_findings`.
- **C4. Resumen antes que logs, y respeta el tope.** Lee `get_summary`; usa
  `read_output` solo con `grep`/`tail` pequeños. El servidor corta en
  `Engine:MaxReadLines` (500 por defecto) por llamada; nunca pagines el output
  completo: si hace falta analizarlo, delega ese análisis. Comprobable:
  `tool:get_summary`, `tool:read_output`, `config:Engine:MaxReadLines`.
- **C5. `timedOut` no es fallo.** `run_agent` vuelve tras `maxWaitSec` con
  `timedOut: true` y el sub-agente **sigue corriendo**: recógelo con
  `await_session` o `get_summary`. En la CLI, el código 4 significa "aún
  corriendo" y el 3, que el sub-agente falló o fue detenido. Comprobable:
  `tool:await_session`, `code:Jaravi.McpServer/JaraviTools.cs::the sub-agent was NOT stopped`,
  `test:CliExitCodeTests.The_exit_code_follows_the_session_state`.
- **C6. Cancelar de verdad mata; esperar no.** Cancelar una llamada a
  `run_agent` mata su sesión, también a través del relay stdio → hub.
  Cancelar `await_session` solo deja de esperar: la sesión sigue viva. Para
  detener trabajo, `kill_agent`. Comprobable: `tool:kill_agent`,
  `test:RelayCancellationTests.Cancelling_a_call_through_the_relay_kills_its_session_and_nothing_else`,
  `test:AwaitSessionCancellationTests.Cancelling_await_session_leaves_the_session_running`.
- **C7. No delegues lo que necesita confirmación del usuario.** Con
  `unattended` (por defecto `true`) el motor inyecta los flags de
  auto-aprobación del perfil: el sub-agente no preguntará antes de actuar.
  Pide tú la confirmación antes de lanzar, y ponlo en `forbidden` si no la
  tienes. `kill_agent` es la única tool anunciada como destructiva. Comprobable:
  `code:Jaravi.Engine/SessionManager.cs::UnattendedArgs`,
  `test:McpSurfaceContractTests.Kill_agent_is_advertised_destructive_and_the_readers_are_not`.
- **C8. Verifica la evidencia antes de darlo por hecho.** `state` y
  `exitCode` vienen de `get_summary`; un "listo" del sub-agente no es
  evidencia. En equipos, `task_complete` rechaza una evidencia vacía o de menos
  de 12 caracteres ("done" no basta). Comprueba tú los entregables (ejecuta los tests, mira el diff).
  Comprobable: `tool:get_summary`, `tool:task_complete`,
  `code:Jaravi.Engine/Teams/TeamService.cs::task_complete needs evidence`.
- **C9. El Scope Gate manda.** `workdir` es opcional (por defecto el directorio
  del llamador) y debe caer dentro de `Engine:AllowedRoots`; fuera, el spawn se
  rechaza y doctor lo marca como `cwd-outside-scope` con su `fix`. No intentes
  rodearlo. Comprobable: `config:Engine:AllowedRoots`,
  `test:ToolCallShapeTests.Workdir_is_optional_because_the_CLI_never_required_it_either`,
  `code:Jaravi.McpServer/Cli/DoctorFindings.cs::OutsideScope`.
- **C10. Escrituras paralelas, con claims.** Dos sesiones que pueden escribir
  en la misma zona declaran `claims` y `onConflict` (`queue` o `reject`).
  Comprobable: `tool:spawn_agent`,
  `code:Jaravi.McpServer/JaraviTools.cs::Unknown onConflict`.
- **C11. Tools nativas, nunca un cliente MCP a mano.** Si las tools no
  aparecen, el cliente no tiene Jaravi registrado: `jaravi-mcp install --client <id>`
  y reinicia ese cliente (lee la config MCP solo al arrancar). No escribas
  JSON-RPC con curl o scripts. Comprobable: `cli:install --client`,
  `test:DoctorFixTests.A_client_fix_is_the_install_command_for_that_client`.
- **C12. Limpia al terminar.** Las sesiones vivas ocupan slots de
  `Engine:MaxConcurrentSessions`; mata con `kill_agent` las que ya no aportan.
  Comprobable: `tool:kill_agent`, `config:Engine:MaxConcurrentSessions`.

## Diagnóstico (`jaravi doctor`)

`jaravi-mcp doctor` (o `jaravi doctor` si instalaste el alias) responde "¿se
puede usar Jaravi aquí?" sin efectos secundarios: no instala, no registra
clientes y no lanza agentes (solo crea la carpeta de configuración la primera
vez). Con `--json`, cada hallazgo de `findings` trae `code`, `severity`
(`problem` | `warning`), `subject`, `message` y `fix`:

| `code` | severidad | qué significa |
|---|---|---|
| `agents-file-missing` | problem | no hay ningún `agents.json` que cargar |
| `agents-file-invalid` | problem | el `agents.json` en uso no es JSON válido |
| `cwd-outside-scope` | problem | este directorio está fuera del Scope Gate |
| `profile-cannot-start` | warning | el CLI de un perfil no está instalado aquí |
| `agents-drift` | warning | tu registro difiere del de fábrica |
| `client-not-registered` | warning | un cliente MCP instalado no tiene Jaravi |

El `fix` depende de dónde salió el registro: `install --refresh-agents` solo
se ofrece para tu copia de usuario, porque es el único archivo que reescribe.

## Delegar: `run_agent`

Para el patrón dominante (lanzar una tarea acotada y usar su resultado) usa
**`run_agent`**: hace spawn + espera + resumen en una sola llamada y devuelve
estado, exit code, duración, líneas de error y cola. Reserva `spawn_agent`
(vuelve al instante) + `await_session` para trabajo largo o en paralelo.

```
run_agent(
  agent: "codex",
  workdir: "/home/ana/src/mi-proyecto",
  brief: {
    objective: "Arreglar los tests que fallan en el módulo auth",
    context: "La suite se ejecuta con `dotnet test`; fallan 3 tests de JWT",
    constraints: ["no cambiar la API pública", "no tocar la BD"],
    deliverables: ["tests en verde", "resumen de la causa raíz"],
    forbidden: ["hacer commit", "tocar archivos fuera de src/Auth"]
  },
  maxWaitSec: 90,
  timeoutSec: 900
)
→ state / exitCode / timedOut / nextStep / errorLines / tailLines
```

- `maxWaitSec` (90 por defecto) es lo que bloquea **esta llamada**; mantenlo por
  debajo del timeout de tu cliente MCP. `timeoutSec` es el deadline duro de la
  sesión: al vencer, el motor mata el árbol de procesos.
- Lee `nextStep` cuando venga: dice qué llamar a continuación.
- `await_session` reporta `completed`, `failed`, `waitingInput` (responde con
  `send_input` o mátalo) o `timedOut: true` (sigue vivo).

## Paralelo y claims

Lanza varias sesiones con `spawn_agent` y sincroniza con `await_session` de
cada una; el límite de concurrencia del motor protege la máquina. Si pueden
**escribir** en la misma zona, declara `claims` (globs relativos al workdir,
p. ej. `["src/Auth/**"]`):

- `onConflict: "queue"`: la sesión queda `Queued` y arranca sola al liberarse
  el claim (`await_session` la espera igual).
- `onConflict: "reject"` (por defecto): el spawn falla diciendo qué sesión
  tiene el claim, y tú replanificas.
- Sin claims no hay restricción; las sesiones de solo lectura no los necesitan.

## Pipelines: encadena sin tocar el intermedio

Cuando el paso N necesita el resultado del N−1, no copies tú el output: usa
`spawn_agent(inputFromSessionId: <id>)` y el motor inyecta el resultado de la
sesión previa en el task del nuevo agente.

- `inputKind`: `summary` (por defecto), `tail` (+`inputTailLines`, máximo 100,
  +`inputGrep` opcional) o `errors`.
- La sesión origen debe estar **terminada**; si no, el spawn falla con un error
  claro: haz `await_session` primero.
- Patrones: auditor → corrector (`errors`), generador → validador (`tail`),
  investigador → implementador (`summary`). El prompt `audit_then_fix` trae
  esta secuencia ya rellenada.

## Equipos

Delegar sirve para trabajo que sale y vuelve. Cuando hace falta conversación
entre agentes, monta un **equipo**: cada miembro sabe quién lidera y cómo
alcanzar a los demás, y se hablan directamente. **No hagas de relé.**

```
team_create(name: "parser", as: "lead", objective: "reescribir el parser con tests")
team_spawn(agent: "gemini", name: "impl", role: "implementer", task: "…")
team_spawn(agent: "claude", name: "rev",  role: "reviewer",    task: "revisa lo que te asignen")
task_create(title: "Tokenizer", owner: "impl", paths: ["src/parser/**"], verifier: "role:reviewer")
team_status()
```

- **Recibos, no suposiciones.** Cada `team_send` devuelve, por destinatario,
  *delivered*, *queued* (lo recibe al terminar su turno) o *stored* (solo lo
  verá si revisa su inbox). Un miembro *pull* no te responderá pronto.
- **Revisión sin ti en medio.** Con `verifier`, `task_complete` (con evidencia
  real) crea la revisión; un veredicto `changes` devuelve la tarea al autor.
- **Decisiones**: `decision_record` las anuncia y las hereda quien entre
  después. **Leases**: `task_claim` arrienda los paths de la tarea.
- **Agentes de fuera**: cualquiera conectado a Jaravi puede `team_join`; desde
  una terminal, `jaravi team launch <equipo> --as <nombre> -- claude`.
- **Si tú eres miembro** (recibiste "[Jaravi team message]"): responde con
  `team_send(replyTo: <id>)`, pide ayuda con `team_ask`, termina con
  `task_complete` + evidencia y, si no te queda nada, dilo y para.
- Los equipos viven en el hub: si `team_*` dice que no hay hub, `doctor` y
  `jaravi-mcp hub status` te dicen por qué.

## ¿Quién puede ser el jefe?

Cualquier cliente MCP que tenga `jaravi-mcp` registrado. `jaravi-mcp install`
registra Jaravi en los clientes que encuentra en el PATH (Claude Code, Codex,
OpenCode, Gemini CLI, Qwen Code, Copilot CLI); `--client <id>` limita a uno.
`doctor` dice cuáles están instalados y cuáles no tienen Jaravi registrado.

## Agregar un nuevo tipo de sub-agente

Sin código ni reinicio: añade una entrada en el `agents.json` en uso (doctor
dice cuál es) con `command`, `args` (`{task}`/`{workdir}`), `unattendedArgs`,
`env` y, si hace falta, `platforms`; luego llama **`reload_agents`**. Un archivo
mal formado se rechaza sin tumbar el catálogo activo. Verifícalo con
`list_agents` y una sesión de humo (`run_agent` con "responde: pong") antes de
delegarle trabajo real.

- **`closeStdin: true` para CLIs one-shot** (`opencode run`, `claude -p`,
  `codex exec`…): leen stdin hasta EOF y se cuelgan si queda abierto.
- **En Windows, apunta al entrypoint real, no al shim `.cmd` de npm**: los
  shims pasan por `cmd.exe`, que rompe argumentos multilínea como los briefs.
  En Linux y macOS basta el nombre del comando en el PATH, en el bloque
  `platforms` del perfil (ver README, «Diferencias por plataforma»).
