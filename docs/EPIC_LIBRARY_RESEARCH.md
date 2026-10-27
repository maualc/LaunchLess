# Importación de la biblioteca completa de Epic Games

Estudio: 27 de octubre de 2026. Estado: investigación y propuesta técnica; el conector online todavía no está implementado ni autenticado contra una cuenta real en LauncherLess.

## Resultado

La biblioteca de Epic puede importarse aunque sus juegos no estén instalados. El escáner actual de LauncherLess solo lee manifiestos locales; necesita un conector de cuenta adicional. La opción recomendada para esta aplicación WPF es un cliente nativo .NET con autenticación web, consulta paginada de biblioteca y reconciliación con el escáner existente.

No se ha encontrado en la documentación consultada un equivalente documentado a Steam GetOwnedGames que se active con una API key personal y un identificador. La documentación oficial EOS Ecom se centra en el producto, sus artículos y su sandbox; no acredita que registrar un cliente EOS dé acceso al inventario completo del launcher. Es una distinción de alcance, no una prueba de que Epic carezca de servicios para su biblioteca. [Documentación oficial Ecom](https://dev.epicgames.com/docs/epic-games-store/services/ecom/ecom-overview?lang=en-US).

## Qué hacen las aplicaciones examinadas

### Playnite: código verificable

Revisión consultada: `886468f65724e6fd104f3a09847a17ba57cfb430` de PlayniteExtensions.

Sus ajustes distinguen conexión de cuenta, importación de instalados y de no instalados, con opciones separadas para títulos gestionados por EA y Ubisoft. [Ajustes](https://github.com/JosefNemec/PlayniteExtensions/blob/886468f65724e6fd104f3a09847a17ba57cfb430/source/Libraries/EpicLibrary/EpicLibrarySettingsViewModel.cs).

El cliente de cuenta obtiene un código mediante una ventana web; ofrece también navegador externo y entrada manual de código. Canjea el código por tokens, guarda la sesión cifrada, puede renovarla y consulta biblioteca, catálogo y tiempo jugado. La biblioteca se pagina mediante `responseMetadata.nextCursor`. Las peticiones llevan autenticación aunque el nombre de la ruta incluya `public`. [EpicAccountClient](https://github.com/JosefNemec/PlayniteExtensions/blob/886468f65724e6fd104f3a09847a17ba57cfb430/source/Libraries/EpicLibrary/Services/EpicAccountClient.cs).

El importador combina inventario online y manifiestos locales por identificador de aplicación. Filtra contenido de Unreal, sandboxes privados y extras no ejecutables; distingue complementos y aplicaciones gestionadas por terceros. Asocia el contador de juego al `artifactId`. Esto confirma que propiedad, instalación y horas son datos distintos. [EpicLibrary](https://github.com/JosefNemec/PlayniteExtensions/blob/886468f65724e6fd104f3a09847a17ba57cfb430/source/Libraries/EpicLibrary/EpicLibrary.cs).

No debe suponerse que el plugin entrega todas las portadas: su búsqueda antigua de metadatos está comentada por problemas del servicio. Playnite permite completar medios mediante proveedores independientes; su documentación incluye IGDB como proveedor predeterminado. [EpicMetadataProvider](https://github.com/JosefNemec/PlayniteExtensions/blob/886468f65724e6fd104f3a09847a17ba57cfb430/source/Libraries/EpicLibrary/EpicMetadataProvider.cs), [proveedores de metadatos](https://api.playnite.link/docs/manual/features/extensionsSupport/installingExtensions.html).

Hay otro detalle útil: el controlador examinado evita su URI antigua de instalación y abre la biblioteca del launcher, observando después los manifiestos para detectar la instalación. No conviene prometer instalación directa por juego sin validarla. [EpicGameController](https://github.com/JosefNemec/PlayniteExtensions/blob/886468f65724e6fd104f3a09847a17ba57cfb430/source/Libraries/EpicLibrary/EpicGameController.cs).

### LaunchBox: comportamiento documentado

Su documentación permite elegir entre juegos instalados y todos los juegos con inicio de sesión. Después se ejecuta un escaneo de las tiendas configuradas. También distingue instalar de jugar según el estado del título. Esto confirma el flujo de producto, pero la documentación no permite atribuirle los mismos endpoints internos que Playnite. [Guía oficial del gestor de tiendas](https://feedback.launchbox-app.com/en/help/articles/1554502-managing-storefront-games-in-launchbox).

### Legendary: alternativa técnica

Revisión consultada: `42f6bdeadde3a9526dc8eb713763476999ac217b`.

Legendary dispone de autenticación web y listado de juegos; su CLI puede producir JSON y contemplar títulos gestionados por otras tiendas. Su API implementa paginación de biblioteca y consultas de logros. Son referencias útiles o un posible backend externo. No se ha instalado ni ejecutado Legendary durante este estudio. [CLI](https://github.com/legendary-gl/legendary/blob/42f6bdeadde3a9526dc8eb713763476999ac217b/legendary/cli.py), [cliente Epic](https://github.com/legendary-gl/legendary/blob/42f6bdeadde3a9526dc8eb713763476999ac217b/legendary/api/egs.py).

Su README documenta que importar la autenticación del launcher mediante `auth --import` puede cerrar la sesión de ese cliente. Por eso la propuesta usa una conexión propia y explícita. [README de Legendary](https://github.com/legendary-gl/legendary/blob/42f6bdeadde3a9526dc8eb713763476999ac217b/README.md). Las licencias de los proyectos examinados son MIT para PlayniteExtensions y GPL-3.0 para Legendary; no se ha incorporado código de ninguno. [Licencia de PlayniteExtensions](https://github.com/JosefNemec/PlayniteExtensions/blob/886468f65724e6fd104f3a09847a17ba57cfb430/LICENSE.md), [licencia de Legendary](https://github.com/legendary-gl/legendary/blob/42f6bdeadde3a9526dc8eb713763476999ac217b/LICENSE).

## Propuesta para LauncherLess

### 1. Validar primero el acceso de cuenta

Un prototipo debe demostrar un flujo de autenticación aceptado y permisos suficientes para los servicios del launcher. No basta con crear un cliente de EOS para otro producto ni con copiar una configuración de OAuth y darla por compatible. Los endpoints observados en los conectores son evidencia del protocolo utilizado; no garantizan soporte público estable para LauncherLess.

La primera vía propuesta es navegador del sistema con las páginas oficiales de Epic, más entrada de código de autorización como alternativa. Un retorno automático a la aplicación solo se incorporará cuando se valide que el cliente y la URI de retorno lo permiten. WebView2 puede estudiarse después; no es un requisito de la importación.

La sesión se guarda mediante DPAPI CurrentUser, aprovechando el patrón ya usado por Steam. Se almacenan identidad de cuenta, caducidad y material renovable cifrado. La contraseña y los códigos de segundo factor permanecen en el flujo de Epic. Los tokens y códigos no deben aparecer en mensajes de error o registros. Desconectar elimina la sesión conservando organización e historial local.

### 2. Implementar consultas separadas

Estas rutas proceden del cliente de Playnite citado arriba; son contratos observados y requieren validación durante el prototipo:

| Operación | Ruta observada | Tratamiento propuesto |
| --- | --- | --- |
| Sesión | `POST /account/api/oauth/token` | Canje inicial y renovación; validar autorización del cliente |
| Biblioteca | `GET /library/api/public/items` | Pedir metadatos y Windows; consumir todos los cursores |
| Catálogo | `GET /catalog/api/shared/namespace/{namespace}/bulk/items` | Resolver los identificadores obtenidos, con país e idioma configurables |
| Horas | `GET /library/api/public/playtime/account/{accountId}/all` | Asociar por artefacto y validar unidades/ausencia de datos |

Clases propuestas: `EpicAuthenticationService`, `EpicSessionStore`, `EpicApiClient`, `EpicLibrarySyncService` y `EpicCatalogCache`. El escáner local sigue siendo responsable de localizar instalaciones. El cliente HTTP expone operaciones pequeñas, cancelables y con respuestas tipadas; la capa de sincronización decide cómo persistirlas.

### 3. Mantener identidad estable e importaciones repetibles

Guardar `namespace`, `catalogItemId` y `appName`/artefacto, además del ID local de la copia. Mantener compatibilidad con las copias actuales, cuyo `ExternalId` es el nombre de aplicación, y reconciliarlas al completar los identificadores; no crear otra copia al encontrarla online.

Separar en el modelo: producto de tienda, propiedad de una cuenta e instalación en este PC. Una tabla de cuentas y una relación cuenta–copia permiten cambiar de cuenta sin atribuirle compras ajenas. La primera interfaz puede limitarse a una cuenta Epic activa, aunque la asociación persistida debe ser explícita. Las copias descubiertas localmente pueden existir sin cuenta conectada.

Los juegos reclamados gratuitamente aparecen como adquiridos cuando Epic los devuelve en el inventario; no deben deducirse a partir de promociones activas. Filtrar contenido de motor y DLC no ejecutable. Los títulos que dependen de EA o Ubisoft deben identificarse como tales y tener una política visible, en vez de desaparecer sin explicación.

Repetir una sincronización actualiza la misma copia. Conserva favoritos, ocultación, colecciones, títulos personalizados y carátulas del usuario. El emparejamiento con Steam requiere la misma edición; un título parecido no justifica agrupar un remaster o un paquete diferente. Mantener entradas separadas cuando la coincidencia sea ambigua.

### 4. Añadir propiedad e instalación a la interfaz

En Conexiones, Epic tendrá cuenta conectada, última sincronización, selección de todos/adquiridos o solo instalados y un resumen de importación. Un fallo de sesión debe ofrecer reconectar; una biblioteca vacía debe distinguirse de un error de carga.

Un juego adquirido no instalado necesita un estado legible y una acción como «Abrir biblioteca de Epic para instalar». Solo mostrar «Jugar» cuando exista una copia utilizable. Para las copias instaladas, conservar el URI de lanzamiento actual con sus identificadores. La instalación y actualización siguen a cargo del cliente oficial. Un escaneo posterior actualiza el estado al detectar o perder sus manifiestos.

### 5. Tratar imágenes y horas como capacidades independientes

El modelo de catálogo examinado incluye `keyImages`, con URL y tipo, pero ello no garantiza una portada adecuada para todos los juegos. Seleccionar imágenes por función y proporción, descargarlas en una caché local y conservar un título legible cuando falten. Las carátulas manuales tienen prioridad. La importación de propiedad debe terminar aunque fallen algunas imágenes. [Modelo de catálogo](https://github.com/JosefNemec/PlayniteExtensions/blob/886468f65724e6fd104f3a09847a17ba57cfb430/source/Libraries/EpicLibrary/Models/CatalogResponse.cs).

El tiempo de Epic se sincroniza como contador acumulado de su copia: se reemplaza el valor conocido, no se suma otra vez en cada consulta. Si el mismo juego está agrupado con Steam, se suman ambos contadores. No sumar además sesiones locales que ya estén representadas por el contador de Epic. La integración actual, que delega el inicio en Epic y no cuenta esas sesiones localmente, facilita esa regla.

Si la consulta de horas falla, mantener el último valor conocido y marcarlo pendiente. No transformar ausencia en cero ni inventar una fecha de última partida a partir de la fecha de sincronización. La reconstrucción de sesiones históricas no forma parte de esta importación.

Los logros merecen un trabajo independiente: hay consultas en Legendary, pero deben comprobarse definiciones, desbloqueos, cobertura por juego y compatibilidad de la sesión. No anunciar sincronización universal ni contar un juego sin datos como completado.

### 6. Sincronización resistente

Obtener y validar el inventario completo antes de publicar cambios de propiedad. Limitar concurrencia de catálogo y medios, guardar caché y reintentar fallos transitorios con espera acotada. Un cursor repetido o una página inválida debe interrumpir el inventario como incompleto.

Renovar la sesión una vez ante un fallo de autenticación; si no funciona, pedir reconexión. Tratar permisos insuficientes, límite de peticiones y servicio no disponible como estados diferentes. Una respuesta vacía o un fallo parcial no debe borrar la biblioteca ni resetear horas. Solo revisar ausencias después de una instantánea completa de la cuenta correcta, conservando el historial local.

El informe final debe separar adquiridos encontrados, juegos añadidos, copias vinculadas, instalados detectados y metadatos pendientes. Comprobar que la vista haya recargado la base antes de anunciar que la biblioteca está lista, para evitar repetir el fallo de estado vacío que apareció con Steam.

## Versiones propuestas y criterios de salida

Son entregas propuestas para este conector; no describen capacidades ya publicadas ni sustituyen automáticamente la fase pendiente de emuladores.

| Versión | Entrega | Criterio de salida |
| --- | --- | --- |
| `0.6.0-dev.1` | Prueba de autenticación y lectura | Una cuenta autorizada devuelve inventario paginado y sesión renovable; acceso y alcance validados |
| `0.6.0-alpha.1` | Biblioteca adquirida e instalados | Importa un título no instalado; segunda ejecución no duplica; reconcilia las copias locales actuales; ocultos y colecciones se conservan |
| `0.6.0-alpha.2` | Metadatos y tiempo por copia | Imágenes con alternativa, contador repetible sin duplicar horas, agrupación conservadora con Steam y estado de instalación correcto |
| `0.6.0-beta.1` | Recuperación y distribución | Paginación extensa, caducidad, cancelación, errores de permisos, falta de red y cambio de cuenta comprobados; migración conserva la biblioteca |
| Posterior, condicionada | Logros Epic | Definiciones y progreso contrastados para juegos compatibles; sin fecha ni promesa de cobertura completa |

La validación deberá incluir datos sintéticos de varias páginas, códigos expirados, catálogo parcial, DLC, ediciones ambiguas y cambios de instalación. Las comprobaciones autenticadas requieren una cuenta de prueba autorizada. No se ejecutaron durante este estudio.

## Decisión recomendada

Implementar el conector nativo siguiendo las responsabilidades observadas en Playnite. Encaja con la base WPF/.NET y permite controlar almacenamiento cifrado, cancelación y estados de interfaz. Mantener Legendary como alternativa de backend si la prueba de acceso o el coste de mantenimiento del protocolo lo justifican; su integración exigiría además gestión de versión, proceso externo, formato JSON y sesión.

El siguiente paso técnico es `0.6.0-dev.1`, no ampliar la búsqueda de carpetas: los manifiestos solo pueden informar de lo instalado, mientras que el inventario de cuenta aporta los juegos adquiridos no instalados.
