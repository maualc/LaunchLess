# Plan de implementación de logros

Fecha: 27 de octubre de 2026. Base revisada: `0.6.0-beta.1` (`176201b`).

Estado: implementación de las cinco fases presente en `0.7.0-dev.1`. Las comprobaciones y la consulta real Epic están documentadas en [el informe de entrega](ACHIEVEMENTS_DELIVERY.md). La validación Steam real devuelve HTTP 403 con el acceso guardado; la instalación habitual y los premios Epic requieren aceptación adicional.

## 1. Alcance y comportamiento esperado

La primera entrega cubrirá Steam y los juegos de Epic cuya lectura se valide. Cada juego tendrá logros de la copia seleccionada, progreso, fechas disponibles, secretos protegidos en la presentación y un estado de sincronización comprensible. El perfil local reunirá sus estadísticas sin mezclar cuentas ni atribuir un desbloqueo de Steam a Epic.

GOG, EA, Rockstar y RetroAchievements usarán adaptadores posteriores, después de validar acceso e identidad para cada proveedor. Los ejecutables locales sin proveedor de logros mostrarán una explicación. Tener un ejecutable o una ROM no demuestra progreso de una cuenta.

La funcionalidad será de consulta e importación. No desbloqueará logros, modificará partidas ni enviará mutaciones a las plataformas.

## 2. Problemas de la implementación actual

| Punto del código | Limitación que debe resolverse |
| --- | --- |
| `MainViewModel.SyncSelectedAchievementsAsync` y `LoadSelectedAchievementsAsync` | Seleccionan la primera copia Steam del juego, aunque el usuario haya elegido Epic u otra copia. |
| `GameAchievements` | Clave por copia e ID externo; no registra la cuenta de origen, la integridad de la lectura ni la antigüedad del progreso. |
| `SaveSteamAchievementsAsync` | Sustituye la lista entera. Una lista vacía puede borrar datos anteriores aunque proceda de una respuesta de esquema no reconocida. |
| `SteamWebApiClient.GetAchievementsAsync` | Devuelve una lista vacía cuando faltan campos del esquema y trata entradas de progreso ausentes como bloqueadas. Necesita distinguir ausencia confirmada, incompatibilidad y lectura parcial. |
| `GetProfileAsync` | Cuenta todas las filas de logros y considera completo cualquier conjunto no vacío con todas sus filas desbloqueadas; no comprueba que el catálogo/progreso esté completo ni que corresponda a la cuenta seleccionada. |
| `SelectedPlatinumLabel` | Llama platino al 100 % de una lista. Debe diferenciar completado local y premio oficial. |
| `MainWindow.xaml`, pestaña Logros | Botón y mensajes exclusivos de Steam; faltan selección efectiva de proveedor, estados de disponibilidad, filtros y última actualización. |

El catálogo y el progreso deben separarse: conocer qué logros existen no demuestra cuáles ha conseguido una cuenta.

## 3. Acceso por proveedor y prueba de viabilidad

### Steam

Mantener la clave y el SteamID64 ya configurados. La definición del catálogo y el progreso del jugador se obtienen por operaciones separadas de `ISteamUserStats`; el cliente actual ya las utiliza. La documentación de Valve incluye `GetSchemaForGame` y `GetPlayerAchievements`. [Referencia oficial](https://partner.steamgames.com/doc/webapi/ISteamUserStats?l=english).

La implementación validará las dos respuestas antes de publicar una instantánea. Comprobar identidad cuando la respuesta la incluya, cobertura de IDs y significado de una entrada ausente. Conservar nombres originales e información de secreto; ocultar detalles al presentar logros secretos bloqueados. No clasificar DLC ni inventar progreso parcial cuando Steam no lo proporcione.

### Epic

Epic distingue los logros EOS de los logros de Epic Games Store, que amplían el sistema con XP. Por ello, el primer objetivo es la cobertura EGS que pueda consultarse con la sesión del launcher; no se presupone acceso universal a los logros internos de cada producto EOS. [Descripción oficial EGS](https://dev.epicgames.com/docs/epic-games-store/services/epic-achievements/overview), [referencia EOS](https://dev.epicgames.com/docs/epic-online-services/player-and-game-data/achievements-interface/achievements-reference).

Como referencia de protocolo, Legendary consulta `https://launcher.store.epicgames.com/graphql` mediante solicitudes POST de lectura y separa catálogo de progreso de cuenta. Es evidencia de compatibilidad, no prueba de permisos para LauncherLess. [Cliente inspeccionado](https://github.com/legendary-gl/legendary/blob/42f6bdeadde3a9526dc8eb713763476999ac217b/legendary/api/egs.py).

Sus consultas usan sandbox y cuenta y exponen conjuntos, progreso, fechas, premios, XP e información de presentación. El prototipo contrastará esas respuestas y sus identificadores antes de fijar el adaptador. [Consultas inspeccionadas](https://github.com/legendary-gl/legendary/blob/42f6bdeadde3a9526dc8eb713763476999ac217b/legendary/models/gql.py). Se desarrollará un cliente .NET propio; este plan no incorpora código ni una dependencia de Legendary.

Prueba prevista, sobre datos desechables y una cuenta autorizada:

1. Reutilizar `EpicSessionManager`; comprobar lectura de catálogo y de desbloqueos por separado.
2. Identificar títulos de la biblioteca con logros EGS: uno con desbloqueos y otro con cero desbloqueos, si la cuenta dispone de ellos. Añadir un juego sin soporte y un caso EOS-only si se encuentra; cualquier caso no disponible se declara sin verificar.
3. Contrastar cantidad, algunos estados y fechas con la página oficial o el cliente de Epic. Verificar unidades del progreso y significado de los registros vacíos.
4. Resolver catálogo, sandbox, conjuntos y cuenta sin emparejar logros por título traducido. Comprobar cómo aparecen base, contenido adicional y premios.
5. Verificar totales y límites: si existen páginas, recorrerlas; si faltan elementos respecto al contrato validado, clasificar la lectura como parcial.
6. Clasificar fallos HTTP y errores GraphQL, incluidos HTTP 200 con `errors` y respuestas con `data` parcial.

Si la sesión no permite consultar progreso, registrar esa capacidad como no disponible y revisar el acceso antes de construir una importación que aparente cero logros. El trabajo común y Steam pueden continuar independientemente; la entrega Epic depende de superar esta prueba.

## 4. Arquitectura propuesta

Crear `Models/Achievements/`, `Services/Achievements/` y una parte `LibraryStore.Achievements.cs`. Extraer el estado de pantalla a `MainViewModel.Achievements.cs` o a un view model dedicado, evitando ampliar indefinidamente el view model principal.

| Componente | Responsabilidad |
| --- | --- |
| `IAchievementProvider` | Resolver capacidades y ámbito de una copia; consultar catálogo y progreso con cuenta explícita y cancelación. |
| `SteamAchievementProvider` | Adaptar el Web API existente, separando definición y estado del jugador. |
| `EpicAchievementProvider` | Cliente GraphQL de lectura con la sesión Epic compartida y contrato comprobado. |
| `AchievementSyncService` | Validar instantáneas, coordinar persistencia, cuenta, cancelación y resultados. |
| `AchievementSyncQueue` | Sincronización masiva explícita con concurrencia limitada y estado por juego. |
| `AchievementIconCache` | Caché local de iconos con límites y validación de medios. |
| `AchievementSummaryService` | Calcular progreso, completados y premios usando datos de integridad conocida. |

El contrato devuelve resultados tipados: catálogo, desbloqueos, premios, capacidad, integridad y fechas de observación. Una colección vacía por sí sola no representa todos esos estados.

Separar dos ejes: capacidad (`Unknown`, `Supported`, `Unsupported`, `NotExposed`) y estado de lectura (`NeverSynced`, `Current`, `Stale`, `Partial`, `Private`, `AuthenticationRequired`, `Error`). Así un juego compatible puede tener datos guardados y un fallo temporal a la vez.

## 5. Persistencia: migración de esquema v3 a v4

Reutilizar `DatabaseMigrations`, copia consistente previa y transacción. Mantener IDs de juegos/copias, favoritos, colecciones, sesiones, horas y configuración.

| Entidad propuesta | Contenido y claves |
| --- | --- |
| `AchievementCatalogs` | Proveedor y ámbito externo único: AppID Steam o ámbito Epic validado; idioma de los textos, capacidad, revisión/huella y fechas. La identidad no depende del idioma. |
| `GameCopyAchievementCatalogs` | Asociación entre copia y catálogo. Varias copias/artefactos del mismo ámbito pueden compartir catálogo. |
| `AchievementDefinitions` | Clave externa estable dentro del catálogo, conjunto cuando exista, textos/iconos bloqueado y desbloqueado, secreto, XP/tier/rareza opcionales y estado activo. |
| `AchievementPlayerStates` | Cuenta de `ProviderAccounts` + definición, estado desconocido/bloqueado/desbloqueado, fecha remota opcional, progreso opcional y última observación. Clave única por cuenta/definición. |
| `AchievementPlayerAwards` | Premios oficiales por cuenta, catálogo y conjunto; tipo y fecha disponibles. Separados de las definiciones para no contar un platino dos veces. |
| `AchievementSyncStates` | Integridad, última lectura correcta, intento reciente y categoría de fallo por cuenta/catálogo; distinguir integridad de catálogo y de progreso. |
| `AchievementSyncRuns` y elementos de ejecución | Trabajo masivo, cuenta capturada, resultado por ámbito y pendientes reanudables. Sin payloads de sesión. |

Los identificadores exactos y la disponibilidad de conjuntos Epic se fijarán tras el prototipo. Si el ID solo es único junto a un conjunto, incluir ambos en la clave; si la respuesta no permite desambiguar, dejarla pendiente. Un conjunto desconocido no se tratará como juego base.

Ampliar el uso de `ProviderAccounts` para el perfil Steam configurado. No crear una nueva autenticación Steam ni asociar la clave API a una identidad que el API no acredite. Registrar el SteamID64 consultado y capturarlo al iniciar cada tarea.

### Migración de los logros ya guardados

Las filas actuales no acreditan qué cuenta las obtuvo. El SteamID64 guardado hoy tampoco demuestra que todas procedan de él: pudo cambiar anteriormente.

- Conservar las filas anteriores en un almacén legado o con procedencia no verificada, sin eliminarlas.
- Mostrar que son datos anteriores pendientes de confirmar; no presentarlas como desbloqueos verificados de la cuenta actual.
- Reconciliar por copia/ID estable tras una nueva lectura satisfactoria de esa cuenta.
- Excluir las filas sin procedencia confirmada del resumen verificado y explicar el cambio temporal de cobertura.
- Migrar y reabrir dos veces sobre copias; comprobar rollback ante un fallo y rechazo de esquemas futuros.

### Cambio de cuenta y desconexión

Mantener la cuenta elegida para las estadísticas separada del estado de conexión. Desconectar conserva la última selección y sus datos con etiqueta de caché. Conectar otra cuenta cambia la selección visible, sin sumar los desbloqueos de la anterior ni borrar su historial.

Una tarea captura cuenta y ámbito al empezar. Antes de publicar, comprueba que corresponden a su operación; cambiar de cuenta cancela su actualización de pantalla y evita escribir resultados bajo la cuenta nueva. Inventario y logros Epic comparten el mismo gestor de sesión para no competir con la rotación del token.

## 6. Sincronización y conservación de datos

Flujo por ámbito: resolver copia/cuenta → mostrar caché → consultar catálogo si procede → consultar progreso → validar integridad e identidad → aplicar transacción → recalcular resumen → actualizar vista si sigue seleccionada esa copia.

Reglas:

- No borrar ni bloquear logros por fallos de red, permisos, campos ausentes o resultados parciales.
- Ausencia de progreso es desconocida hasta que el contrato permita afirmar cero. Una fecha ausente permanece ausente.
- Una instantánea completa y autoritativa puede reflejar un reinicio real de progreso; no imponer desbloqueos irreversibles ficticios. Conservar fecha de observación y procedencia de la actualización.
- Catálogo nuevo: añadir definiciones; retirar de la lista activa solo con una lectura completa que confirme su ausencia, conservando los datos históricos.
- Guardar catálogo completo aunque el progreso sea privado, pero sin convertir todas sus definiciones en logros bloqueados del jugador.
- Serializar operaciones del mismo proveedor/cuenta/ámbito. Empezar con dos juegos simultáneos en la cola y respetar límites globales por proveedor.
- Reintentar lecturas transitorias con espera acotada y `Retry-After`; una renovación ante autenticación inválida, sin bucles.
- Para GraphQL, permitir reintento únicamente en operaciones de consulta conocidas como idempotentes. No cambiar la prohibición de repetir automáticamente los POST de autorización/renovación.
- Cancelar antes del commit revierte el ámbito actual; los ámbitos ya completados permanecen. El informe distingue completados, fallidos, sin soporte, privados y cancelados.
- Interrumpir la app marca la ejecución como interrumpida. Reanudar requiere comprobar otra vez cuenta y catálogo y recuperar solo sus pendientes.

Primera entrega: consulta local inmediata y actualización manual por juego o mediante «Sincronizar logros» en Conexiones. Catálogo reutilizable hasta 24 horas, con actualización forzada disponible. No consultar todos los juegos cada vez que se abra la app. La actualización automática será una preferencia posterior o explícitamente activable, no una consecuencia oculta de abrir la biblioteca.

Reutilizar las comprobaciones de medios existentes: HTTPS, cliente sin credenciales de API, límites de tamaño/decodificación, formatos válidos y escritura atómica. Un fallo de icono no revierte el progreso. Registros con categorías e identificadores de operación; sin claves, tokens, URLs autenticadas ni respuestas crudas.

## 7. Ficha de juego y perfil

### Pestaña Logros

- La fuente será la copia elegida en «Iniciar desde». Al cambiarla se cancelará la carga anterior y se mostrarán su proveedor y cuenta; nunca los datos de Steam bajo una selección Epic.
- Cabecera con conseguidos/total, porcentaje cuando sea calculable, cobertura, estado de caché y última lectura correcta.
- Acción «Sincronizar Steam» o «Sincronizar Epic» según la selección; «Conectar» o explicación cuando proceda.
- Filtros: todos, conseguidos, pendientes y secretos; búsqueda y orden por fecha, nombre y estado. Rareza y XP solo cuando existan.
- Fila con icono, nombre, descripción, estado y fecha opcional; progreso parcial con unidad validada. No mostrar una barra numérica si el proveedor no facilita ese dato.
- Secretos bloqueados: título/descripción genéricos e icono neutro; revelado explícito opcional. No filtrar detalles por tooltips, accesibilidad ni búsqueda.
- Estados diferentes para sin sincronizar, juego sin logros confirmados, sin acceso, datos privados, datos guardados y error temporal.
- Conjuntos base/adicionales separados si existen datos fiables. En Steam, mostrar la lista disponible sin inventar una separación DLC.
- Lista virtualizada y navegación por teclado, reutilizando estilos y temas existentes de `DESIGN.md`.

### Estadísticas del perfil

Contar claves distintas de proveedor, catálogo, cuenta seleccionada y definición. Dos artefactos que compartan catálogo no duplican logros. Steam y Epic mantienen sus desbloqueos separados aunque correspondan al mismo juego; la primera versión no intentará deduplicarlos por nombres similares.

Mostrar:

- Logros conseguidos y total de conjuntos con catálogo/progreso completos, indicando cuántos juegos siguen pendientes o sin acceso. Los datos conocidos de ámbitos parciales pueden mostrarse aparte, sin un porcentaje global engañoso.
- Últimos desbloqueos con fecha real, proveedor y juego. Una fecha de importación no se presenta como fecha de desbloqueo.
- Juegos al 100 %, contados una vez por juego canónico si alguna copia cumple un conjunto completo, no vacío y verificado. La ficha conserva el detalle por proveedor.
- Platinos oficiales Epic importados como premios; deduplicar por cuenta/catálogo/conjunto. No inferirlos únicamente de XP o del porcentaje local. Epic documenta un premio específico, distinto de un simple rótulo local de completado. [Explicación oficial](https://store.epicgames.com/fil/news/epic-games-achievements-are-launching-next-week).
- XP Epic por cuenta/conjunto cuando se proporcione, sin sumarlo otra vez al actualizar ni mezclarlo con una puntuación inexistente de Steam.

Un conjunto de cero logros, uno parcial o uno con estados desconocidos nunca concede el 100 %. Datos desactualizados conservan su último resultado como «guardado», no como verificación reciente. El 100 % global y el del juego base se distinguen cuando se conocen sus conjuntos; una ampliación del catálogo puede cambiar el porcentaje.

## 8. Fases y versiones previstas

| Fase | Versión objetivo | Entrega | Condición para cerrarla |
| --- | --- | --- | --- |
| 1. Contratos y viabilidad | `0.7.0-dev.1` | Contratos comunes, clasificación de respuestas y prototipo Epic aislado; revisión del adaptador Steam. | Evidencia real de catálogo y desbloqueos en títulos disponibles; casos no verificables declarados. Si Epic no permite leer progreso, detener esa integración sin anunciarla como disponible. |
| 2. Persistencia por cuenta | `0.7.0-alpha.1` | Esquema v4, migración del legado, identidad Steam y estadísticas por cuenta/catálogo. | Migración nueva/previa, rollback, reapertura e independencia de cuentas comprobados; juegos y horas conservados. |
| 3. Conectores y sincronización | `0.7.0-alpha.2` | Steam refactorizado y Epic condicionado a fase 1; instantáneas, caché, cola manual y recuperación. | Repetición sin duplicados, parciales sin pérdidas, cancelación y sesión renovada verificadas. |
| 4. Interfaz y perfil | `0.7.0-beta.1` | Fuente seleccionada, filtros, secretos, progreso, últimos desbloqueos, completados y premios oficiales. | Cambiar Steam/Epic cambia los datos correctos; métricas y estados coinciden con las instantáneas; revisión visual y teclado. |
| 5. Validación y distribución | `0.7.0` | Regresión, prueba real final, documentación de cobertura e instalador actualizado. | Actualización desde 0.6.0-beta.1 validada sobre copia y en instalación de prueba; cobertura publicada y datos conservados. |

Dependencias: fijar identidad/semántica del prototipo antes de cerrar el esquema; persistencia antes de importar; importación antes de considerar fiables las métricas; validación antes de distribuir. Los adaptadores GOG/EA/Rockstar/RetroAchievements quedan en versiones posteriores por concretar, con sus propias pruebas de acceso.

### Estado de implementación actual

Las cinco fases tienen código y una entrega separada. Consultar [ACHIEVEMENTS_DELIVERY.md](ACHIEVEMENTS_DELIVERY.md) para las evidencias, el instalador y los límites de aceptación externa.

## 9. Matriz mínima de aceptación

| Caso | Resultado esperado |
| --- | --- |
| Juego Steam y Epic agrupado | Cada copia muestra su catálogo/cuenta; no se trasladan desbloqueos entre tiendas. |
| Dos artefactos, mismo ámbito Epic | Un catálogo y un progreso por cuenta; resumen sin duplicación. |
| Dos sincronizaciones idénticas | Mismos estados, contadores y premios; XP sin incremento artificial. |
| 0 desbloqueados confirmados frente a datos ausentes | El primero muestra 0/N; el segundo muestra desconocido y conserva la caché. |
| Juego sin logros confirmado | Estado explícito, sin barra falsa y sin completado. |
| Catálogo correcto, jugador privado | Definiciones disponibles; progreso privado, sin ponerlo a cero. |
| HTTP 200 con error GraphQL o datos incompletos | Error/parcial clasificado; no sustituye una instantánea completa anterior. |
| IDs repetidos, ámbitos o cuentas contradictorios | Rechazo o resultado parcial explícito; nunca mezclar por nombre. |
| Sesión caducada, 403, 429 y 5xx | Renovación/reconexión o espera apropiada, con datos anteriores conservados. |
| Cancelación y cierre durante una cola | Ámbito actual atómico; ámbitos completados conservados y pendientes recuperables. |
| Cambio de juego, copia o cuenta durante una petición | Ningún resultado tardío aparece bajo la nueva selección. |
| Desconectar y volver a conectar otra cuenta | Caché histórica separada; estadísticas de la selección correcta. |
| Logros secretos bloqueados | Detalles ocultos también para búsqueda, tooltips y accesibilidad. |
| Catálogo ampliado, DLC y premios oficiales | Porcentajes recalculados con cobertura correcta; platino separado del 100 %. |
| Base v3 con logros Steam anteriores | Conservación del legado sin atribuirlo a una cuenta no demostrada. |
| Revisión visual | Claro/oscuro, 1080×700/1440×900, DPI 100/150 %, nombres largos, sin iconos y listas grandes; teclado/foco. |

Las pruebas deterministas usarán HTTP sintético y SQLite temporal, ampliando `tests/LauncherLess.Checks`. Las reales se ejecutarán sobre copias y con sesión autorizada, comparando una muestra contra el servicio oficial. El informe final separará esas evidencias de la revisión visual y manual; no se incorporarán respuestas privadas ni sesiones al repositorio.

## 10. Orden de archivos y revisión

1. Contratos y pruebas de parsers en `Models/Achievements/`, `Services/Achievements/` y `tests/LauncherLess.Checks`.
2. Migración v4 y repositorio parcial `LibraryStore.Achievements.cs`; adaptación de consultas de perfil.
3. Adaptadores Steam/Epic, gestor y cola, iconos y pruebas de fallos/concurrencia.
4. View model de logros, pestaña de ficha, perfil y Conexiones; mantener temas/componentes existentes.
5. Documentar resultados, actualizar versiones y empaquetar tras las comprobaciones.

Este documento no autoriza commits. Antes de cada commit futuro se preparará el cambio y se presentará un resumen para solicitar confirmación, según AGENTS.md. Los mensajes serán descriptivos en español y sin prefijos `feat:` o `fix:`.
