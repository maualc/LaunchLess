# Inicio de sesión de tiendas desde páginas oficiales

Estado: implementación en el árbol de trabajo. Comprobaciones automáticas completadas el 30 de octubre de 2026; pruebas reales de inicio de sesión pendientes.

## 1. Objetivo

Ofrecer «Conectar Steam», «Conectar Epic» y «Conectar GOG»: se abre la página oficial, el usuario completa su contraseña, QR, CAPTCHA o segundo factor y LauncherLess recoge automáticamente el resultado. Pegar códigos queda como alternativa de recuperación para Epic. La clave API de Steam queda como método avanzado cuando una capacidad la necesite.

La sincronización periódica reutiliza la sesión guardada. Solo se abre una ventana de acceso al pulsar Conectar o Reconectar; un trabajo en segundo plano que encuentre una sesión caducada muestra «Necesita iniciar sesión» y conserva la biblioteca.

## 2. Hallazgos y decisión técnica

- LauncherLess ya incluye WebView2 y `StoreAccountWindow.cs` para GOG: muestra su página oficial, mantiene un perfil web propio y utiliza sus cookies para leer la biblioteca. No hay que añadir otro motor de navegador.
- Epic usa actualmente `EpicAuthenticationWindow`, `EpicAuthenticationService.OpenSignIn/OpenAuthorizationCode` y `EpicApiClient.ExchangeCodeAsync`. El usuario copia el código entre navegador y aplicación. La renovación y protección de la sesión ya existen.
- Steam usa SteamID y clave API a través de `SteamCredentialStore`, `SteamIntegrationService` y `SteamWebApiClient`. Cambiar únicamente la ventana de acceso no sustituye esta dependencia.
- Playnite abre una vista web para Epic y obtiene el código del resultado de autorización. Heroic también utiliza una vista integrada y reconoce el destino localhost con el código. Su modo de pegar códigos es una alternativa, no un requisito del acceso normal. Fuentes: [Playnite EpicAccountClient](https://github.com/JosefNemec/PlayniteExtensions/blob/master/source/Libraries/EpicLibrary/Services/EpicAccountClient.cs), [Heroic WebView](https://github.com/Heroic-Games-Launcher/HeroicGamesLauncher/blob/main/src/frontend/screens/WebView/index.tsx).
- Playnite obtiene una sesión de Steam desde la página oficial: lee SteamID y un token web de la configuración de la página autenticada. Su importador envía ese token como `access_token` para consultar la biblioteca. Es una integración dependiente de la web de Steam, que puede cambiar. Fuentes: [SteamStoreService](https://github.com/JosefNemec/PlayniteExtensions/blob/master/source/Libraries/SteamLibrary/Services/SteamStoreService.cs), [PlayerService](https://github.com/JosefNemec/PlayniteExtensions/blob/master/source/Libraries/SteamLibrary/Services/PlayerService.cs).

**Decisión para la primera entrega:** navegador integrado WebView2 con página y origen oficial visibles. El navegador predeterminado del sistema será una ampliación condicionada a disponer de una redirección admitida para nuestro cliente. No prometer retorno automático desde Chrome/Edge con las credenciales de otro cliente.

Steam OpenID devuelve la identidad de la cuenta, pero no concede por sí solo acceso a biblioteca privada y logros. El OAuth documentado por Valve requiere un Client ID obtenido de Valve y tiene restricciones de admisión; no es una sustitución disponible automáticamente para LauncherLess. Fuentes: [autenticación Steam](https://partner.steamgames.com/doc/features/auth), [OAuth Steam](https://partner.steamgames.com/doc/webapi_overview/oauth).

El OAuth de Epic documenta redirecciones configuradas para una aplicación. Ese flujo y sus permisos no prueban acceso al inventario completo del cliente de tienda. La compatibilidad actual de LauncherLess debe validarse independientemente. Fuente: [Epic Auth Web APIs](https://dev.epicgames.com/docs/web-api-ref/authentication).

## 3. Experiencia de usuario

1. Pulsar Conectar en la tienda correspondiente.
2. Mostrar ventana «Iniciar sesión en Steam/Epic/GOG» con dominio oficial y opción Cancelar.
3. Mostrar la página real del proveedor. No crear formularios propios que reciban sus contraseñas.
4. Detectar automáticamente la autorización terminada y mostrar «Comprobando cuenta…».
5. Verificar la identidad y las capacidades disponibles; mostrar nombre y cuenta antes de importar.
6. Guardar la sesión y pasar a «Sincronizando biblioteca…», con progreso separado del acceso.
7. Cerrar la ventana al finalizar y restaurar el foco al botón de conexión que la abrió.

Estados separados: Desconectado, Iniciando sesión, Comprobando cuenta, Conectado, Necesita iniciar sesión y Error recuperable. «Conectado» no significa que todos los proveedores expongan logros.

En modo mando, abrir el mismo flujo de escritorio y devolver el foco al modo mando al terminar. Mantener teclado, QR y segundo factor del proveedor; no anunciar que todo el formulario web puede manejarse exclusivamente con mando.

## 4. Infraestructura compartida

Crear un host WPF `StoreSignInWindow` y un coordinador `StoreAuthenticationCoordinator`. Extraer de `StoreAccountWindow` el arranque de WebView2, perfil por tienda, cierre y cancelación. Mantener la lógica específica de cada tienda en adaptadores.

Contrato sugerido `IStoreSignInAdapter`:

- Proveedor y URL inicial.
- Política de destinos permitidos y ventanas auxiliares.
- Detección del resultado mediante navegación o respuesta del proveedor.
- Validación de identidad y capacidades.
- Renovación/desconexión mediante los servicios existentes cuando corresponda.

Resultado `StoreConnectionResult`: proveedor, ID estable de cuenta, nombre, método de acceso y capacidades comprobadas (biblioteca, horas, logros y sincronización desatendida). Los secretos se entregan a un almacén específico; no deben aparecer en `ToString`, bindings, mensajes o logs.

Una sola operación de conexión por tienda. Usar CancellationToken y un identificador de intento; rechazar respuestas de intentos cerrados o sustituidos. Un evento de navegación repetido no puede canjear el mismo código dos veces.

Aislar perfiles en `%LocalAppData%/LauncherLess/WebProfiles/{provider}`. No leer los perfiles de Chrome, Edge ni de otros lanzadores. Reutilizar DPAPI para secretos exportados del navegador; las cookies del perfil conservan su protección propia de WebView2.

La política de navegación debe comprobar esquema, host exacto y ruta esperada. No usar `Contains` para reconocer tiendas ni aceptar cualquier dominio terminado en texto parecido al del proveedor. El acceso federado requiere destinos verificados por proveedor y gestión explícita de ventanas auxiliares; no abrir todos los enlaces externos dentro del host.

## 5. Epic: primera implementación

1. Conservar `EpicAuthenticationService.AuthenticateAsync` como validación y lectura inicial de biblioteca.
2. Añadir acceso integrado a `EpicAuthenticationWindow`, con la ruta oficial de acceso que usa el perfil compatible existente.
3. Observar NavigationStarting, cambios de origen y finalización de carga. Capturar el código solo desde la ruta de retorno prevista por ese flujo, asociada al intento activo. Interceptar el retorno antes de cargar una página localhost; no abrir un servidor local genérico para este método.
4. Si el proveedor devuelve el resultado en contenido en vez de navegación, leer únicamente la respuesta de la página oficial prevista y analizar su estructura. No buscar un código mediante una expresión regular en cualquier página visitada.
5. Canjear el código una sola vez con `ExchangeCodeAsync`, verificar cuenta y biblioteca y reutilizar `EpicSessionStore` y `EpicSessionManager`.
6. Mantener «Usar código manual» como alternativa visible cuando falla WebView2/CAPTCHA o el proveedor bloquea el navegador integrado.
7. Reutilizar el refresh token al sincronizar. Si deja de ser válido, solicitar Reconectar sin borrar juegos, organización ni progreso guardado.

No introducir Legendary: el cambio es de captura de autorización y presentación, no del motor de biblioteca o instalaciones.

## 6. Steam: comprobación técnica antes de cerrar el alcance

Realizar primero una prueba aislada con WebView2 y una cuenta real autorizada por el usuario:

1. Abrir el acceso oficial de Steam, permitir Steam Guard/QR y detectar una página autenticada.
2. Obtener SteamID y token de la sesión web propia siguiendo el comportamiento observado en Playnite, encapsulando el analizador de la página para poder cambiarlo.
3. Consultar biblioteca y horas con `access_token`; comprobar respuesta completa y cuenta correspondiente.
4. Comprobar por separado catálogo y progreso de logros. El hecho de importar la biblioteca no demuestra que el token autorice los endpoints que usa ahora `SteamWebApiClient.Achievements`.
5. Probar caducidad, reinicio y recuperación de token desde el perfil web guardado sin pedir de nuevo la contraseña cuando siga vigente.

Entregable de esta prueba: matriz verificada de biblioteca, horas y logros con perfiles público/privado, indicando qué funciona con sesión web y qué requiere otra credencial. No declarar «logros disponibles» por haber obtenido únicamente un SteamID.

Después de esa prueba:

- Crear `SteamWebSessionService` y un almacén protegido de la sesión, separado de `SteamCredentialStore`.
- Separar el contexto de autorización del cliente HTTP: `ApiKey` o `WebSession`. Evitar una sustitución global de `key` por `access_token` para métodos no comprobados.
- Mantener la clave API existente como método avanzado. No borrarla al conectar mediante web.
- Si los logros no funcionan con el token verificado, permitir importar biblioteca mediante web y mostrar la capacidad adicional pendiente. Investigar una fuente web autenticada para logros como trabajo separado; no presentar datos desconocidos como cero.
- Adaptar `IsSteamConnected`, `CanSyncSelectedCopy` y la cola para que consulten capacidades reales y no únicamente la existencia de la clave.

## 7. GOG y otros proveedores

GOG ya evita copiar códigos. Unificar su presentación con el host común manteniendo `AccountLibraryClient.ReadGogAsync` y sus comprobaciones de integridad. Al detectar una sesión válida, habilitar o iniciar la importación de forma explícita y coherente con el resto.

No cambiar a OAuth de Galaxy solo para homogeneizar la interfaz: implicaría nuevos tokens, endpoints y renovación. Se podrá evaluar después si hace falta sincronización desatendida para GOG.

EA y otros proveedores sin integración de cuenta actual quedan fuera de esta entrega. El escaneo local de Rockstar conserva su alcance; una ventana de login por sí sola no añade una API de biblioteca.

## 8. Navegador externo: ampliación posterior

Usarlo cuando el proveedor permita registrar el cliente, las capacidades necesarias y una URL de retorno. Implementar entonces loopback en 127.0.0.1 con puerto efímero o protocolo propio, según lo admitido por ese proveedor. Aplicar state aleatorio, validación estricta del retorno y PKCE cuando el flujo lo soporte; cerrar el receptor al cancelar o terminar.

Abrir una página en el navegador externo no permite leer sus cookies ni capturar la URL final desde LauncherLess. No resolverlo registrando el dominio de la tienda, usando un servicio de terceros que reciba códigos o reutilizando una redirección arbitraria no admitida por el cliente.

## 9. Persistencia y sincronización

Conservar las conexiones actuales y las claves API protegidas. Cualquier cambio de formato de credenciales necesita versión y migración; no guardar tokens como preferencias de texto plano.

Cambiar cuenta debe verificar la nueva identidad antes de activarla. Coordinar la activación con `SyncCoordinator` para impedir que resultados de la cuenta anterior se guarden como si fueran de la nueva. Cancelar o descartar solicitudes antiguas y recargar capacidades y logros de la cuenta elegida.

Desconectar cancela operaciones del proveedor, elimina sus credenciales y ofrece limpiar su perfil web propio. Conserva la biblioteca y las estadísticas históricas, etiquetadas con su cuenta y estado sin conexión.

## 10. Orden y criterios de aceptación

1. Prueba de viabilidad de Steam, matriz de capacidades y comprobación del retorno de Epic con WebView2.
2. Host común y login automático de Epic; alternativa manual conservada.
3. Integración de sesión web Steam en biblioteca y sincronización; logros según capacidades verificadas.
4. Unificar la ventana GOG y la presentación de conexiones en escritorio/mando.
5. Documentar compatibilidad verificada y fallos recuperables antes de publicar un instalador.

Comprobaciones deterministas: destinos permitidos/rechazados, retorno mal formado, código repetido, cancelación, timeout, resultado tardío, cambio de cuenta durante sincronización, renovación y redacción de secretos en errores. Mantener fixtures separados del login real.

Pruebas manuales: acceso con QR/Steam Guard, Epic con segundo factor/CAPTCHA/acceso federado, GOG, reinicio, sesión caducada, perfil privado, WebView2 ausente y desconexión. El criterio principal es completar el flujo normal de Epic y Steam sin copiar un código ni una clave para importar las capacidades anunciadas. Si una capacidad requiere credenciales adicionales, indicarlo expresamente antes de darla por disponible.

## 11. Instrucciones de ejecución para el modelo implementador

Esta sección convierte las decisiones anteriores en tareas concretas. Los nombres nuevos son propuestas de implementación; comprobar primero si ya existe un componente equivalente. El pseudocódigo de este documento describe contratos, no código listo para pegar.

### 11.1 Reglas que no deben reinterpretarse

1. Primera entrega: WebView2 integrado. El navegador externo no es una dependencia del flujo principal.
2. Epic conserva sus clientes HTTP, protección de sesión y renovación existentes. Sustituir la captura manual por una captura automática.
3. Steam necesita una prueba de capacidades antes de ofrecer el nuevo método como completo. No sustituir automáticamente todos los parámetros `key` por `access_token`.
4. GOG conserva el importador actual basado en sesión web. No migrarlo a Galaxy OAuth en esta tarea.
5. El código manual de Epic y la clave API Steam siguen disponibles en Opciones avanzadas.
6. Ningún trabajo programado puede abrir una ventana web por su cuenta.
7. No añadir Legendary, otro motor de navegador ni un servidor externo.
8. Mantener las credenciales actuales durante la prueba de una nueva conexión. Cancelar o fallar no debe desconectar una cuenta que funcionaba.
9. No reutilizar automáticamente una clave API de una cuenta Steam para consultar otra cuenta conectada mediante web.
10. No cambiar versión, regenerar instalador, hacer commit o push como efecto de implementar este documento. Esas acciones requieren su solicitud correspondiente y las reglas de AGENTS.md.

### 11.2 Archivos existentes que se deben leer antes de editar

| Archivo | Responsabilidad actual | Cambio previsto |
| --- | --- | --- |
| `MainWindow.xaml` y `MainWindow.xaml.cs` | Conexiones, entrada de clave Steam y apertura de diálogos | Botones de acceso web y opciones avanzadas; coordinar activación de cuenta |
| `EpicAuthenticationWindow.xaml` y `.xaml.cs` | Captura manual de código | Acceso integrado principal y alternativa manual |
| `StoreAccountWindow.cs` | WebView2 e importación GOG | Extraer host compartido sin perder comportamiento GOG |
| `Services/Epic/EpicAuthenticationService.cs` | Validación de cuenta e importación inicial | Reutilizar `AuthenticateAsync` con el código capturado |
| `Services/Epic/EpicApiClient.cs` | Canje y renovación de tokens | Mantener endpoints y validaciones; no mezclar con la UI |
| `Services/Epic/EpicSessionStore.cs` y `EpicSessionManager.cs` | Persistencia y renovación | Reutilizar; revisar identidad al activar cuenta |
| `Services/SteamCredentialStore.cs` | Clave API protegida y SteamID | Conservar formato existente y método avanzado |
| `Services/SteamIntegrationService.cs` | Importación Steam | Recibir un contexto de autorización según operación |
| `Services/SteamWebApiClient.cs` y `.Achievements.cs` | Consultas Steam actuales | Admitir sesión web solo en métodos comprobados |
| `Services/SyncCoordinator.cs` | Sincronización y mantenimiento | Impedir cambios de cuenta durante escrituras de la cuenta anterior |
| `ViewModels/MainViewModel.cs` y `.Epic.cs` | Estado de conexión y comandos | Separar identidad conectada de capacidades disponibles |
| `Services/LibraryBackupService.cs` | Copias y restauración | Excluir las nuevas credenciales y perfiles web |

Todas las rutas de esta tabla son relativas a `src/LauncherLess.Desktop`.

### 11.3 Componentes nuevos propuestos

Crear bajo `Models/Authentication`, `Services/Authentication` y la presentación WPF correspondiente:

```csharp
enum StoreSignInState
{
    Idle, OpeningBrowser, WaitingForUser, CapturingAuthorization,
    VerifyingAccount, ReadyToActivate, Completed, Cancelled,
    NeedsSignIn, Failed
}

enum StoreCredentialKind { EpicSession, SteamWebSession, SteamApiKey, GogWebProfile }
enum CapabilityState { Available, NotVerified, Unsupported, NeedsSignIn }

record StoreCapability(CapabilityState State, string Reason);
record StoreCapabilities(
    StoreCapability Library,
    StoreCapability Playtime,
    StoreCapability Achievements);

record StoreAccountIdentity(string Provider, string AccountId, string DisplayName);
record StoreConnectionSummary(
    StoreAccountIdentity Account,
    StoreCredentialKind Method,
    StoreCapabilities Capabilities);
```

No incluir secretos en estos records: un record genera un `ToString` que imprime sus propiedades. El material de autorización debe ser una clase interna de vida corta, sin `ToString` con datos sensibles, entregada directamente al servicio de canje o al almacén protegido.

Separar dos resultados:

- **Candidato verificado:** identidad y credenciales válidas, pero todavía no activadas en la biblioteca.
- **Conexión activada:** cuenta guardada, contexto de sincronización actualizado y UI notificada.

`StoreSignInWindow` muestra páginas y estados; no escribe en LibraryStore. `StoreAuthenticationCoordinator` ejecuta el intento y devuelve el candidato. El servicio de activación realiza la escritura coordinada con SyncCoordinator. Los adaptadores contienen únicamente las diferencias de cada proveedor.

No crear una interfaz que obligue a todas las tiendas a devolver un código OAuth: GOG devuelve acceso mediante perfil/cookies y Steam puede devolver un token web.

### 11.4 Flujo exacto de una conexión

```text
Usuario pulsa Conectar
  -> adquirir exclusión de intentos del proveedor sin bloquear la UI
  -> guardar referencia al control que tenía el foco
  -> crear AttemptId y CancellationTokenSource
  -> abrir host WebView2 en el Dispatcher de WPF
  -> esperar acción del usuario en la página oficial
  -> reconocer una autorización candidata por el adaptador
  -> reservar su consumo una sola vez
  -> verificar identidad y capacidades por red
  -> mostrar cuenta y preparar activación
  -> entrar en mantenimiento de SyncCoordinator
  -> descartar/cancelar trabajo de la cuenta anterior
  -> guardar credenciales y activar cuenta de forma coherente
  -> salir de mantenimiento
  -> iniciar sincronización inicial por el coordinador existente
  -> cerrar el diálogo y restaurar foco
```

No mantener el modo mantenimiento mientras el usuario está escribiendo contraseña o resolviendo CAPTCHA: puede tardar varios minutos. La exclusión del intento de login y el mantenimiento del sincronizador son mecanismos diferentes.

Tiempo orientativo configurable: 10 minutos para la interacción y 30–60 segundos para una consulta HTTP. Un timeout de red después del login no demuestra que la contraseña sea incorrecta. Mostrar un error recuperable y conservar la cuenta activa anterior.

### 11.5 Cancelación y resultados tardíos

- El coordinador guarda el intento activo por proveedor. Antes de aplicar cualquier resultado, comparar su AttemptId con el actual y comprobar el token.
- Capturar autorización mediante un cambio atómico `WaitingForUser -> CapturingAuthorization`. Los eventos repetidos posteriores no ejecutan otro canje.
- Al cerrar: cancelar, desuscribir eventos WebView2, liberar la vista en el Dispatcher y completar el intento como Cancelled.
- Un resultado HTTP que llegue después del cierre se descarta antes de guardar credenciales o seleccionar cuenta.
- No usar `Task.Run` para acceder a WebView2. Sus métodos se invocan en el hilo de la UI; las consultas HttpClient usan await.
- Si el usuario inicia otro intento, cancelar el anterior o impedir el segundo con un estado visible. No permitir dos diálogos activos de la misma tienda.
- La ventana solo puede completar una vez su resultado; modelar esta regla con un TaskCompletionSource o equivalente con continuaciones asíncronas.

### 11.6 Política del navegador

Implementar y probar una función pura por proveedor que clasifique cada destino como:

```text
AllowOfficialPage / CaptureAuthorization / OpenVerifiedFederatedPopup / Reject
```

Capturar el retorno esperado **antes** de aplicar la prohibición general de HTTP/localhost, porque el retorno compatible de Epic puede usar ese destino. Esa excepción únicamente captura la URI: no navega a localhost ni acepta tráfico de red local.

Para cada URI: exigir URI absoluta, esquema esperado, ausencia de usuario/contraseña en URI, host exacto, puerto permitido y ruta exacta de callback. Rechazar parámetros de código duplicados, vacíos, demasiado largos o con formato inválido. Usar un analizador de query; no partir la cadena con `Split("code=")`.

No aceptar `localhost.ejemplo.com`, `epicgames.com.ejemplo.com`, un iframe arbitrario ni un enlace cualquiera que contenga `code=`. Asociar la captura al intento y a una navegación originada por su flujo oficial. Si el protocolo compatible no proporciona state, no fingir esa protección: limitar el intento al host web propio, comprobar origen y validar la identidad devuelta por el canje.

Mantener deshabilitados descargas, herramientas de desarrollo y mensajes web arbitrarios. Las ventanas de Google/Apple u otro acceso federado requieren una política explícita y una prueba manual; no permitir dominios desconocidos solo para evitar un bloqueo. Si un proveedor rechaza el navegador integrado, ofrecer el método alternativo y registrar una categoría de error sin su URL sensible.

Si hace falta leer JSON o configuración de la página, ejecutar una operación mínima y fija desde código propio, únicamente sobre el documento superior del origen y ruta autorizados. No inyectar scripts que lean campos de contraseña, códigos de segundo factor o formularios completos.

### 11.7 Detalle de Epic

El perfil de compatibilidad actual utiliza un Client ID del ecosistema del lanzador, no un cliente OAuth registrado por LauncherLess. Por eso no añadir `redirect_uri=http://127.0.0.1:...` esperando que el proveedor lo acepte.

El primer prototipo debe anotar, con secretos redactados, la secuencia de hosts/rutas y el formato final que devuelve el login compatible. Validar si se obtiene una navegación de retorno o un resultado dentro de una página oficial. Implementar únicamente el formato observado y documentado; no admitir cualquier texto que parezca un código.

El código capturado pasa a `EpicAuthenticationService.AuthenticateAsync`, que ya canjea, valida cuenta y obtiene biblioteca. No persistir el código. Reutilizar `EpicSessionStore` para la sesión resultante. Si la lectura inicial de biblioteca forma parte de la validación y falla, no sustituir todavía la conexión anterior.

La alternativa manual utiliza exactamente el mismo servicio de canje y validación. Diferencia de presentación, no una segunda implementación HTTP.

### 11.8 Detalle de Steam y puerta de decisión

Crear primero `SteamWebSessionProbe` o equivalente como herramienta aislada de desarrollo. No activar botones de producción basados en una prueba que únicamente ha obtenido el SteamID.

El analizador de la página oficial debe devolver un resultado explícito:

```text
NotLoggedIn / LoggedInWithToken / PageFormatChanged / InvalidAccount / InvalidToken
```

La configuración de página observada en Playnite contiene `application_config`, `data-userinfo` y `data-store_user_config`. Son puntos de compatibilidad de una web, no un contrato oficial estable. Mantener el analizador en un archivo separado y usar fixtures con tokens sintéticos. Si cambian o faltan, detener la conexión con un mensaje recuperable; no interpretar su ausencia como una biblioteca vacía.

Comprobar biblioteca, horas y logros en operaciones separadas. Registrar para cada una: cuenta consultada, resultado completo/parcial, error de autorización/privacidad y fecha de la comprobación; nunca registrar el token.

Decisión tras el prototipo:

| Resultado | Implementación permitida |
| --- | --- |
| Biblioteca válida con token | Añadir importación Steam web |
| Horas verificadas | Activar capacidad de horas |
| Logros completos con el método probado | Activar capacidad de logros |
| Logros no autorizados o formato sin verificar | Mostrar capacidad pendiente y conservar alternativa API |
| Token obtenido, pero biblioteca no verificable | No anunciar la conexión como lista para importar |
| Perfil privado o respuesta parcial | Conservar caché; nunca guardar un falso catálogo vacío |

Introducir `SteamAuthorizationContext` como clase con método de acceso a la credencial y tipo ApiKey/WebSession. Cada operación elige solo los métodos de autorización que se hayan comprobado para ese endpoint. Una clave API guardada tiene su SteamID asociado; no utilizarla como fallback de otra identidad.

Para renovar una sesión web, volver a obtener un token desde la página oficial usando el perfil de WebView2 propio. No inventar un refresh token de Steam si el método no lo entrega. La renovación puede necesitar una vista invisible, pero debe ejecutarse en el Dispatcher y nunca mostrar un diálogo durante tareas automáticas. Si exige interacción, devolver NeedsSignIn.

### 11.9 Guardado, cambio de cuenta y perfiles

Para Steam, reutilizar Preferences únicamente si el valor es un sobre cifrado con DPAPI, por ejemplo `steam.webSession.protected.v1`. Guardar juntos el AccountId, referencia del perfil web y metadatos del token dentro de ese sobre para evitar asociaciones inconsistentes. Mantener las preferencias actuales `steam.apiKey.protected` y `steam.id` compatibles hasta completar la migración de sus consumidores.

No sobrescribir `steam.id` al principio del login: hacerlo puede cambiar el perfil activo mientras trabajos antiguos siguen usando otra credencial. Activar identidad y autorización de forma coordinada, y actualizar después las propiedades del MainViewModel. Si se usan varias preferencias, realizar la operación de persistencia en una transacción mediante LibraryStore.

Para cambiar de cuenta, utilizar un perfil web candidato separado si hay que limpiar cookies. No borrar el perfil de la cuenta activa antes de verificar la nueva. Activar la referencia del perfil candidato al guardar la conexión. En cancelación o fallo, conservar la referencia anterior y eliminar únicamente el candidato cuando sus vistas estén cerradas.

GOG puede seguir utilizando su perfil existente durante la primera migración. No mover directorios de WebView2 que estén abiertos. Coordinar borrar datos de navegación con el cierre de sus vistas y con el estado del importador.

Actualizar las reglas de backup/exportación para excluir el nuevo sobre de credenciales. Los perfiles web no deben copiarse dentro de `.llbackup`. Al restaurar una biblioteca en otro usuario/equipo, credenciales ausentes o ilegibles significan «Reconectar»; no impiden restaurar los juegos.

### 11.10 Estado de UI y capacidades

`IsSteamConnected` y `IsEpicConnected` indican que existe una identidad/sesión utilizable según el estado conocido. Añadir capacidades separadas para decidir si se puede importar biblioteca, horas o logros. No calcular todas las capacidades a partir de un solo booleano.

Actualizar `CanSyncSelectedCopy`, `SyncAchievementsCommand`, la cola global y las conexiones del modo mando. Tras cambiar capacidades, notificar PropertyChanged y `NotifyCanExecuteChanged` de los comandos correspondientes.

Mensajes concretos:

- «Inicia sesión en la página de Steam» durante la interacción.
- «Comprobando tu cuenta de Epic…» durante la validación.
- «Conectado como {nombre}» tras activar la cuenta.
- «Biblioteca disponible. Los logros necesitan una conexión adicional» cuando esa sea la capacidad verificada.
- «Tu sesión ha caducado. Pulsa Reconectar» cuando se requiere interacción.

No cerrar el diálogo antes de guardar la conexión. Si la importación posterior falla después de activar una sesión válida, mantener la sesión y ofrecer Reintentar importación, distinguiendo el fallo de biblioteca de un fallo de acceso.

### 11.11 Cambios por entregas pequeñas

1. **Inventario y prototipos:** comprobar la matriz Steam y el retorno Epic; documentar resultados. No modificar todavía la sincronización programada.
2. **Host y coordinador:** implementar ventana común, cancelación, validación de navegación y resultado único. Conectar un adaptador simulado para probar los estados.
3. **Epic:** integrar captura real, servicio existente, activación y alternativa manual. Verificar que renovar sesión sigue funcionando.
4. **Steam biblioteca:** implementar parser, sesión protegida, contexto HTTP y migración compatible. Habilitar capacidades solo tras verificarlas.
5. **Steam logros y trabajos programados:** conectar únicamente los métodos probados; mostrar las limitaciones restantes.
6. **GOG y mando:** adaptar presentación y restauración del foco conservando el importador existente.
7. **Cierre:** comprobar backup, desconexión, cambio de cuenta, documentación y validación manual.

Cada entrega debe compilar. Evitar una reescritura simultánea de los clientes de las tres tiendas.

### 11.12 Comprobaciones y evidencia de finalización

Añadir comprobaciones a `tests/LauncherLess.Checks` siguiendo sus fixtures actuales. Los tests automáticos no deben abrir cuentas reales ni conectarse a una tienda para autenticar.

Casos obligatorios:

- Dos eventos de retorno iguales provocan un solo canje y una sola activación.
- Cerrar durante el canje impide guardar el resultado tardío.
- Retornos de host/ruta incorrectos y códigos duplicados se rechazan.
- Un cambio de cuenta no reutiliza credenciales, logros ni resultados pendientes de la anterior.
- Error de formato Steam y perfil privado no vacían la biblioteca.
- Una sesión Steam con biblioteca comprobada y logros desconocidos no habilita sincronizar logros.
- Reconexión fallida conserva la conexión anterior.
- Error de renovación en segundo plano produce NeedsSignIn sin abrir UI.
- Los backups y mensajes de error no contienen credenciales sintéticas usadas por los fixtures.

Ejecutar con el SDK local disponible en este repositorio:

```powershell
& .\.tools\dotnet\dotnet.exe build LauncherLess.slnx
& .\.tools\dotnet\dotnet.exe run --project tests/LauncherLess.Checks
& .\.tools\dotnet\dotnet.exe run --project tests/LauncherLess.Checks -- --controller
```

Si los argumentos del ejecutor de checks cambian, leer su Program antes de sustituir comandos. No considerar los fixtures de navegación como prueba de que un proveedor real acepta el flujo.

La entrega debe adjuntar una matriz manual con estado Comprobado/Pendiente/No disponible para cada tienda y capacidad. Detallar fecha, versión de WebView2, tipos de acceso ensayados y comportamiento tras reinicio/caducidad, sin nombres reales de cuenta ni secretos. Si no hay una cuenta disponible para probar, marcarlo pendiente explícitamente.

## 12. Estado de la implementación

La sección 10 describe el orden previsto al redactar el plan. El código de esta entrega ya aplica la mayor parte de ese diseño; la matriz siguiente diferencia lo que pasa fixtures automáticos de lo que todavía requiere una cuenta real.

### Trabajo entregado

- Añadido `StoreWebViewHost`, reutilizado por las ventanas de Steam, Epic y GOG. Mantiene perfiles separados bajo `%LocalAppData%/LauncherLess/WebProfiles`, bloquea destinos externos no reconocidos, descargas y permisos de página, y permite federación desde destinos incluidos explícitamente en la política.
- Añadido `StoreAuthenticationCoordinator` para impedir dos accesos simultáneos al mismo proveedor. Epic acepta un retorno local fijo o la respuesta esperada de la página oficial; el canje conserva la verificación de identidad y biblioteca existente. La entrada manual de código sigue disponible.
- Steam ahora abre la página oficial dentro de una ventana propia. El analizador lee únicamente `data-userinfo` y `data-store_user_config` de `#application_config`; la cuenta y el token candidato se verifican consultando la biblioteca antes de habilitar «Conectar con esta cuenta».
- El acceso web de Steam queda guardado cifrado con DPAPI. El token se envía como `access_token` solamente en la consulta de biblioteca comprobada; no se usa para logros. La clave API avanzada existente se conserva y solo habilita logros cuando pertenece al mismo SteamID de la sesión activa.
- La importación web de Steam exige un `game_count` coincidente y datos válidos de ID, nombre y horas en cada juego. Una respuesta parcial o inválida falla sin sustituir la biblioteca guardada. Una respuesta 401/403 requiere volver a conectar; no se intenta una renovación web invisible.
- La biblioteca, las horas y los logros de Steam tienen estados separados. La sincronización automática de logros se omite cuando esa capacidad no está verificada. Los backups no incluyen el token web; desconectar elimina sus credenciales y perfil privado además de la clave API.
- GOG conserva su importación basada en cookies y pasa a usar el host común. La importación sigue siendo una acción explícita del usuario.
- Los textos de horas desconocidas de Epic/GOG ya no afirman que el juego nunca se haya iniciado.

### Matriz de comprobación

| Proveedor/capacidad | Estado del código | Comprobación pendiente |
|---|---|---|
| Epic: login desde página oficial | Implementado con captura automática limitada a la ruta/respuesta esperada; alternativa de código manual conservada | Completar login real, federación, CAPTCHA/2FA y confirmar qué respuesta devuelve Epic actualmente |
| Epic: identidad y biblioteca | Se validan mediante `EpicAuthenticationService`; el resultado de biblioteca se reutiliza al activar la sesión | Confirmar con una cuenta autorizada y después de reiniciar la aplicación |
| Steam: identidad, biblioteca y horas | El flujo exige una respuesta completa de `GetOwnedGames` con `access_token`; almacena cuenta y token protegidos | Verificar aceptación del endpoint con sesión real, perfil público/privado, reinicio y expiración del token |
| Steam: logros | No habilitados por sesión web. La clave API avanzada sigue disponible y se asocia a su SteamID guardado | Probar logros con clave API y perfil correspondiente; no se declara soporte de logros web |
| GOG: acceso e importación | Se conserva la vista oficial, cookies del perfil WebView2 y botón de importación | Repetir login e importación reales tras el cambio al host compartido |
| Navegador predeterminado | No implementado | Requiere redirección registrada y admitida por cada proveedor |

Los tests automáticos usan tokens sintéticos y no abren páginas de inicio de sesión. Se ejecutaron:

```powershell
& .\.tools\dotnet\dotnet.exe build LauncherLess.slnx --no-restore
& .\.tools\dotnet\dotnet.exe run --project tests/LauncherLess.Checks
& .\.tools\dotnet\dotnet.exe run --project tests/LauncherLess.Checks -- --store-auth
& .\.tools\dotnet\dotnet.exe run --project tests/LauncherLess.Checks -- --controller
```

Resultados: compilación sin advertencias ni errores; suite completa 384 comprobaciones; suite de autenticación 35 comprobaciones; suite de mando 55 comprobaciones. La comprobación de resiliencia ejecutada aparte pasa 31 casos. Los fixtures confirman reglas de navegación, retornos falsos y códigos repetidos, un solo canje concurrente por intento, cancelación del intento, parsing, uso aislado de `access_token`, respuestas incompletas, DPAPI, desconexión y exclusión de credenciales en backups. No sustituyen las pruebas reales de la matriz anterior.

La versión de la aplicación se ha actualizado a 0.10.6 en el proyecto, el instalador y el README. El instalador generado es `artifacts/installer/LauncherLess-Setup-0.10.6.exe` (SHA-256 `97161092333493AF20C059A56BCD26C024851E78EF448FF32438E8A0C09743F3`).
