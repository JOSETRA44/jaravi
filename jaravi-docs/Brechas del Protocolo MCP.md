---
tags: [jaravi, mcp, investigacion, protocolo, brechas]
---

# Brechas del Protocolo MCP

MCP tiene 6 superficies: **tools**, resources, prompts, progress, cancellation,
elicitation. Antes de la ronda v0.6.0, [[Servidor MCP|Jaravi]] solo usaba
**una** — tools. Esta nota documenta la investigación de qué faltaba y qué se
aplicó, más un feedback real de consumo externo que la disparó.

## El disparador: un consumidor externo real

Un agente orquestador (Antigravity) intentó usar `jaravi-mcp` y reportó 4
bloqueos en `observaciones.md`. **Lección metodológica clave: 2 de los 4
diagnósticos eran falsos** — siempre reproducir antes de arreglar:

| Diagnóstico reportado | Realidad verificada |
|---|---|
| "stdio contamina stdout" | ❌ Falso — `--stdio` ya era JSON puro. El bug real: el modo **por defecto** (sin flag) arrancaba HTTP y logueaba a stdout |
| "opencode se cuelga esperando stdin" | ❌ Falso — con stdin cerrado responde en 17s exit 0. El bug real: `run_agent` bloqueaba hasta 600s, sobre el timeout de cualquier cliente |
| `--help` cuelga | ✅ Cierto |
| Ruido en stderr / sin Swagger | ✅ Ciertos |

Arreglos de esa ronda (v0.5.0): `CommandLine.cs` con `--help`/`--version` que
responden antes de arrancar el host, autodetección de modo (`stdin` pipe →
stdio, TTY → HTTP), stdout sagrado en todos los modos, `run_agent.maxWaitSec`
600→90 con campo `nextStep` accionable, y Swagger/OpenAPI. Ver [[Operacion]].

## Brechas de protocolo investigadas (v0.6.0)

Se comparó la superficie usada por Jaravi contra el SDK oficial
(`ModelContextProtocol.Core`, inspeccionando su XML de documentación) y contra
el spec MCP. Tres brechas de alto impacto, tres aplicadas:

### 1. Anotaciones de tools — aplicado
Sin `readOnlyHint`/`destructiveHint`/`idempotentHint`/`openWorldHint`, un
cliente no puede distinguir `kill_agent` (destructivo) de `list_agents`
(solo lectura) — pide permiso para todo, o para nada. Las 11 tools quedaron
anotadas; verificado en `tools/list` que `kill_agent` sale con
`"destructiveHint":true` y las 6 de lectura con `"readOnlyHint":true`.

### 2. Progress notifications — aplicado
El SDK auto-inyecta `IProgress<ProgressNotificationValue>` en cualquier tool
(no-op si el cliente no pidió progreso vía `_meta.progressToken` en la
llamada). `run_agent` y `await_session` ahora trocean su espera en slices de
5s y reportan progreso entre cada uno. **Verificado en vivo**: 8 notificaciones
reales `notifications/progress` durante una espera de 30s, con mensaje de
estado y conteo de líneas. Esto es exactamente lo que habría evitado que
Antigravity percibiera un "hang" — muchos clientes MCP resetean su propio
timeout al recibir progreso.

### 3. Cancelación no debe dejar huérfanos — aplicado; medido el 2026-12-24
`run_agent` captura `OperationCanceledException` cuando el *cliente*
cancela la llamada (no cuando `maxWaitSec` simplemente se agota — eso es un
camino distinto y deliberado que deja la sesión viva) y mata el árbol de
procesos antes de propagar la cancelación.

Lo que sigue se midió en Linux con JSON-RPC crudo (un script que escribe y lee
líneas en los pipes del servidor), configuración aislada (`XDG_CONFIG_HOME`
propio, `JARAVI_AGENTS` con un perfil `/bin/sh -c "echo started; sleep 127"`).
Procedimiento: `initialize` → `notifications/initialized` → `tools/call
run_agent` con `_meta.progressToken` y `maxWaitSec: 60` → esperar las
notificaciones de progreso de t=0, 5 y 10 s → enviar `notifications/cancelled`
con el `requestId` de la llamada → vigilar los procesos del sub-agente
(`pgrep`) y pedir `list_sessions`.

> [!success] stdio con motor propio: la cancelación se propaga y mata la sesión
> `jaravi-mcp --stdio` con `JARAVI_HUB=off` (o cuando no hay hub), SDK estable
> `ModelContextProtocol.AspNetCore 2.4.1`: el `sh` del sub-agente y su `sleep`
> desaparecen 0,2 s después de la notificación; `list_sessions` da
> `state:"Killed"`, `exitCode:137`; el servidor no responde a la petición
> cancelada, como pide el spec. En el log del servidor, la
> `OperationCanceledException` sale del `catch` de `run_agent` que hace el kill.
> El resultado es el mismo con el SDK preview `2.0.0-preview.1` sobre el mismo
> código.

> [!info] Por qué esta nota decía antes lo contrario
> La versión anterior de esta nota (4 rondas con un arnés de PowerShell, sesión
> aún `Running` 15 s después de cancelar) culpaba al SDK preview. La causa
> estaba en Jaravi. La misma prueba sobre el árbol anterior al commit `3eac100`
> (2026-12-12), con el mismo SDK preview, reproduce el síntoma: la sesión sigue
> `Running`. El SDK sí cancelaba el `ct`, pero
> `SessionManager.AwaitSessionAsync` devolvía esa cancelación como un timeout,
> así que el bucle de espera de `run_agent` seguía hasta `maxWaitSec` y nunca
> llegaba al kill. Se corrigió en 0.13.0 («Una espera cancelada ya no se
> presenta como timeout»).

> [!success] Camino por defecto, stdio → hub: cerrado en el relay
> Por defecto `jaravi-mcp --stdio` no sirve las tools él mismo: es un relay
> (`McpRelay`) hacia el hub por Streamable HTTP. El hub usa el transporte HTTP
> del SDK en modo *stateless* (es el valor por defecto tanto en el preview como
> en 2.4.1: no hay `Mcp-Session-Id`), así que cada POST es independiente.
> Medido reproduciendo el tráfico del relay contra un hub real (los mismos
> `POST /mcp` con bearer, `MCP-Protocol-Version` y cabeceras `X-Jaravi-*`), con
> el mismo resultado en ambas versiones del SDK:
> - `notifications/cancelled` en su propio POST → `202`, pero la sesión sigue
>   `Running` 10 s después: la notificación no llega a la petición en curso.
> - Cerrar la conexión HTTP de la llamada sí cancela: el sub-agente muere en
>   0,2 s y queda `Killed` (`RequestAborted` de ASP.NET → `ct` del handler).
>
> **Arreglo:** el relay guarda un token de cancelación por cada petición que
> tiene pendiente con el hub. Cuando el cliente envía `notifications/cancelled`,
> aborta el POST de ese `requestId`, que es el mecanismo que se midió que
> funciona, y no escribe respuesta para esa petición, como pide el spec. Sigue
> reenviando la notificación, que es lo que necesitaría un hub con sesión.
> No hubo que cambiar el modo del hub ni el protocolo interno. Las demás
> peticiones en curso no se tocan, y una cancelación tardía o de un id
> desconocido no hace nada.
>
> **Medido tras el arreglo** con `RelayCancellationTests`: el relay real
> contra el transporte HTTP stateless real del SDK y las tools reales, con el
> hub alojado en memoria (`TestServer`, sin sockets) y un motor de prueba que
> respeta la cancelación como el real. Antes del arreglo la sesión no moría
> en 10 s y el test fallaba. Después, en 5 ejecuciones, la sesión cancelada
> queda `Killed` entre 3 y 5 ms después de la notificación, y la petición
> cancelada no recibe respuesta. Una llamada concurrente del mismo cliente
> sigue con su progreso y termina normal, y el relay sigue sirviendo y se
> cierra limpio al cerrarse stdin.
>
> **Límite:** la variante del mismo test con Kestrel real por loopback y el
> `HttpClient` de producción del relay no se puede ejecutar en la VM de la
> medición, cuya política de red bloquea el TCP de los procesos .NET. Esa
> variante queda en la suite para que la juzgue el CI en Windows, Linux y
> macOS. Tampoco se repitió aquí la prueba con un proceso hub y un relay
> reales, por la misma razón.

### Migración al SDK estable (2026-12-24)
De `2.0.0-preview.1` a `2.4.1`, la última estable que aún publica `net8.0`. La
2.5.0 solo publica `net10.0` y `net11.0` en `ModelContextProtocol.AspNetCore`,
así que exigiría subir el framework de la herramienta. No hubo cambios de API
que tocar en el código, pero sí uno de comportamiento: los valores por defecto
de serialización del SDK (`McpJsonUtilities.DefaultOptions`, que se aplican a
los argumentos y resultados de las tools) dejaron de omitir los `null`. Sin
corregirlo, cada resultado habría ganado campos vacíos como `"exitCode":null`
o `"queuedBehind":null`. `McpToolJson` restaura esa omisión para las tools, y
`ToolResultJsonTests` la comprueba con una llamada real servidor↔cliente del
SDK. Comparadas con el preview, las 24 definiciones de `tools/list` coinciden
campo a campo; solo cambia el orden, que ahora es el de declaración, y
desaparecen los campos experimentales `cacheScope`/`ttlMs` del resultado.

### Descubrimiento colateral: el SDK despacha peticiones en paralelo
Verificado en la investigación: un `list_sessions` respondió en <1s mientras
un `run_agent` de hasta 90s seguía pendiente en la misma conexión stdio — el
transporte NO serializa peticiones. Esto es una propiedad valiosa y ya
correcta del stack, no algo que Jaravi tuviera que construir.

## Brechas de protocolo cerradas (v0.7.0)

Las dos brechas restantes de valor real quedaron aplicadas y verificadas en
vivo por JSON-RPC crudo sobre stdio (no solo "compila").

### 4. Resources — aplicado
`JaraviResources.cs` expone el catálogo de agentes y las sesiones como
recursos direccionables por URI (`jaravi://agents`, `jaravi://sessions`) más
tres plantillas de recurso (`jaravi://sessions/{sessionId}/summary|logs|errors`)
que el SDK resuelve por matching de `UriTemplate` contra el parámetro del
método. Es progressive disclosure real: un boss agent (o la lógica de carga
de contexto del propio cliente) puede leer el catálogo o la lista de sesiones
sin gastar un turno de tool-call. Los errores de recurso pasan por el mismo
`McpGuard` que las tools, así que `sessions/nope123/summary` responde con el
mismo `McpException` limpio que tendría `get_summary("nope123")` — una sola
fuente de verdad para el mapeo de errores.

**Verificado en vivo**: `resources/list` devuelve los 2 recursos directos,
`resources/templates/list` devuelve las 3 plantillas, `resources/read` sobre
`jaravi://agents` devuelve los 11 perfiles como JSON, y el caso negativo
(sessionId inexistente) da `McpException` código -32603 en vez de una
excepción sin manejar.

### 5. Prompts — aplicado
`JaraviPrompts.cs` expone dos plantillas de orquestación reutilizables vía
`[McpServerPromptType]`/`[McpServerPrompt]`:

- `delegate_task` — rellena una llamada a `run_agent` a partir de
  `profile`/`workdir`/`objective`/`constraints`, e incluye instrucciones sobre
  cómo leer el resultado (`timedOut` → seguir `nextStep`, no asumir fallo;
  `state:"Failed"` → revisar `errorLines` antes de reintentar).
- `audit_then_fix` — pipeline de dos etapas (auditor de solo lectura → fixer
  encadenado por `inputFromSessionId`) que documenta el patrón de "no leas tú
  mismo el hallazgo crudo, deja que el motor se lo pase al siguiente agente".

Un catálogo de tools por sí solo obliga a cada boss agent a redescubrir de
forma independiente la secuencia correcta de llamadas; los prompts entregan
esa secuencia ya rellenada, que es lo que realmente baja la barrera de
entrada para un agente que no interiorizó la doctrina de
[[Perfiles de Agentes|jaravi-orchestrator]]. Muchos clientes MCP
además exponen los prompts como entradas de menú tipo slash-command.

`JaraviPrompts` es una clase estática (no tiene estado ni dependencias) —
`WithPrompts<T>()` no compila para tipos estáticos (`CS0718`, C# no permite
un tipo estático como argumento genérico), así que el registro usa
`WithPromptsFromAssembly()`, que descubre el tipo por reflexión sobre el
atributo en vez de instanciarlo.

**Verificado en vivo**: `prompts/list` devuelve ambos con su descripción;
`prompts/get delegate_task` con argumentos reales renderiza el `ChatMessage`
ya relleno, listo para que el boss agent lo use tal cual.

## Brechas evaluadas y descartadas (con motivo)

- **Sampling** — que el servidor le pida al cliente que invoque su propio LLM.
  No aplica al caso de uso de Jaravi: el motor es determinista a propósito
  (ver [[Arquitectura]]), y Sampling delega precisamente la
  parte que Jaravi existe para NO delegar.

- **Elicitation** — descartado tras investigar la API real del SDK
  (`McpServer.ElicitAsync(ElicitRequestParams, ct)` y su overload genérico
  `ElicitAsync<T>(message, options, ct)`, inyectados vía el parámetro especial
  `McpServer`). El mecanismo existe y funciona a nivel de protocolo, pero dos
  razones lo descartan para Jaravi, no solo "no se exploró":
  1. **Depende de una capacidad de cliente que casi ningún host de Jaravi
     declara.** `ElicitAsync` requiere que el cliente anuncie
     `ClientCapabilities.Elicitation` (una UI de formulario/URL para pedirle
     algo a un humano) y lanza `InvalidOperationException` si no la declara.
     Los clientes reales de `jaravi-mcp` son boss agents (Claude Code, codex,
     opencode) corriendo mayormente en modo headless por stdio — ninguno de
     los probados en este proyecto implementa esa capacidad. Usarlo
     obligaría a envolver cada llamada en un try/catch de fallback,
     añadiendo complejidad permanente por una capacidad ausente en la
     práctica.
  2. **Contradice el modelo de orquestación de Jaravi.** El boss agent —no
     `jaravi-mcp`— es la capa que ya habla con el humano. Si un boss agent
     quiere confirmación antes de un `kill_agent`, puede pedírsela a su
     propio usuario en su propio turno de chat y solo entonces llamar a la
     tool; eso ya funciona hoy, en cualquier cliente, sin depender de que el
     host implemente formularios de elicitation. Meter una confirmación
     bloqueante dentro del motor determinista de Jaravi para replicar algo
     que la capa de arriba ya resuelve mejor no es una brecha, es la
     dirección equivocada.

  Mismo criterio que con Sampling: la superficie de protocolo de Jaravi se
  mantiene acotada a lo que mejora determinísticamente la orquestación
  agente-a-agente (tools, resources, prompts, progress, cancellation) y
  excluye lo que depende de comportamiento de cliente opcional y raramente
  implementado.

## Red de seguridad posterior (v0.7.1)

Toda esta superficie —anotaciones, URIs de recursos, plantillas de prompt— pasó
a estar cubierta por tests automáticos en `Jaravi.McpServer.Tests`, que afirman
sobre lo que el SDK publica al cable en vez de sobre nuestros métodos. Antes solo
existían arneses de PowerShell de un solo uso. Ver [[Pruebas de Contrato MCP]]
(incluye el hallazgo de que `WithPromptsFromAssembly()` resuelve contra el
assembly llamador, una fragilidad latente que el primer test destapó).

Véase también: [[Servidor MCP]], [[Operacion]], [[Catalogo de Agentes]], [[Pruebas de Contrato MCP]], [[Home|Jaravi]]
