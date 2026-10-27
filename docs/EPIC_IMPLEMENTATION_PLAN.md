# Plan de implementación del conector Epic Games

Fecha: 27 de octubre de 2026.

Estado: cuatro fases implementadas en 0.6.0-beta.1. Las comprobaciones y sus límites están en [EPIC_DELIVERY.md](EPIC_DELIVERY.md). Se conserva a continuación la especificación aprobada y se marca el trabajo comprobado. La base técnica está en [el estudio de Epic](EPIC_LIBRARY_RESEARCH.md).

## Objetivo y alcance

Conectar una cuenta Epic desde LauncherLess e importar sus juegos adquiridos compatibles con Windows, incluidos los no instalados. Integrarlos en la biblioteca y el perfil existentes, reconciliar sus instalaciones y actualizar metadatos y horas cuando el servicio los proporcione.

La primera entrega tendrá una cuenta Epic activa. La persistencia identificará de qué cuenta procede cada entrada para que una reconexión o un cambio de cuenta no atribuyan compras a otra persona. Steam, los juegos locales y los emuladores conservarán sus flujos actuales.

La vía principal será un conector nativo C#/.NET. Su autenticación y permisos se validarán antes de construir el resto de la integración. Legendary queda como alternativa evaluable si esa prueba falla; introducirlo como dependencia requerirá una decisión explícita basada en el resultado del prototipo.

No forman parte de esta entrega: descargar o actualizar juegos desde LauncherLess, reconstruir sesiones históricas, reclamar promociones automáticamente ni garantizar logros para todo Epic. La instalación y las reglas de ejecución seguirán delegándose en el cliente correspondiente.

## Secuencia y versiones

| Orden | Versión objetivo | Resultado verificable |
| --- | --- | --- |
| 1 | `0.6.0-dev.1` | Acceso de cuenta, lectura del inventario y renovación de sesión demostrados |
| 2 | `0.6.0-alpha.1` | Conexión desde la app, biblioteca adquirida e instalaciones reconciliadas, sin duplicados |
| 3 | `0.6.0-alpha.2` | Imágenes y horas por copia, con alternativas y sin doble contabilización |
| 4 | `0.6.0-beta.1` | Errores, migración, reconexión y cambios de cuenta comprobados; instalador revisado |
| 5 | Versión posterior por concretar | Logros Epic, condicionados a una prueba independiente de cobertura y acceso |

Las versiones son hitos de entrega, no fechas. La prueba de acceso del primer hito es una dependencia real: no se anunciará la importación completa como disponible hasta superarla.

## 1. Prototipo de acceso — 0.6.0-dev.1

### Trabajo

- [x] Implementar contratos tipados mínimos de autorización, cuenta, elemento de biblioteca y paginación en `Models/Epic/`.
- [x] Crear `EpicApiClient` con un `HttpClient` reutilizable, cancelación y errores tipados. Separar respuestas de sesión, inventario, catálogo y horas.
- [x] Crear `EpicAuthenticationService` para abrir la página oficial en el navegador del sistema y canjear el código de autorización.
- [x] Validar el cliente OAuth y su acceso a los servicios de biblioteca. Registrar un cliente EOS para un producto no se considerará prueba suficiente de acceso al inventario global.
- [x] Empezar con entrada manual de código como alternativa comprobable. Incorporar retorno automático únicamente si la URI y el flujo aceptados lo permiten.
- [x] Validar la identidad de cuenta devuelta y la renovación de sesión, incluida una posible rotación del token renovable.
- [x] Leer todas las páginas de biblioteca. Detectar cursores repetidos y respuestas incompletas.
- [x] Preparar pruebas con respuestas sintéticas para no depender de una cuenta real durante el desarrollo del protocolo.

### Criterio de salida

Con una cuenta de prueba autorizada: obtener un juego adquirido no instalado y verificar sus identificadores; renovar la sesión y volver a consultar sin un nuevo inicio de sesión. Si la cuenta no tiene varias páginas, comprobar la paginación mediante datos de prueba.

El resultado del prototipo debe identificar qué parte quedó comprobada contra Epic y qué parte solo se verificó con respuestas sintéticas. El inicio de sesión y los factores adicionales se completan en el flujo oficial del usuario; no se leen las credenciales guardadas por el launcher.

Si el acceso falla por incompatibilidad del cliente o permisos, documentar el error y revisar la opción nativa frente a Legendary antes de ampliar la implementación. Un fallo transitorio de red no se interpretará como incompatibilidad del protocolo.

## 2. Persistencia y sesión — parte de 0.6.0-alpha.1

### Migraciones

Actualmente `LibraryStore.InitializeAsync` crea tablas y termina asignando `PRAGMA user_version = 2`. Extraer migraciones ordenadas a `Infrastructure/DatabaseMigrations.cs`, leer la versión existente y aplicar cada transición una sola vez. La versión anterior no debe volver a escribirse en cada inicio.

Antes de migrar una biblioteca existente, crear una copia consistente mediante la API de copia de SQLite. Aplicar la migración en una transacción; ante un fallo, mantener la base original utilizable y mostrar la causa. Comprobar tanto una instalación nueva como bases previas.

### Modelo propuesto para el esquema siguiente

| Elemento | Campos/responsabilidad |
| --- | --- |
| `ProviderAccounts` | Proveedor, ID de cuenta externa, nombre visible, cuenta activa y última sincronización completa. Una cuenta activa por proveedor. |
| `ProviderSessions` | Relación con la cuenta, token renovable cifrado con DPAPI CurrentUser y metadatos de actualización/caducidad disponibles. Access token en memoria mientras sea utilizable. |
| `GameCopyOwnership` | Relación cuenta–copia, última observación y pertenencia a la última instantánea completa. Ausencia no equivale automáticamente a licencia revocada. |
| `GameCopies` ampliada | Namespace, ID de catálogo, artefacto/aplicación, título original del proveedor, estado de instalación y estado/fecha de la información de horas. |
| Medios por copia | URL y ruta de caché de portada/fondo, diferenciadas de `Games.CoverPath`, que seguirá representando una cubierta elegida por el usuario. |

Mantener los IDs locales y `ExternalId` actuales. Al encontrar una copia Epic existente por su nombre de aplicación, completar sus identificadores en vez de insertar otra. Si hay varias candidatas, informar de la ambigüedad; no fusionarlas arbitrariamente. Los índices de identidad completa se añadirán cuando los datos estén reconciliados y permitan comprobar su unicidad.

La nueva sesión usará el patrón de protección de `SteamCredentialStore`, con un almacén propio asociado a la cuenta Epic. Guardar identidad y material renovable de manera coherente. Una renovación concurrente se serializa y el token nuevo se persiste antes de sustituir definitivamente la sesión anterior. Los mensajes de diagnóstico excluyen tokens y códigos de autorización.

### Validación

- [x] Migrar una copia de la biblioteca actual conservando juegos, copias, sesiones, preferencias y asociaciones.
- [x] Abrir de nuevo la base migrada sin repetir la transición ni resetear su versión.
- [x] Recuperarse de una migración fallida sin una biblioteca vacía aparente.
- [x] Confirmar que una sesión inválida o no descifrable pide reconexión sin perder los juegos.

## 3. Inventario, instalaciones e interfaz — 0.6.0-alpha.1

### Sincronización

Crear `EpicLibrarySyncService` y un DTO `EpicLibrarySnapshot`. El flujo será:

1. Resolver la cuenta y obtener una sesión válida.
2. Descargar todas las páginas del inventario y deduplicar por identidad del proveedor.
3. Resolver el catálogo necesario para clasificar los elementos y obtener un título.
4. Clasificar juegos, demos, complementos ejecutables, DLC no ejecutable y contenido de motor. Los artículos no importados deben tener un motivo contabilizado.
5. Ejecutar la detección local de Epic y cruzar los resultados por identificadores.
6. Aplicar la instantánea completa a SQLite en una transacción.
7. Recargar biblioteca y perfil; publicar el resumen solo si la lectura de la vista terminó correctamente.

Si falta un dato de catálogo, conservar un título/identificador legible y dejar el enriquecimiento pendiente cuando sea posible; no abortar todos los juegos por una portada o descripción. Un error que impida conocer el inventario completo sí debe conservar el estado previo de propiedad.

Separar la consulta Epic del escáner combinado `InstalledStoreScanner`: extraer `EpicInstalledGameScanner` manteniendo el método agregado actual para no alterar GOG. Diferenciar un escaneo completo sin instalaciones de uno fallido; solo el primero permite actualizar con confianza el estado de instalación.

Crear una operación de persistencia específica, como `ApplyEpicSnapshotAsync`. No reutilizar `SaveGameAsync(GameDraft)`: su validación exige un ejecutable existente y no representa una adquisición no instalada.

### Identidad y agrupación

- Prioridad: identidad completa del proveedor; después, reconciliación de la copia Epic heredada por `ExternalId` si es unívoca.
- Una nueva sincronización actualiza la misma copia y su relación de cuenta.
- Para agrupar con Steam, exigir una coincidencia exacta y unívoca que no contradiga plataforma o edición. Mantener entradas separadas ante dudas.
- No sobrescribir favoritos, ocultación, colecciones, etiquetas ni cubiertas personalizadas al actualizar datos de Epic.
- Las entradas procedentes de otra cuenta conservan el historial, pero no se presentan como adquiridas por la cuenta nueva sin que su inventario las confirme.

### Interfaz y acciones

En `MainWindow.xaml` y `MainViewModel`:

- [x] Tarjeta Epic en Conexiones: conectar, cuenta visible, sincronizar, cancelar y desconectar.
- [x] Importar toda la biblioteca adquirida por defecto; permitir limitar a instalados y explicar el alcance.
- [x] Mostrar última sincronización satisfactoria y progreso por etapa, sin un porcentaje inventado.
- [x] Separar estados: sin cuenta, conectando, conectado, sincronizando, sesión caducada y error de servicio. «Conectado» no implica «biblioteca sincronizada».
- [x] Al finalizar, abrir la biblioteca con un resumen de añadidos, actualizados, vinculados, instalados y pendientes.
- [x] Mostrar «Disponible en Epic» para una adquisición sin instalación y «Instalado en Epic» cuando se detecte el manifiesto correspondiente.
- [x] En la ficha, adaptar la acción a la copia seleccionada: jugar si es utilizable o abrir Epic para instalar. No usar un estado agregado del juego para decidir la acción de otra copia.
- [x] Mantener la selección entre Steam, Epic y copias locales del mismo juego.

En `GameLaunchService`, conservar el lanzamiento URI de los instalados. Introducir una acción explícita para abrir la biblioteca de Epic al instalar; el enlace directo de instalación por juego queda condicionado a validación. Si el cliente no está disponible, explicar cómo continuar sin comunicar un inicio exitoso.

En `Game`/`GameCopy`, representar instalación desconocida, no instalada e instalada. Mantener el comportamiento actual de Steam, cuya instalación aún no se detecta de forma completa, sin convertir «desconocido» en una afirmación de desinstalación. Ajustar también las etiquetas de última partida: falta de fecha no demuestra que nunca se haya jugado.

### Criterio de salida

Un título no instalado aparece en LauncherLess; un título instalado previamente no se duplica; repetir la sincronización no aumenta el número de copias; favoritos/ocultos/colecciones permanecen; Steam y los juegos locales siguen disponibles; la ficha ofrece la acción correspondiente a la copia seleccionada.

## 4. Portadas y horas — 0.6.0-alpha.2

### Medios

- [x] Crear `EpicCatalogCache` y un servicio de descarga de medios independiente del inventario.
- [x] Seleccionar `keyImages` por función y proporción cuando existan, sin asumir nombres de tipo universales antes de comprobar las respuestas.
- [x] Guardar caché por proveedor, identidad y función de imagen; limitar concurrencia, tamaño de descarga y resolución de decodificación.
- [x] Ampliar `GameArtworkResolver` para Epic conservando el soporte Steam.
- [x] Prioridad de presentación: cubierta manual; medio de la copia preferida si está disponible; alternativa de otra copia compatible; título legible sin imagen.
- [x] Una descarga fallida deja medios pendientes y no revierte juegos ya importados.

### Tiempo jugado

- [x] Asociar el contador Epic por artefacto y comprobar sus unidades con una cuenta de prueba.
- [x] Usar `GameCopies.PlaytimeSeconds` para el último contador válido de la tienda y acompañarlo de estado/fecha de observación.
- [x] Actualizar ese contador, no añadirlo al valor anterior en cada sincronización.
- [x] Mantener el último valor ante fallos y distinguir «sin datos» de cero confirmado.
- [x] Sumar contadores de las copias Steam y Epic cuando pertenecen al mismo juego canónico.
- [x] Mantener la ejecución vía Epic sin un segundo contador local de esas mismas sesiones. Si esto cambia después, deberá definirse una fuente autoritativa por copia antes de sumar tiempos.
- [x] No reconstruir fechas o sesiones históricas a partir del total acumulado.

### Criterio de salida

Sincronizar dos veces conserva el total correcto; un juego agrupado suma sus copias; el fallo de horas o de imágenes no borra datos previos; un juego sin portada sigue siendo reconocible y utilizable en la biblioteca.

## 5. Recuperación, revisión y distribución — 0.6.0-beta.1

- [x] Una sincronización activa por cuenta y renovación de sesión serializada.
- [x] Reintentos acotados para red, límites de peticiones y errores temporales del servidor. Respetar `Retry-After` cuando esté presente.
- [x] Distinguir autenticación inválida, permisos insuficientes, respuesta incompatible y servicio no disponible.
- [x] Cancelación que no publique inventarios parciales ni deje una transacción abierta.
- [x] No eliminar juegos o reiniciar horas por una respuesta vacía o incompleta. Las ausencias se registran solo tras una instantánea completa de la cuenta correcta.
- [x] Desconectar conserva historial y organización. Cambiar de cuenta conserva la procedencia de cada adquisición y ofrece un estado claro de las entradas anteriores.
- [x] Registros de errores locales con datos sensibles excluidos y un identificador de operación para relacionar etapas.
- [x] Revisar Conexiones, biblioteca y ficha a 1080×700 y 1440×900, tema claro/oscuro en Conexiones, títulos largos, sin imágenes y más de 400 juegos mediante renders WPF.
- [ ] Completar la revisión manual de teclado y foco en el equipo final. Los errores y la preservación de ocultos se comprueban con datos sintéticos; los atajos existentes se conservan.
- [x] Crear el instalador tras las comprobaciones y verificar la migración y conservación de datos sobre una copia de la biblioteca actual.
- [ ] Ejecutar la actualización interactiva con el instalador en el equipo final; la entrega no instala ni sustituye automáticamente la aplicación en uso.

## Matriz de comprobación

| Caso | Resultado esperado |
| --- | --- |
| Varias páginas, incluida una repetida | Todas las páginas válidas se procesan una vez; un bucle de cursor se reconoce como inventario incompleto |
| Código o sesión caducados | Renovación o reconexión explícita; biblioteca anterior conservada |
| Dos importaciones iguales | Mismos juegos y copias; horas sin incremento artificial |
| Adquirido no instalado | Entrada visible, estado correcto y acción para abrir Epic |
| Instalación/desinstalación posterior | El escaneo completo actualiza la copia sin perder propiedad ni historial |
| Catálogo o portada fallidos | Los demás juegos se importan; medios pendientes identificados |
| Copia Epic heredada | Se completan sus identificadores; se conserva el ID local |
| Coincidencia Steam/Epic ambigua | Entradas separadas y sin atribución automática de horas a otra edición |
| Favorito u oculto antes de sincronizar | Conserva su estado, incluidas las estanterías de biblioteca |
| Cambio de cuenta | No atribuye adquisiciones de la anterior a la nueva |
| Base previa y base nueva | Migración correcta, versión estable y resto de proveedores utilizable |
| Fallo de recarga de la vista | Se comunica el fallo; no se anuncia una biblioteca lista mientras muestra cero por error |

Las pruebas de parser, paginación, persistencia, migración y totales usarán datos sintéticos o copias desechables. Las comprobaciones de autenticación, catálogo y tiempo real usarán una cuenta autorizada, sin automatizar sus factores de acceso. El estado de cada verificación deberá acompañar la entrega.

## Orden de trabajo y revisión de cambios

1. Prototipo de acceso y decisión sobre el backend.
2. Migraciones y almacén de sesión.
3. Inventario, reconciliación y estados de copia.
4. Conexiones y acciones de biblioteca/ficha.
5. Medios y horas.
6. Recuperación, comprobaciones de regresión, revisión visual e instalador.

Cada bloque debe quedar revisable por separado. Antes de cualquier commit se presentará un resumen concreto de los archivos y verificaciones y se pedirá confirmación al usuario. Los mensajes serán descriptivos en español, sin prefijos `feat:` o `fix:`. El usuario autorizó explícitamente implementar las cuatro fases y hacer un commit en cada una; el seguimiento está en EPIC_DELIVERY.md.
