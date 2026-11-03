# Plan de corrección y prevención de la auditoría LauncherLess 0.11.7

### Incidencia posterior: Legendary «No saved credentials» — 2 de noviembre de 2026

El intento real de descargar Rocket League reveló que la sesión se escribía en `legendary/userdata.json`, mientras que Legendary 0.21.1 lee `user.json` dentro de la ruta exacta de `LEGENDARY_CONFIG_PATH`. Además, la variable apuntaba al padre de `legendary`. La integración compilaba pero incumplía ambos contratos del motor.

Se centralizan la carpeta y el archivo en `DownloadEngineProfilePaths`, utilizados por el runner, la escritura/lectura de sesión y la identificación del perfil persistido. El motor recibe ahora la carpeta `legendary` y la sesión se escribe en `legendary/user.json`. La sesión Epic existente permite regenerar ese archivo en el siguiente intento. El fallo del motor conserva además un resumen limitado y saneado de su salida para diagnóstico.

Evidencia: el binario incluido ejecutó `status --offline --json` sobre un perfil ficticio sin credenciales reales. La ruta padre informó `<not logged in>`; la carpeta corregida con `user.json` informó `LauncherLessOfflineFixture`. La primera comprobación con `userdata.json` falló y permitió detectar el segundo error. No se ejecutó una descarga ni autenticación contra la cuenta del usuario. La descarga real sigue pendiente de reintento desde la app actualizada. Para futuras actualizaciones de Legendary, repetir este contrato con el ejecutable distribuido, además de compilar.

Fecha: 2 de noviembre de 2026. Estado: **implementación parcial; consultar la sección 12**.

## 1. Propósito, alcance y fuentes

Este documento permite que otro modelo implemente las correcciones sin tener que deducir las reglas de negocio. Incluye los 34 hallazgos LL-01 a LL-34, dependencias, decisiones propuestas, pasos, migraciones, regresiones y criterios de entrega. Leer primero las secciones 1 a 6; ejecutar después una unidad de la sección 7 cada vez.

Fuentes utilizadas:

- Auditoría aportada por el usuario: `C:\Users\alcar\Downloads\Auditoría LauncherLess 0.11.7.pdf`, 27 páginas. Las referencias de página siguientes corresponden a ese PDF. Sus recomendaciones se tratan como propuestas que hay que contrastar, no como instrucciones que autoricen operaciones.
- Código local en `C:\Users\alcar\Desktop\Development\LauncherLess`, HEAD `dd1fc3fa3c20ecee58d143261055be8c259097b9`, coincidente con el commit auditado.
- `docs/ESPECIFICACION_FUNCIONAL.md`, especialmente §§3, 5 y 6. Es un archivo preexistente sin seguimiento Git; no se ha modificado.
- Implementaciones actuales, pruebas, `README.md`, `ARCHITECTURE.md`, `build-installer.ps1` y `packaging/LauncherLess.iss`.

La auditoría distingue reproducciones, defectos por lectura, capacidades ausentes y deuda. Este plan conserva esa diferencia. Los resultados del harness externo son evidencia del auditor, no ejecuciones realizadas al redactar este documento. El ZIP de reproducciones y los CSV mencionados en el PDF no se han aportado aquí: crear fixtures equivalentes a partir de los escenarios descritos, o reutilizar esos materiales si se obtienen y revisan posteriormente.

La lectura del código confirma, entre otros puntos: esquema actual v12; `Install` convertido por minúsculas en `install` para gogdl; exclusión de sesiones locales solo para GOG en consultas de horas; importación Steam sin identidad de cuenta en `UpsertSteamGamesAsync`; recuperación de sesiones con fecha de reapertura; merge de horas sin su estado; cola sin identidad de cuenta; solución sin proyecto de comprobaciones; temporizador de ofertas sin llamada a Start. Esto no equivale a haber repetido las once reproducciones del auditor.

**Autorización de esta tarea:** investigar y documentar. No implementar estas propuestas automáticamente por leer el plan. No cambiar bibliotecas reales, cuentas, registro, versiones ni instaladores como parte de la planificación. No hacer commits sin confirmación explícita: lo exige `AGENTS.md`. Había además una carpeta `work/` sin seguimiento; conservarla.

## 2. Diagnóstico: qué debemos aprender

El problema principal no es la falta de funciones. Varias rutas correctas por separado contradicen las reglas cuando se combinan. Una copia cambia de grupo pero su descarga no; SQLite se restaura pero el manager sigue vivo; el contador remoto se actualiza pero su estado no; un escáner oficial modifica una instalación que pertenece a otro backend.

| Patrón observado | Ejemplos | Cambio preventivo |
|---|---|---|
| Identidad incompleta | Steam por AppID sin cuenta; trabajos sin cuenta; altas por título | Llevar identidad estable hasta la escritura o el efecto externo; nunca reconstruirla desde una etiqueta |
| Observación fragmentada | Valor de horas nuevo con estado antiguo; dato ausente interpretado como cero | Guardar valor, estado, origen, cuenta y fecha como una unidad |
| Dos autoridades incompatibles | SQLite restaurado frente a cola/sesiones en memoria | Un ciclo de mantenimiento compartido, drenaje y reconstrucción con generación de biblioteca |
| Propiedad de archivos inferida | Ruta gestionada sobrescrita por escaneo; borrado basado en historial | Recibo persistente de instalación independiente del historial |
| Política duplicada | Horas en varias consultas; acciones en escritorio/consola | Una política compartida con pruebas de contrato en cada consumidor |
| Integración sin prueba de frontera | Nombre CLI incorrecto aunque compile | Probar el parser del ejecutable incluido y sus formatos, sin descargar |
| Cobertura aparente | Build verde, suite abortada, modos especiales omitidos | Entrada única offline, informe por grupo y alcance explícito |
| Texto usado como dato | Errores clasificados por frases; opciones traducidas como identidad | Tipos y códigos persistentes; traducir únicamente al presentar |

Una corrección está incompleta si solo modifica la pantalla donde apareció el síntoma. Debe cubrir persistencia, memoria, reinicio y el siguiente evento relevante: sincronización, cambio de cuenta, agrupación o restauración.

## 3. Invariantes obligatorias

Estos identificadores deben aparecer en las pruebas y en las revisiones de las unidades afectadas.

| ID | Regla comprobable |
|---|---|
| INV-01 | Toda mutación de copia identifica `CopyId` y valida su pertenencia al juego. Título, posición de lista y etiqueta traducida no son identidad. |
| INV-02 | Propiedad y horas remotas pertenecen a proveedor + cuenta + identidad completa de producto/copia. A→B→A no pierde la observación de A. |
| INV-03 | Un contador remoto atribuible y conocido sustituye al respaldo local de esa copia en los totales. Las sesiones se conservan para actividad. |
| INV-04 | Ausente, desconocido, obsoleto y cero confirmado son estados distintos. Un fallo no destruye la última observación válida. |
| INV-05 | Valor, estado, cuenta, proveedor y fecha de una observación se escriben y combinan juntos. La fecha de sincronización de metadatos no decide la frescura de horas. |
| INV-06 | Cambiar de grupo conserva copias, sesiones, trabajos, cuenta y recibo de instalación de forma transaccional. |
| INV-07 | Tras reemplazar la biblioteca ninguna operación de su generación anterior escribe ni publica resultados. Ninguna credencial anterior vuelve a guardarse desde un callback tardío. |
| INV-08 | Solo el propietario de una instalación cambia sus rutas. El borrado exige recibo verificable y validación de rutas, no el último trabajo de descarga. |
| INV-09 | Una sesión cuenta solo intervalos observados del proceso de juego. Espera de perfil, autenticación y preparación no son juego. Cerrar la app no mata el juego. |
| INV-10 | Cuenta, identidad, instalación y capacidad se revalidan antes de cada efecto externo, también en Resume/Retry. |
| INV-11 | Escritorio, menú y consola consumen la misma capacidad por copia, con motivo de indisponibilidad. |
| INV-12 | Idioma de UI no cambia identidad, estado de negocio, país de tienda ni moneda. |
| INV-13 | Repetir sincronización o merge no duplica datos ni archivos aceptados. Reabrir no altera ese resultado. |
| INV-14 | Ninguna limpieza elimina datos legacy compatibles, archivos externos o imágenes aún referenciadas. |
| INV-15 | Build correcto no significa pruebas ejecutadas ni aceptación real. Cada evidencia declara versión, grupo y alcance. |

### Política de horas que debe quedar fijada antes de editar SQL

Para una copia y el ámbito de cuenta seleccionado:

```text
si existe observación remota válida y atribuible (Available o Stale):
    total_copia = segundos_remotos
si no existe:
    total_copia = suma de intervalos locales válidos de esa copia y ese ámbito
total_juego = suma(total_copia de cada copia)
actividad = intervalos locales observados, independiente del total remoto
```

`Stale` significa que se conserva una observación remota conocida y se advierte su antigüedad. No significa que se deba volver a sumar todo el historial local. Un valor remoto menor también puede ser una corrección legítima del proveedor: no aplicar `MAX` como solución universal.

Propuesta conservadora para cuentas: con B activa no usar las horas de A como horas de B; mostrar la propiedad ajena explícitamente. Sin cuenta activa se puede mostrar el último contador conservado como caché, indicando su procedencia, sin habilitar acciones autenticadas. No sumar las observaciones de A y B para una misma copia. Las sesiones nuevas gestionadas deben capturar su cuenta; las legacy sin cuenta permanecen como historial no atribuido y no se adjudican automáticamente a B. Añadir pruebas de esta decisión en U02 antes de propagarla.

## 4. Diseño objetivo y decisiones de implementación

Los nombres nuevos siguientes son propuestas; no existen todavía. Preferir ampliar un contrato existente si cumple la responsabilidad. Mantener WPF, MVVM y SQLite.

| Responsabilidad | Destino propuesto | Restricción |
|---|---|---|
| Observación y selección de horas | Modelo `PlaytimeObservation` y proyección común por copia | Reutilizar `GameCopyOwnership`; no añadir otro contador autoritativo paralelo |
| CLI y formatos por motor | Adaptadores `Gogdl`/`Legendary` detrás de runner inyectable | Construir argumentos con `ArgumentList`; no interpolar comandos de shell |
| Mantenimiento de biblioteca | Coordinador de ciclo de vida que reutilice `LibraryOperationGate` | Evitar espera de workers mientras se retiene el lock que necesitan para terminar |
| Identidad de instalación | Recibo persistente con copia estable, backend, cuenta y raíz | Su vida útil no depende de conservar el historial de descargas |
| Observación de partidas | Servicio común aprovechando `GameLaunchService` y `LocalProcessTree` | Separar cancelar descarga de dejar de observar un juego |
| Acción de copia | Resultado compartido de capacidades, ampliando `GameInstallService` | La vista no deduce propiedad ni protocolos por su cuenta |
| Errores | Categoría/código tipado, más traducción en presentación | SQL conserva representación explícita compatible |

No crear un gran framework ni extraer todas las clases parciales de golpe. Introducir cada frontera al corregir el fallo que la necesita. Una extracción debe eliminar una duplicación concreta y mantener el comportamiento observable.

### Migraciones y compatibilidad

1. La base actual es v12. Inspeccionar de nuevo `DatabaseMigrations.CurrentVersion` antes de implementar; otro trabajo puede haber añadido migraciones. No reservar números por anticipado ni modificar migraciones históricas.
2. Probables cambios aditivos: identidad/cuenta/generación de trabajos; recibos de instalación; último instante e intervalos observados de sesiones; atribución de cuenta en sesiones; exclusiones de reimportación. U02 decidirá si `GameCopyOwnership` necesita estado explícito adicional para representar la observación completa.
3. Agregar primero columnas/tablas y lectores compatibles; migrar datos inferibles de manera inequívoca. Trabajos antiguos sin cuenta verificable quedan bloqueados para revisión/reconexión, nunca ligados a la cuenta activa por conveniencia.
4. Steam antiguo sin procedencia fiable conserva un dato legacy no atribuido. No prometer recuperar las horas de A ya sobrescritas: solo otra sincronización válida de A o un backup con evidencia puede recuperarlas.
5. Una instalación antigua sin recibo no obtiene permiso de borrado por tener `InstallBackend`. Permitir verificación/adopción explícita con evidencia del motor y confirmación de la ruta; mientras tanto conservar archivos.
6. Para estados nuevos como `NeedsAccount` o `NeedsReview`, actualizar enum, modelo, serialización, consultas, propiedades Can*, localización y el CHECK de SQLite. La tabla actual no admite esos valores; reconstruirla transaccionalmente si hace falta, preservando índices y claves foráneas.
7. Mantener respaldo previo con la API SQLite, rollback de migración y rechazo de esquemas futuros. Probar v2→actual, v12→nuevo, reapertura, fallo intermedio y `PRAGMA foreign_key_check`.
8. Revisar exportación, replace y merge con cada campo nuevo. Credenciales, perfiles de motor y trabajos operativos no se convierten en portables por añadir columnas. Un recibo restaurado es evidencia histórica, no autorización automática para borrar en otro equipo.
9. No bajar `user_version` para simular rollback. Si cambia esquema, recuperar la copia previa usando una versión compatible y conservando la base nueva para diagnóstico.

## 5. Orden de trabajo y dependencias

Una unidad es un cambio revisable, no una autorización de commit. Evitar mezclar limpieza con reparación de integridad.

| Unidad | Hallazgos | Depende de | Resultado obligatorio |
|---|---|---|---|
| U00 | Línea base | Nada | Evidencia por grupo, datos temporales y contratos inventariados |
| U01 | LL-01, LL-20, LL-21, LL-22 | U00 | Verificación offline confiable y GOG usa comando aceptado |
| U02 | LL-02, LL-03, LL-08, parte de LL-30 | U01 | Observaciones por cuenta, política única de horas |
| U03 | LL-09, LL-10 | U02 | Recuperación y merge preservan observaciones e intervalos |
| U04 | LL-07 | U01 | Crear, añadir copia y editar dejan de confundirse |
| U05 | LL-06, LL-12, LL-15 | U02, U04 | Cuenta fijada en cola y propiedad verificable de archivos |
| U06 | LL-04, LL-05 | U05 | Restauración y organización coordinadas con servicios vivos |
| U07 | LL-11, LL-17 | U03, U05, U06 | Sesiones gestionadas observables y lanzamientos deduplicados |
| U08 | LL-13, LL-14 | U01, U05 | Idiomas reales y espacio de instalación fiables |
| U09 | LL-16, LL-18, resto de LL-30 | U02, U05, U07, U08 | Capacidades y fallos coherentes en ambas interfaces |
| U10 | LL-19, LL-23, LL-24 | U04, U06, U09 | Organización completa, caducidad e idioma coherentes |
| U11 | LL-25, LL-26 | U02, U04 | Lecturas y sugerencias con presupuestos medidos |
| U12 | LL-27, LL-28, LL-34 | U03, contratos de U01 | Medios y HTTP con límites comprobables |
| U13 | LL-29, LL-31, LL-32, LL-33 | Correcciones funcionales pertinentes | Consolidación, documentación y empaquetado reproducible |
| U14 | Aceptación externa | U01–U13 | Evidencia real por proveedor/dispositivo y límites publicados |

U01 restaura la utilidad de las pruebas antes de tocar datos. Todos los P1 deben cerrarse antes de declarar aceptadas las funciones afectadas. LL-28 y LL-34 pueden adelantarse tras U01 si se necesita reducir exposición a entradas externas; no requieren esperar a la limpieza. No usar la tabla para posponer un arreglo pequeño urgente, pero conservar sus dependencias de integridad.

## 6. Protocolo de ejecución para un modelo menos potente

Para cada unidad, seguir estos pasos literalmente:

1. Leer `AGENTS.md`, este documento y `git status --short --branch`. Registrar HEAD. No sobrescribir archivos que ya tenían cambios.
2. Leer la ficha LL correspondiente y localizar métodos con `rg`. Los números de línea del PDF solo son referencias del commit auditado: buscar símbolos actuales.
3. Enumerar consumidores de los datos que se tocarán: importación, lectura, UI, cola, backup, migración y reinicio. Anotar cuál aplica a esta unidad.
4. Crear una fixture pequeña de regresión que llame a API productiva. Ejecutarla antes de cambiar producción y registrar el fallo esperado. Evitar reflexión si se puede inyectar una dependencia o probar un contrato público.
5. Escribir qué invariante se corrige y qué comportamiento legacy debe sobrevivir. Si falta una decisión de producto, aplicar la propuesta conservadora documentada; elevar solo decisiones que no puedan resolverse sin alterar alcance o datos del usuario.
6. Implementar el cambio mínimo completo: persistencia, memoria, presentación y migración pertinentes. No añadir condiciones diferentes en cada pantalla.
7. Ejecutar regresión focal, pruebas del área y pruebas de fronteras relacionadas. Comprobar también fallo, cancelación, repetición y reapertura cuando exista estado persistente.
8. Revisar diff: ningún secreto, dato de usuario, cambio de versión, binario incidental ni eliminación de compatibilidad. Actualizar la matriz de cierre con evidencia, no solo con «hecho».
9. Entregar resumen del problema, comportamiento nuevo, comandos y resultado, limitaciones. No hacer commit; si se solicita, preparar resumen concreto y pedir la confirmación exigida por `AGENTS.md`.
10. Avanzar a la siguiente unidad solo cuando su dependencia esté verde o cuando se documente una separación que permita verificarla por sí misma. No saltarse pruebas fallidas para presentar un verde global.

No corregir un test cambiando su esperado al resultado actual sin comprobar el requisito. LL-20 es un problema del entorno de prueba; LL-21 requiere fijar el contrato del teclado; LL-02 es un problema de producción aunque una prueba previa no lo detectara.

## 7. Fichas de implementación por hallazgo

### LL-01 · P1 · Contrato inicial de gogdl — U01

**Base:** PDF p. 5. Reproducido por el auditor con el binario incluido; rama confirmada por lectura local. **Entradas:** `Services/Downloads/DownloadQueueManager.cs`, `DownloadEngineProcessRunner.cs`, fuentes ZIP de gogdl y `GameInstallChecks.cs`.

1. Extraer construcción de argumentos GOG a adaptador verificable. Mapear `Install→download`, `Update→update`, `Repair→repair`; rechazar operaciones no admitidas.
2. Revisar en `gogdl/args.py` y `gogdl/cli.py` del ZIP todos los flags que se envían, no solo el verbo. Hacer lo mismo con Legendary para las operaciones que use LauncherLess.
3. Probar `--help` y ayuda de cada subcomando del ejecutable empaquetado desde un perfil temporal vacío, con timeout y sin credenciales. Verificar que no se obtiene «invalid choice» ni flags desconocidos. La ayuda por sí sola no valida todos los argumentos; contrastar también el parser de las fuentes incluidas.
4. Con runner simulado, probar cola completa y código de salida distinto de cero. Conservar categoría y salida técnica saneada y acotada; no registrar tokens.

**Cierre:** contrato CLI offline válido y fixture Queued→Downloading→Completed. La descarga real de un juego GOG queda para U14 y no se presume por pasar el parser. **Evitar:** renombrar la operación persistida `Install` a `download`; la traducción pertenece al adaptador.

### LL-02 · P1 · Doble cómputo Epic — U02

**Base:** PDF p. 5. Fixture del auditor: remoto 900 + local 300 produce 1200. **Entradas:** `Infrastructure/LibraryStore.cs`, `LibraryStore.Activity.cs`, agregados de perfil y `MediaChecks.cs`/`LocalSessionChecks.cs`.

1. Localizar todas las sumas de `PlaytimeSeconds` y `DurationSeconds`. Inventariar biblioteca, copias, detalles, perfil, top/rankings, orden y consola.
2. Implementar la política de §3 en una proyección/constructor SQL común por copia o una única fuente equivalente. Evitar cargar todo en memoria como atajo si degrada bibliotecas grandes.
3. Aplicar la misma regla a Epic y GOG con `Available` y `Stale`; preservar sesiones en la actividad. Excluir contadores de otra cuenta.
4. Probar remoto 900/local 300→900; remoto desconocido→300; remoto cero conocido→0; remoto Stale 900→900. Repetir sync y A→B→A.

**Cierre:** todas las superficies coinciden y la actividad sigue mostrando los 300 segundos locales observados. **Evitar:** borrar sesiones o prohibir seguimiento Epic para ocultar el doble cómputo.

### LL-03 · P1 · Steam por cuenta — U02

**Base:** PDF p. 6. **Entradas:** `SteamIntegrationService.SaveLibrarySnapshotAsync`, `LibraryStore.UpsertSteamGamesAsync`, `LibraryStore.AccountLibraries.cs`, `GameCopyOwnership`, pruebas de cuentas y Steam.

1. Llevar `steamId` hasta el almacenamiento de biblioteca. Reutilizar cuentas y ownership existentes; `EnsureAchievementAccountAsync` no sustituye un snapshot de propiedad.
2. Confirmar completitud antes de aplicar ausencias. En una transacción, registrar presencia, observación de horas por cuenta y último snapshot válido; actualizar la proyección activa coherentemente.
3. Cambiar/desconectar cuenta conserva juegos, sesiones y observaciones. Distinguir `CurrentAccount`, `OtherAccount`, `Missing` y `Disconnected` sin clasificar Steam legado como propiedad local confirmada.
4. Tratar los contadores legacy sin identidad como no atribuidos hasta una importación válida, sin inventar su cuenta ni perder el valor histórico disponible.

**Pruebas/cierre:** A Shared=600/OnlyA=1200; B Shared=60; A otra vez=600. OnlyA se asocia a A. Privado/incompleto no marca ausencias ni destruye horas. Las capacidades de instalación respetan ownership. Probar Steam con API y sesión web.

### LL-04 · P1 · Restauración y estado en memoria — U06

**Base:** PDF p. 6. Estado residual reproducido por auditor; carrera con descarga activa deducida por lectura. **Entradas:** `MainWindow.xaml.cs` restauración, `MainWindow.Sync.cs:EnterBackupMaintenanceAsync`, `LibraryBackupService`, cola, perfiles, sesiones Epic y VM.

1. Crear un único caso de uso de restauración para todos los puntos de entrada. Validar backup y preparar recuperación antes del intercambio; impedir nuevas operaciones mientras se entra en mantenimiento.
2. Detener planificación de sync y cola; cancelar operaciones de descarga de forma controlada y esperar su persistencia final. Para juegos observados en ejecución, bloquear restauración con explicación hasta que termine la sesión; no matar juegos para permitirla. Puede ampliarse posteriormente con separación segura de la observación.
3. **Orden de locks:** cerrar admisión, solicitar parada, drenar sin retener `LibraryOperationGate`, adquirir exclusión para intercambiar. Un worker que necesita guardar su estado no puede esperar un lock retenido por quien lo está drenando. Añadir una prueba de este interbloqueo.
4. Desuscribir callbacks e incrementar generación de biblioteca. Usar generación en commits/publicaciones tardías. Invalidar `EpicSessionManager` mediante su `InvalidateAsync` existente y desechar/reconstruir cola/perfiles/cachés/VM necesarios; verificar todos los vaults, no solo Epic.
5. Completar replace/merge, recargar estado y liberar admisión solo con servicios coherentes. Si falla el intercambio, restaurar backup de recuperación y reconstruir desde la base efectiva. Si no es seguro continuar, mantener mantenimiento y ofrecer reapertura controlada.

**Cierre:** Paused, Downloading y SetupPending no dejan managers antiguos; callback demorado no escribe en IDs reutilizados ni resucita secretos. Probar fallo antes/después del intercambio y rollback. `LoadAsync` por sí solo no demuestra reconstrucción.

### LL-05 · P1 · Agrupar/separar con descargas — U06

**Base:** PDF p. 7. Fusión reproducida; separación por lectura. **Entradas:** `LibraryStore.Organization.cs`, `LibraryStore.Downloads.cs`, esquema `DownloadJobs`, `GameGroupManagerWindow.cs` y cola.

1. Bloquear reorganización de copias con operación activa mediante el mismo coordinador de admisión. La consulta de estado aislada no basta si un worker puede arrancar entre comprobar y modificar.
2. En una transacción mover `DownloadJobs.GameId` junto con copias/sesiones, antes de borrar el juego absorbido. En split actualizar solo trabajos de las copias seleccionadas. Mantener cuenta, ruta, recibo e identidad del trabajo.
3. Recargar los jobs del manager tras commit: `DownloadJob.GameId` es actualmente de solo lectura. `SaveDownloadJobAsync` actualiza únicamente estado/progreso en ON CONFLICT, por lo que persistir el objeto viejo no arregla identidad y puede reintroducir inconsistencias.
4. Mantener por ahora `GameId` redundante pero comprobar que coincide con `GameCopies.GameId`. Eliminarlo sería una migración posterior, con todas las consultas y compatibilidad revisadas.

**Cierre:** Paused→merge/split→reinicio→resume conserva JobId, CopyId, cuenta y destino. Fallo intermedio revierte todo. Ningún cascade borra tareas de copias supervivientes.

### LL-06 · P1 · Propiedad de rutas gestionadas — U05

**Base:** PDF p. 7. **Entradas:** `UpsertInstalledGamesAsync`, reconciliación Epic, `LibraryStore.Downloads.cs`, desinstalación gestionada.

1. Separar observación del cliente oficial de la instalación gestionada. El escáner no modifica rutas con backend Legendary/Gogdl; comprobar también el camino GOG.
2. Persistir recibo estable al aceptar instalación: identificador propio, CopyStableId, identidad de proveedor, backend, cuenta, raíz autorizada, directorio, evidencia/manifiesto y revisión. No incluir secretos.
3. Usar el recibo al actualizar, reparar, limpiar parciales y desinstalar. Si falta o discrepa, bloquear borrado y conservar archivos; nunca deducir raíz del padre de WorkingDirectory.
4. Para la primera corrección, conservar instalación gestionada y señalar coexistencia oficial detectada sin sustituirla. Soporte simultáneo seleccionable requiere modelo explícito de instalaciones; no crear dos copias que dupliquen horas de una misma adquisición.

**Cierre:** managed/official coexisten sin cambio silencioso; borrar historial no cambia permiso ni destino. Probar rutas hermanas, mayúsculas, raíz igual al destino, enlaces/reparse points y recibo obsoleto con filesystem simulado o carpetas desechables. Mantener validaciones de `DeleteGameFolderSafely`.

### LL-07 · P1 · Alta y edición identificadas — U04

**Base:** PDF p. 8. **Entradas:** `SaveGameAsync`, `UpsertLocalCopyAsync`, importación Steam, `GameEditorWindow.cs`, `AddGameWindow` y organización.

1. Separar casos CrearJuego, AñadirCopia(GameId) y EditarCopia(GameId,CopyId). Quitar la conversión automática de alta a edición por título.
2. Cambiar actualizaciones de todas las copias Equipo a `WHERE Id=$copy AND GameId=$game`, validando filas afectadas. Distinguir campos del juego de los de copia en el editor.
3. Revisar todos los importadores: título igual solo propone coincidencia, no autoriza cambiar plataforma, edición u organización. Mantener agrupación automática únicamente con identidad equivalente inequívoca y política de plataforma/edición explícita.
4. Preservar etiquetas, colecciones, portadas y overrides al añadir una copia. La edición de organización debe ser una intención independiente.

**Cierre:** Same Windows y Same SNES quedan separados. Dos rutas locales en un grupo permanecen diferentes; editar una no modifica otra. Importación Steam no absorbe consola/remaster. No separar retrospectivamente grupos existentes por heurística: ofrecer revisión, sin perder IDs/historial.

### LL-08 · P1 · Steam incompleto no es cero — U02

**Base:** PDF p. 8. **Entradas:** `SteamWebApiClient.ParseOwnedGames`, ambas rutas GetOwnedGames y sus fixtures HTTP.

1. Compartir validación estructural: objeto response, array, recuento, AppID, tipos y rangos. Diferenciar biblioteca explícitamente vacía de respuesta privada/incompleta; fijar fixture del formato vacío admitido antes de aceptarlo.
2. Rechazar snapshot incompleto antes de cualquier escritura, conservando la última observación. Esta es la opción inicial más sencilla; admitir datos parciales requeriría un contrato de completitud explícito, no un bool permisivo.
3. Validar `playtime_forever` numérico entero, no negativo y multiplicación checked por 60; validar timestamps fuera de rango. Ausente/null/string/overflow producen error tipado recuperable.

**Cierre:** 600 previo permanece 600 ante esas entradas y no se actualiza su fecha como si hubiera dato nuevo; puede señalarse Stale. Cero explícito válido se guarda como cero. Probar idéntico resultado con API y token web. Un snapshot rechazado no marca juegos Missing.

### LL-09 · P1 · Recuperación de actividad — U03

**Base:** PDF p. 9. **Entradas:** `LibraryStore.InitializeAsync`, checkpoints/finish de sesiones, `ActivityTimeline.cs`, `LocalSessionChecks.cs` y backups de sesiones.

1. Añadir `LastObservedAtUtc` y, para suspensión/pausas, intervalos observados. Guardar duración e instante de checkpoint atómicamente; usar tiempo monotónico para medir y UTC para ubicar.
2. Al recuperar Running cerrar en el último instante observado, nunca en la reapertura. Legacy sin instante: estimar como inicio+duración, acotar entradas inválidas y marcar la recuperación estimada. No presentar precisión que no existe.
3. Hacer que ActivityTimeline reparta intervalos reales, no duración sobre huecos desconocidos. Conservar conversión de límites de día y zona horaria.

**Cierre:** sesión fija de enero + reapertura una semana/mes después aporta cero al periodo reciente que no la solapa. Usar reloj fijo, no los «80 segundos» dependientes de la fecha del auditor. Probar cero, medianoche, DST, suspensión, checkpoints y merge de respaldo antiguo.

### LL-10 · P1 · Merge de observaciones — U03

**Base:** PDF p. 9. **Entradas:** `LibraryBackupService.MergeCollectionsAndCopiesAsync`, merge de `GameCopyOwnership` y previews de restore.

1. Definir comparación por proveedor/cuenta/copia y fecha propia de observación. No usar exclusivamente LastSyncedAtUtc ni escoger campos con subconsultas que puedan seleccionar filas distintas.
2. Seleccionar una observación ganadora completa: segundos, disponibilidad, cuenta, procedencia y fecha. Aplicarla a ownership y proyección de copia en la misma transacción.
3. Una ausencia posterior no reemplaza un dato válido; fecha nula no se convierte en «ahora». Ante igualdad conflictiva conservar destino y registrar conflicto en preview, sin sumar valores.
4. Normalizar backups antiguos con estado incompleto de forma conservadora; conservar sesiones e IDs estables. No activar cuentas importadas ni restaurar secretos.

**Cierre:** GOG Unknown/local300 + respaldo Available/remoto900→900/Available. Repetir merge, reiniciar y sincronizar mantiene coherencia. Probar respaldo viejo/nuevo, dos cuentas, cero y fecha nula; también sesiones e imágenes compartidas.

### LL-11 · P1 · Seguimiento de juego gestionado — U07

**Base:** PDF p. 10. Diseño comprobado por lectura; comportamiento real de procesos/tuberías pendiente. **Entradas:** `DownloadQueueManager.LaunchAsync`, runner/perfiles, `GameLaunchService`, `LocalProcessTree` y cierre de MainWindow.

1. Registrar operación Preparing/Waiting sin crear PlaySession. Adquirir perfil, autenticar y ejecutar prerrequisitos antes de considerar juego observado.
2. Obtener del motor el destino/identidad de lanzamiento mediante contratos de sus fuentes; observar proceso real y descendientes verificables. No usar solo nombre de exe ni duración del proceso Legendary como identidad de partida. Validar PID + instante de creación para evitar reutilización.
3. Reutilizar servicio común de sesiones con checkpoints de cinco segundos y flush final. Registrar cuenta e instalación. Si no se puede observar el juego con fiabilidad, mostrar lanzamiento solicitado sin inventar sesión.
4. No mantener lock de perfil durante toda la partida. Separar runner de motor descargador, que puede cancelar su árbol, de observación de juego, que no lo mata al cerrar. Registrar y drenar observadores activos sin esperar a que el usuario termine la partida al cerrar la app.

**Cierre:** fixtures ejecutables padre/hijo, espera de lock sin horas, cierre/caída, suspensión y descarga simultánea. U14 medirá un juego real de cada engine, incluyendo tuberías heredadas; no dar por demostrada una duración universal.

### LL-12 · P1 · Identidad de trabajos — U05

**Base:** PDF pp. 10–11. **Entradas:** `DownloadJob`, tabla, enqueue/resume/retry/worker, sesión Epic y perfil GOG.

1. Capturar al encolar: proveedor, ExternalAccountId o vínculo inequívoco a cuenta, identidad completa Epic, CopyStableId, biblioteca/generación e instalación/recibo esperado. Mantener PK locales como enlaces, no como única defensa ante restore.
2. Antes de pasar a ejecución y antes de confirmar instalación, releer copia, ownership, cuenta activa, destino y recibo. Ejecutar esa validación coordinada con cambio de cuenta y reorganización para evitar carreras.
3. Cuenta distinta→NeedsAccount; copia/recibo incompatible→NeedsReview. No arrancar procesos ni sembrar credenciales en esos estados. Actualizar esquema CHECK y capacidades de UI como indica §4.
4. Resume/Retry usa la misma validación que la ejecución inicial. Un job legacy sin cuenta verificable no se adopta silenciosamente.

**Cierre:** A encola; B activa; reanudar no invoca runner. Volver A permite continuar tras revalidación. Callback de una generación vieja, identidad Epic incompleta o CopyId reutilizado no actúa. Prueba debe demostrar también ausencia de efectos externos.

### LL-13 · P2 · Idioma de contenido — U08

**Base:** PDF p. 11. **Entradas:** `DownloadSetupWindow.xaml.cs`, enqueue, adaptadores, estimación y localización.

1. Crear código de idioma de contenido independiente de `LocalizationService.NormalizeCode`. Obtener idiomas/componentes admitidos desde manifiesto/metadatos de cada engine.
2. Persistir el código elegido y traducirlo al formato del motor. Para Legendary verificar relación entre idioma, selección de componentes y flags: `--skip-sdl` no debe anular la elección prometida. Si no existe soporte verificable, deshabilitar selector con explicación.
3. Recalcular estimación al cambiar selección con cancelación y revisión del diálogo; descartar respuesta tardía de idioma anterior. Revalidar soporte al ejecutar.

**Cierre:** de-DE, francés y japonés no cambian a en-US; un idioma no admitido se rechaza explícitamente. Runner recibe selección correcta, también después de reinicio. La cifra mostrada corresponde a la selección actual.

### LL-14 · P2 · Espacio de descarga e instalación — U08

**Base:** PDF pp. 11–12. **Entradas:** `ParseEstimatedSize`, diálogo, worker y formatos reales incluidos de los motores.

1. Sustituir long ambiguo por resultado con DownloadBytes, InstalledBytes, TemporaryBytes, RequiredFreeBytes, nivel de certeza y volumen afectado. Admitir desconocido explícito; usar aritmética checked.
2. Parsear esquemas por motor, agregando productos/componentes elegidos sin doble contar totales y subcomponentes. Para Update/Repair incluir espacio temporal y el volumen real donde se usa.
3. Mostrar transferencia y espacio requerido separados; reconsultar espacio al comenzar. Si estimación es desconocida, no declarar que cabe basándose en tamaño comprimido; mostrarlo y usar preflight verificable del motor.

**Cierre:** fixture download=100/disk=1000/free=500 bloquea por espacio; prueba con dependencias, idioma adicional, overflow, reparación y actualización. Cambiar unidad entre preview y ejecución vuelve a validar.

### LL-15 · P2 · Identidad y desconexión GOG — U05

**Base:** PDF p. 12. **Entradas:** `GogAuthorization.cs`, `DownloadEngineProfileHost.cs`, `LibraryStore.Storefronts.cs`, descargas/conexiones.

1. Validar identidad de autorización mediante respuesta/perfil oficial soportado por el flujo y contrato del motor. No deducirla de que exista refresh_token ni asumir que una cuenta tiene el juego porque el login termina.
2. Guardar asociación de perfil cifrado a proveedor/cuenta; comparar con cuenta propietaria del trabajo y mostrar estado coincidente, distinto o no verificado. Si falta evidencia, bloquear descarga con motivo.
3. Añadir desconexión explícita de autorización de descargas: cerrar admisión, drenar operaciones dependientes, invalidar memoria y eliminar material renovable persistido/temporal. Los finally de perfiles no deben volver a guardar credenciales revocadas; aplicar generación de autorización.
4. Conservar separadas compra, biblioteca y descargas, explicando qué ámbito desconecta la acción. No cerrar sesión de compras como efecto colateral.

**Cierre:** biblioteca A/autorización B no figura lista para descargar A; desconectar y reiniciar no recupera tokens. Juegos/historial permanecen y los trabajos requieren reconexión.

### LL-16 · P2 · Capacidades de copia compartidas — U09

**Base:** PDF pp. 12–13. **Entradas:** `GameInstallService`, `MainViewModel.Epic.cs`, `MainViewModel.cs`, `MainWindow.LibraryPresentation.cs` y detalles/consola.

1. Resultado común con acción semántica, habilitación, motivo/código, destino tipado y requisitos. Traducir etiqueta al presentar. Ampliar contratos existentes; no crear otra política paralela.
2. Localizar SelectedLaunchLabel, CopyActionLabel, CanExecute, menú y consola; sustituir decisiones por ese resultado. Incluir ejecución gestionada, instalación, cliente oficial, tienda y acciones no disponibles.
3. Invalidar capacidad por cambio de copia/cuenta, escaneo, cola y archivos. Revalidar al ejecutar porque la vista puede estar obsoleta.

**Cierre:** tabla de proveedores×instalado/desconocido/otra cuenta/desconectado/ID incompleto/archivo o ROM ausente produce igual acción en escritorio/contexto/consola. Prueba verifica runner/protocolo además de etiqueta. UI no queda habilitada solo por SelectedGame no nulo.

### LL-17 · P2 · Reserva antes de lanzar — U07

**Base:** PDF p. 13. **Entradas:** `GameLaunchService`, protocolo Rockstar/Steam/Epic y lanzamientos gestionados.

1. Reservar por CopyId e identidad de biblioteca antes de `Process.Start` o protocolo, para todas las ramas. Compartir reserva con el lanzamiento gestionado.
2. Estados: LaunchRequested→Observed→Finished, o Failed/TimedOut cuando no se observa. La ausencia de observabilidad no permite bloquear para siempre: usar timeout tipado y reloj inyectable.
3. Liberar reserva en error/cancelación de preparación y al finalizar observación. No permitir que la devolución inmediata del protocolo libere la reserva prematuramente.

**Cierre:** ráfaga produce una orden; fallo o fin permite otra. Probar Rockstar, protocolos inexistentes, timeout, dos copias diferentes y dos superficies pidiendo la misma copia. AsyncRelayCommand por sí solo no resuelve el problema.

### LL-18 · P2 · Frontera de errores async — U09

**Base:** PDF pp. 13–14. **Entradas:** `RelayCommand.cs`, favoritos/ocultos, callbacks de Dispatcher y refresh.

1. Separar `ExecuteAsync` awaitable, que permite comprobar errores técnicos, del puente `ICommand.Execute` async void, que captura y notifica mediante manejador explícito.
2. Tratar cancelación solicitada como cancelación; clasificar almacenamiento, autenticación y protocolo por tipo. Mantener diagnóstico acotado y no ocultar fallos con catch vacío.
3. En favorito/oculto, aplicar estado visual tras commit o revertirlo si la escritura falla. Restaurar IsExecuting/CanExecute y foco de manera consistente.
4. Inventariar callbacks async void y fire-and-forget; añadir frontera donde corresponda. Un manejador global WPF no sustituye recuperación local.

**Cierre:** fallo SQLite inyectado conserva valor previo y ventana operativa, muestra error útil y permite reintento. Probar cancelación y error en refresco posterior sin marcar falsamente fallida una escritura ya confirmada.

### LL-19 · P2 · Retirar copias y gestionar colecciones — U10

**Base:** PDF p. 14. Es una capacidad anunciada ausente, no un fallo de una operación existente. **Entradas:** `GameGroupManagerWindow`, `LibraryStore.GameEditing.cs`, organización, presets/filtros y sincronización.

1. Implementar retirar copia con preview del alcance. Decisión propuesta: conservar historial y archivos por defecto mediante baja lógica/exclusión de importación; borrar historial sería una operación independiente explícita. Si es la última copia, conservar un registro archivado mientras tenga historial, con comportamiento visible definido.
2. Persistir exclusión por identidad completa de proveedor y ámbito de cuenta adecuado para evitar reimportación automática. Ofrecer restaurar copia y respetar exclusión en todos los importadores. No confundir con ocultar juego completo ni desinstalar.
3. Bloquear retiro de copia con partida/operación activa y resolver jobs pausados de forma explícita sin borrar parciales por sorpresa.
4. Añadir renombrar/borrar colección por identidad estable. Borrar solo membresías; reparar filtros guardados/preferencias dependientes. Validar vacío, duplicado y nombres reservados.

**Cierre:** retirar una de dos copias conserva otra, sesiones y archivos, incluso tras sync/reinicio/merge. Renombrar preserva selección; borrar conserva juegos. Hasta entregar esta unidad, documentar la capacidad como pendiente sin editar ahora la especificación preexistente del usuario.

### LL-20 · P2 · Pruebas independientes del idioma — U01

**Base:** PDF pp. 14–15. **Entradas:** `MediaChecks.cs`, `LocalizationChecks.cs`, `Program.cs`.

1. Separar aserciones semánticas de traducción. Para texto, establecer y restaurar idioma/culturas con scope incluso si falla la prueba.
2. Ejecutar mismos grupos en en-US y es-ES desde entrada reproducible. No cambiar idioma por defecto del producto para satisfacer una expectativa española.
3. Reportar fallos por grupo y continuar grupos independientes, con exit code global no cero. Aislar también estado estático para que continuar no contamine pruebas posteriores.

**Cierre:** comando normal completa ambos idiomas y reporta todos los grupos realmente ejecutados. Un fallo localizado no impide ver resultados de ofertas y resiliencia. No exigir una cifra fija de assertions como sustituto de cobertura.

### LL-21 · P2 · Contrato del teclado — U01

**Base:** PDF p. 15. **Entradas:** `ConsoleVirtualKeyboard.cs`, `ControllerChecks.cs`, browser/tiendas y campos de cabecera.

1. Fijar contrato actual: teclado abre con primera fila numérica y selección inicial en «1» si se conserva la disposición existente. Documentarlo antes de cambiar esperado º/~.
2. Probar insertar «1» en apertura, mover cursor, borrar, shift, símbolos, selección de texto e idioma; las expectativas describen comportamiento, no se calculan leyendo la misma matriz del producto.
3. Reanudar toda la suite después de la aserción antigua. Separar resultados de input simulado, WPF, WebView2 y hardware.

**Cierre:** suite completa en ambos idiomas, foco recuperado tras cerrar teclado y ausencia de pulsación duplicada. No afirmar validación física por inicializar SDL.

### LL-22 · P2 · Verificación Windows obligatoria — U01

**Base:** PDF pp. 15–16. **Entradas:** `LauncherLess.slnx`, csproj de checks y dispatcher de `Program.cs`; workflow/entrada de verificación nuevos.

1. Incluir proyecto Checks en solución. Añadir script Windows de verificación que construya y ejecute grupos offline con lista explícita y resultados por grupo.
2. Crear modo agregado offline, con idioma explícito y salida estructurada/JUnit o JSON. No basta `dotnet test`: el proyecto actual es un ejecutable personalizado. Migrar pruebas puras a framework estándar solo si ayuda; conservar runners STA para WPF.
3. Añadir CI Windows con SDK fijado compatible, build, grupos offline, contratos CLI y artefactos saneados de fallo. Smoke WPF exige escritorio interactivo adecuado; si el runner no lo permite, declarar ese grupo pendiente y exigir evidencia de un runner Windows apto antes de entrega.
4. Mantener cuentas/live/instalaciones reales fuera del modo agregado. Ningún flag desconocido debe caer silenciosamente en la suite general; rechazarlo con ayuda y exit code no cero.

**Cierre:** una verificación limpia falla deliberadamente si se rompe el verbo GOG o una invariante; reporta grupos omitidos. Build de solución y ejecución real de checks son pasos separados verificables.

### LL-23 · P2 · Caducidad visible de ofertas — U10

**Base:** PDF p. 16. **Entradas:** `ControllerWindow.Store.cs`, navegación Go/Render y `ControllerStoreCatalogService`.

1. Conectar timer al entrar/mostrar Ofertas; detenerlo al salir, ocultar o cerrar. Mantener una sola instancia y evaluar al volver del segundo plano.
2. Recalcular snapshot local con reloj inyectable sin red. No reconstruir toda la pantalla si basta actualizar los elementos afectados; conservar foco por ID.

**Cierre:** reloj cruza fin/inicio de promoción con pantalla inmóvil y el estado cambia en el siguiente tick previsto. Entrar/salir repetidamente no acumula callbacks ni timers. No eliminar este método por aparecer sin consumidores.

### LL-24 · P2 · Idioma, formato y región — U10

**Base:** PDF pp. 16–17. **Entradas:** `MainViewModel.LibraryPresentation.cs`, `RefreshLocalizedPresentation`, `LocalizationService` y consultas Steam/ofertas.

1. Modelar periodos con ActivityPeriod/ID estable y etiqueta traducible; reconstruir etiquetas y notificar conservando periodo seleccionado.
2. Política propuesta: idioma UI cambia CurrentUICulture; formato regional conserva preferencia/sistema; país/moneda de tienda provienen de configuración regional explícita, no de cambiar idioma. Auditar `RegionInfo.CurrentRegion` y `ProviderCulture` para que no reintroduzcan acoplamiento.
3. Refrescar todos los selectores/estados materializados, no solo periodos. Invalidar cachés de consulta por país/moneda cuando esos valores cambien explícitamente.

**Cierre:** Windows ES, UI en→es→en mantiene país ES y moneda; periodos conservan selección y todas las etiquetas cambian sin reiniciar. Probar también formato de fechas/números y filtros guardados.

### LL-25 · P2 · Lecturas sin escaneo implícito — U11

**Base:** PDF p. 17. Medición del auditor con mitigaciones existentes; no atribuir todo el coste al dispatcher. **Entradas:** `ReadGamesAsync`, `SteamInstallationScanner`, `LibraryStore.Activity.cs`, perfil y `PerformanceChecks.cs`.

1. Separar snapshot de instalaciones de materialización de juegos. Invalidar por escaneo solicitado, operación de instalación y cambios detectados/TTL documentado, sin escanear disco por cada lectura de perfil.
2. Filtrar sesiones en SQL por solapamiento con periodo, manteniendo sesiones que empezaron antes pero terminan dentro. Añadir índices mediante medición del plan de consulta.
3. Encapsular lecturas pesadas fuera del dispatcher con cancelación y aplicación de resultados por revisión/selección vigente. Conservar Task.Run actual hasta demostrar sustitución equivalente.

**Cierre:** benchmark 1000/10000 juegos y muchas sesiones mide mediana/p95, ocupación dispatcher, asignaciones y cancelación. Presupuesto propuesto: trabajo continuo en dispatcher <16 ms y cancelación cooperativa <250 ms en fixture; calibrar tiempo total contra hardware de referencia antes de fijarlo en CI. Mantener exactitud de zonas y medianoche.

### LL-26 · P2 · Sugerencias sin todos los pares — U11

**Base:** PDF pp. 17–18. Complejidad por lectura, no latencia medida de 10000 juegos. **Entradas:** `GetDuplicateSuggestionsAsync`, normalización/distancia y diálogo de agrupación.

1. Cargar una vez snapshot identificado por revisión de catálogo. Precalcular normalización, plataforma, tokens y marcadores de edición.
2. Formar candidatos por bloques compatibles antes de distancia. Usar distancia acotada, buffers reutilizables y top-K incremental. Cancelar dentro del bucle; no solo antes de iniciarlo.
3. Comparar salida con corpus etiquetado conservador para evitar nuevas sugerencias erróneas o pérdida injustificada de candidatas. No convertir sugerencias en merge automático.

**Cierre:** 1000/10000 títulos, cancelación, memoria y número de comparaciones registrados. Evitar barrido de aproximadamente 50 millones de pares para 10000 juegos; conservar separación de plataformas/ediciones. No repetir cálculo si no cambia revisión.

### LL-27 · P2 · Ciclo de imágenes — U12

**Base:** PDF p. 18. **Entradas:** `MetadataImageStore`, restore/merge, referencias de imágenes en todas las tablas y split.

1. Inventariar rutas administradas y referencias desde Games, metadata, copias, logros y demás cachés pertinentes. Distinguir archivos externos del usuario de medios gestionados.
2. Preparar medios en staging, decidir filas ganadoras y publicar solo aceptados; eliminar preparados descartados. Proponer nombres por hash de contenido para hacer repetición de merge idempotente también en disco.
3. Recolector mark/sweep con periodo de gracia, raíces verificadas y protección de archivos preparados/en uso. Compartir coordinación con backup/restore para no limpiar durante materialización.

**Cierre:** cien reemplazos y merge repetido tienen crecimiento acotado tras retención; split con imagen compartida impide borrado mientras quede referencia. Fallo/cancelación limpia staging y no elimina medios vigentes ni rutas ajenas. Mantener finally de `.part`.

### LL-28 · P2 · Presupuesto de decodificación — U12

**Base:** PDF pp. 18–19. Riesgo de recursos, sin OOM reproducido. **Entradas:** `AchievementIconCache.cs`, validaciones de MetadataImageStore y carga WPF.

1. Validar dimensiones y formato mediante cabecera/metadata antes de decodificación completa; revisar que la API elegida no materializa píxeles al consultar tamaño.
2. Fijar presupuestos por rol. Propuesta inicial para iconos: máximo fuente 2048×2048, thumbnail ≤256×256, cola limitada y presupuesto agregado de memoria de decodificación. Medir compatibilidad real antes de congelar límites; 3 MB comprimidos no acotan píxeles.
3. Rechazar cabeceras excesivas, truncadas o inconsistentes con fallback legible. Conservar límites de bytes, concurrencia y descarga sin credenciales.

**Cierre:** fixture de dimensiones enormes se rechaza antes de cargar píxeles; muchas imágenes no disparan memoria sin límite. Probar orientación, formatos soportados y paralelismo. No generar un bitmap gigante para comprobar el rechazo.

### LL-29 · P2 · Extracción gradual de responsabilidades — U13

**Base:** PDF p. 19. **Entradas:** parciales de ControllerWindow, MainViewModel y LibraryStore.

1. Aprovechar extracciones de U02/U05/U06/U07/U09: política de horas, adaptadores, ciclo de biblioteca, sesiones y capacidades. Cada regla tiene una autoridad comprobable.
2. Después extraer navegación de consola con estado explícito de página, retorno y foco por ID. Mantener vistas encargadas de controles y bindings; no trasladar SQL/red a otra clase UI.
3. Inyectar interfaces solo en fronteras de filesystem, procesos, reloj, HTTP y persistencia necesarias para pruebas. No dividir por número de líneas ni introducir repositorios genéricos sin necesidad.

**Cierre:** cambiar una regla de horas/acción no exige editar varias superficies con reglas distintas. Suites y flujos existentes sobreviven. Revisar dependencias/ciclo de vida, no solo tamaño de archivos.

### LL-30 · P2 · Tipos y categorías — U02/U09

**Base:** PDF pp. 19–20. **Entradas:** estados en Models, `SyncCoordinator`, cola y excepciones de proveedores.

1. Introducir enums/value objects para estados utilizados en las correcciones, con conversión explícita SQL. Valores desconocidos al leer generan error compatible o estado seguro de revisión, nunca acción habilitada por defecto.
2. Unificar categorías Authentication, Permission, RateLimited, Offline, Timeout, Protocol y Storage; reutilizar clasificación Epic existente. Distinguir cancelación solicitada.
3. Sustituir búsquedas de frases en exception.Message por código/tipo; mensajes traducidos solo en UI. Definir transiciones válidas de cola, no solo valores admitidos aislados.

**Cierre:** cambiar texto o idioma no cambia NeedsReconnect/retry. Tabla de transición rechaza saltos inválidos antes de persistir; migraciones y lectores conservan compatibilidad con strings históricos. No cambiar todos los strings del proyecto en un único diff.

### LL-31 · P3 · Retirada de código sin uso — U13

**Base:** PDF p. 20 y pp. 24–25. **Entradas candidatas:** `ResetOfferFilters_Click`, `ComingSoon_Click`, `SyncJobResult`, `StoreConnectionSummary`, record `OfferProductLink`, wrappers Epic/desinstalación, `TryRecordNotificationAsync`, rutas legacy Steam y métodos StorefrontAccountService.

1. Buscar cada símbolo en C#, XAML, pruebas, reflexión, scripts y documentación. Confirmar visibilidad/contrato antes de borrar.
2. Retirar primero handlers privados desconectados; después tipos/wrappers sin contrato. Mover helpers de tests a pruebas si no sirven al producto.
3. Para rutas Steam legacy, documentar compatibilidad requerida antes de sustituir por pipeline moderno. El record `OfferProductLink` no es la tabla `OfferProductLinks` usada por el producto.

**Cierre:** build, carga XAML y grupos pertinentes pasan tras cada grupo pequeño de eliminaciones. No borrar migraciones, tablas legacy, fixture v2, timer LL-23, fuentes/licencias ni binarios requeridos por parecer redundantes.

### LL-32 · P3 · Documentación y versión coherentes — U13

**Base:** PDF pp. 20–21. **Entradas:** arquitectura, README, guía de transferencia, especificación, csproj, User-Agent y script Inno.

1. Actualizar arquitectura al esquema/capacidades realmente implementados. Marcar planes y guías históricas como fotografías, con fecha/commit; no usarlas como fuente actual de idioma o descargas.
2. Derivar versión de ensamblado, About, User-Agent e instalador de una fuente de build. Derivar VersionInfoVersion de parámetro adecuado para Inno, comprobando formato numérico y posibles sufijos.
3. Añadir matriz por proveedor: implementado, probado offline, probado real, limitaciones y evidencia fechada. Un arreglo no vuelve una capacidad «validada» antes de sus pruebas.

**Cierre:** docs/csproj/instalador coinciden, sin cambiar versión solo para hacer limpieza. Revisar la especificación preexistente del usuario mediante diff claro cuando se autorice su actualización; no sobrescribirla con una reescritura automática.

### LL-33 · P3 · Staging limpio del instalador — U13

**Base:** PDF p. 21. Riesgo del flujo, no contaminación observada de un paquete. **Entradas:** `build-installer.ps1`, `packaging/LauncherLess.iss` y contenidos del csproj.

1. Crear directorio nuevo y exclusivo por ejecución; publicar ahí y pasar ruta exacta a Inno en lugar de incluir recursivamente un output reutilizado.
2. Generar manifiesto de rutas relativas, tamaños y SHA-256; verificar binarios, recursos, fuentes y licencias requeridas. Excluir credenciales, logs y archivos ajenos.
3. Antes de limpiar temporales, resolver y validar ruta absoluta dentro de staging autorizado; usar `Remove-Item -LiteralPath` y PowerShell de extremo a extremo. No limpiar un directorio calculado sin validar.

**Cierre:** testigo en publicación anterior no aparece en paquete nuevo; dos builds del mismo origen tienen inventario esperado equivalente. No prometer ejecutables byte a byte idénticos si toolchain/timestamps no lo garantizan. Instalación/actualización real solo U14.

### LL-34 · P2 · Presupuesto total HTTP — U12

**Base:** PDF pp. 21–22. **Entradas:** `Services/Offers/OfferHttp.cs`, categorías y `OfferChecks.cs`.

1. Presupuesto propuesto: ≤3 intentos, 20 s por intento incluyendo cuerpo, 60 s total y backoff aceptado ≤30 s. Reintentar solo si queda presupuesto; si Retry-After excede lo permitido, posponer al siguiente ciclo en lugar de reintentar antes de lo pedido por el servidor.
2. Incluir headers y lectura limitada de cuerpo en la misma clasificación de timeout. Inyectar TimeProvider/delay para probar sin esperas reales. Mantener límite de 8 MB y cancelación explícita inmediata.
3. Liberar respuestas/streams antes de esperar; clasificar 429/5xx uniformemente. Documentar qué POST de consulta son idempotentes; no generalizar replay a operaciones con efectos externos.

**Cierre:** fixtures 503+Retry-After largo, fecha pasada, body bloqueado, red fallida y cancelación producen estado correcto dentro del presupuesto. No borrar snapshot válido ante fallo. Pruebas comprueban número de intentos y reloj, no esperan minutos.

## 8. Matriz mínima de regresiones entre subsistemas

Las pruebas unitarias del adaptador no sustituyen estas secuencias. Usar bases, perfiles y carpetas desechables; nunca `%LocalAppData%\LauncherLess` real.

| Caso | Preparación y secuencia | Resultado exigido | LL |
|---|---|---|---|
| R01 | Epic y GOG: remoto900, local300; Available/Stale/Unknown/cero; leer todas las superficies | 900/900/300/0 según estado; actividad local300 | 02 |
| R02 | Steam A Shared600/OnlyA1200→B Shared60→A | 600→60→600, ownership correcto, sin borrar historial | 03 |
| R03 | Steam previo600; cuerpo ausente/null/string/overflow/recuento falso | Sin pérdida de última observación ni ausencias falsas | 08 |
| R04 | Sesión de enero con checkpoint; reabrir en noviembre con reloj fijo | Cero actividad reciente inventada | 09 |
| R05 | Merge GOG Unknown/local300 con Available/remoto900; repetir/reabrir | 900/Available, misma observación por cuenta | 10 |
| R06 | Crear Same Windows y Same SNES; editar una de dos copias locales | Separación y mutación solo por CopyId | 07 |
| R07 | Paused→merge/split→reinicio→resume | Mismo trabajo, cuenta, copia y ruta, GameId consistente | 05,12 |
| R08 | Scan oficial sobre managed; borrar historial; pedir uninstall | Managed conserva ruta; borrado exige recibo estable | 06 |
| R09 | A encola→B activa→resume→A | B no invoca motor; A puede continuar tras validación | 12,15 |
| R10 | Replace con cola activa y callback retenido; IDs numéricos reutilizados | Drenaje sin deadlock; callback viejo rechazado | 04 |
| R11 | Desconectar GOG mientras profile finally está pendiente | No repersistir autorización revocada ni tocar compras | 15 |
| R12 | Esperar perfil, preparar, lanzar padre/hijo, cerrar app | Cuenta solo juego observado; juego sigue vivo | 11 |
| R13 | Ráfaga de Jugar desde dos superficies | Una orden por copia hasta fin/fallo/timeout definido | 17 |
| R14 | Cambiar idioma descarga con respuesta de estimación anterior retrasada | Mantener código y tamaño de selección vigente | 13,14 |
| R15 | Fallo SQLite al favorito/oculto; reintentar | Valor previo y ventana operativa, sin excepción async void perdida | 18 |
| R16 | Retirar copia, sync y merge; renombrar/borrar colección usada por preset | Sin reimportación sorpresa ni pérdida de archivos/historial | 19 |
| R17 | Oferta vence sin interacción; UI en-US con región ES; cambiar a es-ES | Oferta caduca; región y selección se conservan | 23,24 |
| R18 | Imagen compartida en split y reemplazos/merge repetidos; cabecera enorme | Recolección segura y rechazo antes de decode costoso | 27,28 |
| R19 | HTTP body bloqueado/503 largo; cancelar | Límite total, categoría estable y snapshot conservado | 34 |
| R20 | Verificación limpia en ambos idiomas; verbo CLI deliberadamente roto | Se ejecutan grupos y se detecta regresión de contrato | 01,20–22 |

Agregar secuencias de operaciones generadas/deterministas cuando el contrato esté estable: sync→merge→cambio cuenta→split→reinicio, con aserciones de INV-01 a INV-14 después de cada paso. Comparar claves estables, filas y referencias de archivos; no solo el número de juegos.

## 9. Comandos, automatización y evidencia

### Comandos existentes útiles

Ejecutar desde la raíz del repositorio en Windows con .NET 10. Estos comandos ya existen; pueden fallar en la línea base. No son una declaración de que se hayan pasado todos al redactar el plan.

```powershell
git status --short --branch
dotnet build LauncherLess.slnx --configuration Release --nologo
dotnet run --project tests/LauncherLess.Checks --configuration Release
dotnet run --project tests/LauncherLess.Checks --configuration Release -- --localization
dotnet run --project tests/LauncherLess.Checks --configuration Release -- --achievements
dotnet run --project tests/LauncherLess.Checks --configuration Release -- --offers
dotnet run --project tests/LauncherLess.Checks --configuration Release -- --resilience
dotnet run --project tests/LauncherLess.Checks --configuration Release -- --store-auth
dotnet run --project tests/LauncherLess.Checks --configuration Release -- --epic-recents
dotnet run --project tests/LauncherLess.Checks --configuration Release -- --startup
dotnet run --project tests/LauncherLess.Checks --configuration Release -- --controller
dotnet run --project tests/LauncherLess.Checks --configuration Release -- --performance
```

Los flags seleccionan ramas y suelen terminar el proceso: no concatenarlos esperando que ejecuten todos los grupos. La suite normal tampoco llama todos los grupos; `GameInstallChecks` y otros deben inventariarse en U01 para quedar realmente registrados. Algunos modos requieren STA, recursos WPF o escritorio interactivo.

`--storefronts` y `--browser-runtime` implican entorno WebView2: revisar su implementación y aislar perfiles/cuentas antes de incorporarlos al runner adecuado. El modo storefronts puede navegar a webs reales y no debe etiquetarse como offline por omisión.

No incluir automáticamente `--*-live`, `--connect-store`, `--import-achievements`, `--epic-sync-copy` ni mantenimiento de cuentas. Verificar la implementación de cada flag: el nombre de un diagnóstico no garantiza ausencia de efectos. CLI help se ejecuta con directorio/configuración temporal y sin sesión.

### Entrada futura a construir en U01

Propuesta: script `scripts/verify-offline.ps1` más modo agregado del runner que reciba cultura explícita. **No existen aún; no copiar como comandos ya disponibles.** El script debe compilar una vez, ejecutar los grupos registrados para en-US y es-ES, continuar ante fallos independientes, guardar resultado por grupo y terminar con código no cero si hay un fallo requerido u omisión inesperada.

Separar tres carriles: obligatorio offline y CLI; WPF/WebView2 en entorno adecuado; aceptación real optativa por acción del usuario. Performance puede tener job propio de máquina estable; no fijar umbrales absolutos frágiles en runners compartidos.

### Registro de cierre por hallazgo

Copiar esta ficha para cada LL y guardarla junto a la evidencia de la unidad:

```text
Hallazgo / unidad / invariantes:
HEAD y versión comprobada:
Estado: pendiente | reproducido | implementado | validado offline | validado real
Fixture y dato inicial:
Antes: resultado y comando reproducible
Después: resultado y comando reproducible
Migración / backup / reinicio comprobados:
Casos de fallo, cancelación y concurrencia:
Superficies y consumidores comprobados:
Limitaciones, grupos omitidos y motivo:
Archivos modificados y próxima dependencia:
```

No marcar resuelto por añadir una prueba sin ejecutarla ni por una captura de UI. Un LL puede estar corregido offline y seguir pendiente de aceptación externa; indicarlo en dos campos separados.

## 10. Prevención permanente y revisión de cambios

### Antes de aceptar un cambio de datos

- ¿La identidad incluye copia, proveedor, cuenta e instalación cuando procede?
- ¿La observación conserva valor, disponibilidad y fecha juntos?
- ¿Un fallo o una respuesta parcial conserva el último estado válido?
- ¿Merge/split/restore y reapertura mantienen la misma regla?
- ¿Se han revisado cascadas, claves redundantes, índices y migraciones compatibles?
- ¿La memoria se invalida después del commit y los callbacks viejos se rechazan?
- ¿El backup exporta solo datos permitidos y remapea IDs estables al importar?

### Antes de aceptar un efecto externo

- ¿Se reserva y revalida la copia antes de iniciar proceso/protocolo/borrado?
- ¿El trabajo fija cuenta y destino, también en reintento y reanudación?
- ¿Se conoce el propietario de los archivos sin consultar historial borrable?
- ¿Cerrar/cancelar diferencia descargas y juegos, y respeta no matar partidas?
- ¿El CLI se ha probado contra la versión binaria incluida y los flags reales?
- ¿Las credenciales revocadas no pueden reaparecer desde un finally tardío?

### Antes de aceptar UI y distribución

- ¿Escritorio, menú y consola consumen el mismo resultado de capacidades?
- ¿Estado y selección usan IDs y códigos independientes del idioma?
- ¿Hay límite temporal, de bytes y de memoria para entradas externas?
- ¿El runner informa qué ejecutó y qué omitió, en ambos idiomas?
- ¿Las prestaciones anunciadas tienen evidencia de su alcance real?
- ¿El instalador solo usa staging de esa ejecución e incluye licencias/fuentes requeridas?

Mantener este checklist como parte del procedimiento de revisión del repositorio cuando se implemente la automatización; no depender de que el siguiente modelo recuerde esta conversación. Añadir cada nueva regresión al grupo obligatorio que corresponda. Las pruebas de frontera deben acompañar cambios de contrato, no esperar a una auditoría nueva.

## 11. Aceptación real y criterio de entrega

En U14 preparar una cuenta/biblioteca de prueba, destino desechable autorizado y evidencia fechada. Las operaciones reales deben formar parte de un encargo explícito de validación, no de la mera lectura de este plan.

1. Por Epic/GOG: autorización e identidad; instalar; pausa/reinicio/reanudar; actualizar; reparar; lanzar; cerrar LauncherLess manteniendo juego; desinstalar solo destino autorizado. Incluir fallo de red, cuenta distinta y coexistencia del cliente oficial.
2. Por Steam: biblioteca de dos cuentas de prueba, privacidad, sincronización repetida, horas, propiedad y acciones. No exigir que Steam proporcione sesiones históricas.
3. WebView2: compras/auth/navegador siguen aislados; popups, cambio de vista y recuperación de fallos. Compras con cargo no son necesarias para verificar la mayor parte del flujo; cualquier compra requeriría una petición específica.
4. Mandos: Xbox, DualSense y DualShock; USB/Bluetooth según soporte disponible; pérdida/recuperación de foco; suspensión; Steam abierto; escalas 100/125/150 %, monitores y navegación teclado/ratón.
5. Distribución: instalar y actualizar con biblioteca antigua y backup, verificar migración y contenido del instalador. Desinstalar la app conserva biblioteca según contrato.
6. Offline: reinicio sin red, carátulas realmente cacheadas y estados de datos antiguos. La auditoría señala fallbacks HTTPS Steam/GOG (§6, p. 23) además de los 34 LL: inventariarlos y planificar una caché administrada uniforme si el requisito offline no se cumple. No confiar en caché incidental WPF ni afirmar cobertura offline sin esta comprobación.

**Puerta de entrega:** los 12 P1 tienen regresiones verdes, no quedan pérdidas de identidad/horas/tareas reproducidas, el runner obligatorio está verde en ambos idiomas, se conserva compatibilidad de bibliotecas/respaldos, las pruebas físicas o de proveedor pendientes están declaradas, y los P2/P3 restantes tienen estado y seguimiento explícitos. No llamar «toda la auditoría resuelta» mientras quede un LL abierto.

No asignar días sin medir. Las unidades de mayor incertidumbre son U02 (atribución legacy), U05/U06 (coordinación y archivos) y U07 (observación real de procesos). Si una prueba descubre un contrato externo diferente, actualizar adaptador, fixtures y esta planificación antes de continuar.

## 12. Estado de esta planificación

Se han leído las 27 páginas del informe y se ha inspeccionado visualmente una página de hallazgos para contrastar estructura y extracción. Se ha contrastado el commit y las rutas críticas citadas con el código. Este documento no aplica las correcciones, no actualiza la especificación preexistente y no autoriza commits.

Línea base nueva ejecutada el 2 de noviembre de 2026:

| Comprobación | Resultado | Interpretación |
|---|---|---|
| `git rev-parse HEAD` | `dd1fc3fa3c20ecee58d143261055be8c259097b9` | Coincide con el commit del informe |
| `dotnet build LauncherLess.slnx --configuration Release --no-restore --nologo` | Correcta; 0 errores y 0 advertencias | La solución actual solo compila escritorio; no acredita ejecución de Checks |
| `dotnet run --project tests/LauncherLess.Checks --configuration Release` | Exit code 1; `FAIL: Sin fecha no afirma que nunca se ha jugado`, `MediaChecks.cs:34` | Reproduce LL-20; los grupos posteriores no quedan validados por esta ejecución |
| Inventario de fichas de este plan | 34 IDs únicos, LL-01 a LL-34, sin ausencias | Cobertura documental de hallazgos, no correcciones implementadas |

Los resultados históricos de build, 443 assertions y suites especiales del PDF pertenecen a la auditoría; no se presentan como validación nueva de este plan. Tampoco se ha repetido el harness externo de once escenarios ni la aceptación real de cuentas, instalaciones o mandos.

### Implementación prioritaria: LL-01 a LL-10 (2 de noviembre de 2026)

Se implementaron los diez P1 solicitados en el código. «Implementado» indica que se cambió el camino afectado; no significa que cada regresión de aceptación de la sección 8 se haya ejecutado. Las importaciones reales de cuentas, instalaciones y respaldos siguen necesitando validación manual o pruebas de regresión.

| Hallazgo | Cambio aplicado | Estado de validación |
|---|---|---|
| LL-01 | El instalador GOG traduce `Install` a `gogdl download`; `Update` y `Repair` conservan sus comandos explícitos. | Compila; no se invocó gogdl contra una cuenta real. |
| LL-02 | Las consultas de horas omiten sesiones locales cuando la copia ya tiene horas remotas `Available` o `Stale`, sin limitar la regla a una tienda. | Compila; falta ejecutar la regresión de horas. |
| LL-03 | Steam recibe el SteamID en la escritura y guarda presencia, horas, fecha de observación y última partida por `ProviderAccount`; la copia común refleja la cuenta activa. | Compila; falta alternar dos cuentas reales y verificar datos privados. |
| LL-04 | Restaurar detiene y reconstruye el gestor de descargas, recarga la VM e invalida la sesión Epic en un reemplazo. El respaldo sigue omitiendo trabajos y secretos. | Compila; falta verificar reemplazo, combinación y fallo/rollback en ejecución. |
| LL-05 | Fusionar/separar mueve `DownloadJobs` en la misma transacción y bloquea la reorganización si hay trabajos `Queued` o `Downloading`; la VM recarga la cola tras cerrar el organizador. | Compila; falta recorrer ambas operaciones con estados de cola reales. |
| LL-06 | El escaneo de instalaciones conserva rutas, argumentos, directorio y estado cuando la copia tiene backend de instalación gestionado. | Compila; falta verificar con rutas Epic y GOG existentes. |
| LL-07 | Se retiró la asociación automática por título en alta, Steam, Epic, GOG e importación del escáner; la asociación requiere identidad de copia o elección explícita. | Compila; falta comprobar la regresión de mismo título en varias plataformas. |
| LL-08 | Ambas vías Steam exigen respuesta completa, recuento consistente y `appid`, nombre y horas válidos; una respuesta incompleta falla antes de modificar la biblioteca. | Compila; falta ejecutar respuestas válidas, vacías e incompletas. |
| LL-09 | Al recuperar sesiones `Running`, el final se reconstruye desde inicio más duración persistida; no se acredita como juego el tiempo durante el que la aplicación estuvo cerrada. | Compila; falta simular cierre abrupto y reapertura. |
| LL-10 | Migración 13 guarda última partida por cuenta; combinar respaldos aplica el conjunto de horas solo para la cuenta activa equivalente y si la observación entrante es más reciente. | Compila; falta validar combinación con respaldos antiguos y nuevos. |

**Verificación de implementación:** `dotnet build LauncherLess.slnx --configuration Release --no-restore --nologo` terminó correctamente con 0 errores y 0 advertencias; `git diff --check` terminó sin errores. No se ejecutó la suite de pruebas durante esta implementación, por lo que la puerta de aceptación de P1 sigue abierta hasta completar las regresiones indicadas arriba.

### Implementación del resto — 2 de noviembre de 2026

La siguiente tabla registra cambios de código, no aceptación completa de auditoría. El build de solución compila la app; los flujos de cuenta, archivos, Windows y motor externo siguen pendientes de regresión aislada o aceptación real cuando proceda.

| Hallazgo | Cambio aplicado | Estado / pendiente |
|---|---|---|
| LL-11 | El lanzamiento gestionado reserva identidad antes de delegar y solo crea sesión al observar el proceso real de la copia. | Compila; falta una ejecución de juego real y prueba de procesos descendientes. |
| LL-12 | Los trabajos fijan cuenta, copia y biblioteca; las identidades se revalidan antes del motor y al registrar una instalación. | Compila; falta validar cambio de cuenta/restauración sobre bases desechables. |
| LL-13 | Idioma de contenido independiente del UI, lista limitada al contrato de gogdl y revalidación contra manifiesto; Epic explica la limitación del motor. | Compila; no se verificó cada manifiesto real de idioma. |
| LL-14 | Estimación separa transferencia, instalación y espacio; no se usa el tamaño comprimido como requisito de disco y el worker vuelve a revisar el volumen. | Compila; falta probar volúmenes y respuestas de motor en fixture. |
| LL-15 | La autorización GOG se asocia a la identidad importada y los trabajos existentes quedan en revisión/reconexión al cambiar la cuenta. | Compila; falta aceptación real con dos cuentas. |
| LL-16 | Una política de capacidades de copia alimenta desktop y Console para etiquetas, destinos, disponibilidad y motivos. | Compila; falta recorrer ambas interfaces con todas las capacidades. |
| LL-17 | Reserva de lanzamiento antes de la llamada al cliente, con ID único para relacionar callback administrado, expiración y liberación. | Compila; falta prueba de doble entrada con procesos reales. |
| LL-18 | El puente async-void de comandos captura errores; el awaitable conserva propagación y favoritos/ocultos aplican tras commit. | Compila; falta inyectar fallos de escritura y refresco. |
| LL-19 | Retirar/restaurar copia conserva fila, archivos e historial; se bloquea por sesión o trabajo sin resolver. Se añaden renombrar/borrar colección y saneo de filtros huérfanos. | Compila; falta verificar sincronización, cambios de cuenta, merge/split y persistencia tras reinicio. |
| LL-20 | Sin cambio en el runner de pruebas. | Pendiente: el código de pruebas no se modificó ni ejecutó durante esta continuación. |
| LL-21 | Sin cambio en el contrato del teclado. | Pendiente: requiere regresiones de input; no se modificó ni ejecutó código de pruebas. |
| LL-22 | Sin cambio en script/CI de Checks. | Pendiente: requiere definir y ejecutar el runner Windows, fuera de la compilación de la app. |
| LL-23 | El timer de caducidad visible ya existía: una instancia se activa al entrar en Ofertas y se detiene al salir/cerrar. | Inspeccionado en el código; falta el avance de reloj automatizado y recorrido repetido de pantalla. |
| LL-24 | UI culture separada de cultura/región proveedor; periodo de actividad mantiene ID enum y etiqueta traducible. | Compila; falta cambiar en→es→en sobre sistema regional ES. |
| LL-25 | Caché breve de instalaciones Steam, invalidación tras desinstalar y lectura SQL por solapamiento de sesión. | Compila; falta benchmark 1k/10k y plan de consulta medido. |
| LL-26 | Sugerencias usan snapshot con firma, bloques por plataforma/edición, trigramas, distancia acotada, cancelación y tope de 200 pares exactos. | Compila; falta corpus etiquetado, medición 1k/10k y comparación de recall. |
| LL-27 | Imágenes gestionadas por hash; barrido con gracia, referencias de biblioteca y respaldos, protección de compartidas y staging huérfano. Corre después de apply/organización bajo gate. | Compila; falta carga de cien reemplazos y fallo/restore/split con archivo compartido. |
| LL-28 | Iconos rechazan más de 2048×2048/4 Mi píxeles leyendo cabecera antes de decodificar; límites de bytes y concurrencia se conservan. | Compila; falta fixture de cabecera y medición de memoria/formatos. |
| LL-29 | Las reglas de acciones, idioma/tamaño, identidad de trabajo y proceso se extrajeron a modelos/servicios con autoridad única; los parciales existentes siguen agrupando UI. | Parcial: queda extraer estado de navegación/foco de ControllerWindow y evaluar fronteras de reloj/HTTP/persistencia. |
| LL-30 | Estado de descarga tipado con normalización legacy, estados desconocidos a NeedsReview y transiciones inválidas a revisión; categorización de Sync usa tipos/categorías, no frases. | Compila; falta comprobar tabla de transiciones con persistencia y errores por idioma. |
| LL-31 | Se retiraron handlers, DTOs y método privado/publicado sin referencias; tablas de ledger y contratos activos se conservaron. | Compila; queda repetir búsqueda de referencias tras merge y cargar XAML en Windows interactivo. |
| LL-32 | Arquitectura describe esquema 16 y servicios actuales; handoff viejo se marca histórico; versión de ensamblado, About y User-Agent derivan de `Version`; README explica paquete y manifiesto. | Compila; la especificación funcional del usuario se dejó intacta. |
| LL-33 | Instalador usa staging por ejecución, valida ejecutables/licencias/fuentes requeridos y excluye enlaces, logs, bases de datos, credenciales y símbolos; Inno recibe las rutas exactas y el manifiesto incluye tamaños y SHA-256. | Compilado con Inno Setup 6.7.3 en salida temporal: 14 archivos de payload; SHA-256 del instalador coincide con el manifiesto. No se instaló el paquete. |
| LL-34 | OfferHttp incluye cuerpo en timeout por intento, limita reintentos/backoff a 3/30 s y aplica presupuesto total de 60 s/8 MiB; la respuesta se libera antes de esperar. | Compila; falta simular cuerpo bloqueado, Retry-After largo, 503 y cancelación. |

**Verificación de esta continuación:** `dotnet build LauncherLess.slnx --configuration Debug --nologo` terminó con 0 advertencias y 0 errores. `build-installer.ps1` pasó el parser de PowerShell y generó con Inno Setup 6.7.3 un instalador de validación y su manifiesto; los 14 archivos publicados incluyen los motores, fuentes y licencias requeridos, y el hash SHA-256 del instalador coincide. La salida está en `artifacts/installer-validation-75aa63b927ed4303877b12ad8566d5f6/`; el instalador preexistente no se sobrescribió. No se añadieron ni ejecutaron pruebas. LL-20/21/22 siguen pendientes de los cambios al runner; LL-29 queda parcial, y las demás evidencias marcadas como pendientes siguen abiertas. No se creó un commit.
