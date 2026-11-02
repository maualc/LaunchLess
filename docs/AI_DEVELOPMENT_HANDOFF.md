# Guía de transferencia para continuar LauncherLess

> **Fotografía histórica, no fuente actual.** Este documento conserva el estado del commit indicado debajo. Para la arquitectura y el estado de código actuales consulta [`ARCHITECTURE.md`](../ARCHITECTURE.md), [`README.md`](../README.md) y el [plan de la auditoría 0.11.7](PLAN_CORRECCION_AUDITORIA_0.11.7.md). Los números de versión, esquema y pruebas de las secciones siguientes describen aquella revisión.

| Dato | Valor |
|---|---|
| Fecha de referencia | 30 de octubre de 2026 |
| Versión del producto | 0.10.7 (preview) |
| Rama de referencia | `main` |
| Idioma del producto | Español |
| Propósito | Permitir que otro modelo o desarrollador continúe el trabajo conociendo la arquitectura, el comportamiento entregado, las restricciones importantes y la forma segura de validar cambios. |

> Esta guía describe el estado observado del repositorio en el commit `4f1e0c2` (`Add controller browser and bump version to 0.10.7`). Si el árbol de trabajo ha avanzado, las instrucciones y el código más recientes prevalecen sobre esta fotografía. Antes de editar, comprueba siempre el estado real de Git.

## 1. Qué es el producto

LauncherLess es una aplicación de escritorio para Windows que reúne en una biblioteca los juegos procedentes de tiendas, carpetas locales y emuladores. Permite organizarlos, iniciar copias, registrar sesiones locales, consultar logros, sincronizar datos compatibles y descubrir ofertas. No tiene un servicio de cuenta propio: la biblioteca y las credenciales se guardan localmente en el equipo.

La aplicación usa .NET 10, WPF/XAML, C#, SQLite y MVVM. El modo mando es una presentación de pantalla completa que reutiliza la biblioteca, los servicios y la persistencia de escritorio; no debe tratarse como otra aplicación ni como una segunda base de datos.

La rama `main` estaba sincronizada con `origin/main` en `4f1e0c2`, sin cambios pendientes antes de añadir esta guía. La versión está en `src/LauncherLess.Desktop/LauncherLess.Desktop.csproj` y es `0.10.7`. El instalador binario `artifacts/installer/LauncherLess-Setup-0.10.7.exe` no estaba presente al revisar el árbol; el script de compilación sí está disponible.

## 2. Instrucciones de trabajo para la siguiente IA

1. Lee `AGENTS.md` y `git status --short --branch` antes de empezar. No sobrescribas ni reviertas cambios que ya estuvieran en el árbol.
2. La regla del repositorio exige **pedir confirmación antes de cada commit**. Preparar, compilar o documentar no autoriza un commit. El mensaje de commit, si se autoriza, debe describir el cambio en inglés y no llevar prefijos como `feat:` o `fix:`.
3. No hagas push, publiques instaladores, actualices la versión ni cambies datos de una cuenta real salvo que la petición actual lo incluya.
4. Antes de implementar una petición, comprueba si ya existe una parte de la función. Los planes y documentos pueden ser anteriores a la implementación que finalmente llegó a `main`.
5. Conserva WPF, MVVM, la base SQLite y los servicios de proveedores actuales. Amplía los componentes existentes antes de crear una navegación o persistencia paralela.
6. Los textos que ve el usuario están en español. Mantén estados explícitos cuando un proveedor no ofrezca datos suficientes; no inventes compatibilidad, progreso ni propiedad.
7. Para una tarea concreta ejecuta las comprobaciones deterministas relevantes. No ejecutes comandos `live`, importadores de mantenimiento o flujos que accedan a cuentas reales sin que la tarea lo requiera.

## 3. Mapa de arquitectura

| Área | Responsabilidad y punto de entrada |
|---|---|
| Arranque y recursos compartidos | `src/LauncherLess.Desktop/App.xaml` y `App.xaml.cs`: recursos WPF, tema y ciclo de vida. |
| Ventana principal | `MainWindow.xaml`, `MainWindow.xaml.cs` y parciales `MainWindow.*.cs`: biblioteca, conexiones, sincronización, ofertas, detalles y ajustes de escritorio. |
| Estado de presentación | `ViewModels/MainViewModel*.cs`: comandos, selección, búsqueda, filtros, orden, estado de conexiones y notificaciones. Los parciales separan responsabilidades grandes. |
| Persistencia | `Infrastructure/LibraryStore*.cs`: acceso SQLite por áreas; `DatabaseMigrations.cs` crea y migra el esquema de biblioteca. |
| Modelo | `Models/`: juegos, copias, sesiones, cuentas, logros, ofertas, sincronización y contratos de presentación. |
| Proveedores | `Services/Steam*`, `Services/Epic/`, `Services/AccountLibraries/` y `Services/Authentication/`: acceso a tienda, importación, validación de sesión y detección local. |
| Sincronización | `Services/SyncCoordinator.cs`, `Services/Achievements/AchievementSyncService.cs` y servicios de conectividad: trabajos, cancelación, reintentos, estados y política offline. |
| Modo mando | `ControllerWindow.cs` y sus parciales: shell, navegación, foco, detalles, tienda de ofertas y navegador. Comparte `MainViewModel`, `LibraryStore` y servicios de la aplicación. |
| Entrada de mando | `Services/ControllerInputService.cs`: SDL3, sondeo, acciones semánticas y muestras analógicas. |
| Presentación reutilizable | `Presentation/ControllerIcons.cs`, `Presentation/Converters.cs` y estilos de `App.xaml`. |
| Pruebas automatizadas | `tests/LauncherLess.Checks/`: ejecutable de comprobaciones con fixtures, bases temporales, HTTP simulado y renders WPF. |
| Empaquetado | `build-installer.ps1` lee la versión del `.csproj`, publica win-x64 autocontenido y ejecuta Inno Setup; `packaging/LauncherLess.iss` define el instalador. |

### Reglas de propiedad de cada capa

- Las vistas construyen y presentan controles; no deben contener lógica de protocolo de tienda ni acceso SQL improvisado.
- `MainViewModel` conecta comandos con servicios. Evita cargar datos de red desde eventos de foco o renderizado.
- `LibraryStore` es la autoridad local para juegos, copias, cuentas, preferencias, logros y sincronización persistida.
- Los servicios de Steam, Epic, GOG y otras fuentes validan sus propios identificadores y respuestas. Conserva sus límites y no uses datos de un proveedor como si fueran datos de otro.
- Los procesos asíncronos de UI deben comprobar cancelación e identidad del elemento seleccionado antes de aplicar una respuesta tardía.
- Usa el esquema y los modelos actuales como fuente de verdad. No cambies `PRAGMA user_version` ni añadas una migración sin una necesidad real y pruebas de migración/compatibilidad.

## 4. Datos locales y modelo de biblioteca

La base principal es `%LocalAppData%\LauncherLess\library.db`. En el estado inspeccionado, `DatabaseMigrations.CurrentVersion` es **10**. La caché de ofertas tiene su propia versión, `OffersCacheStore.CurrentSchemaVersion`, actualmente 3; no confundas ese número con el esquema de biblioteca.

Conceptualmente, el modelo central distingue:

- **Juego (`Games`):** identidad canónica que se presenta al usuario, con título, metadatos, imágenes, favorito, oculto y organización.
- **Copia (`GameCopies`):** origen ejecutable o de tienda del juego. Guarda identidad externa, proveedor, instalación, cuenta/propiedad, metadatos y gestor cuando aplica. Un juego puede tener varias copias.
- **Sesión (`PlaySessions`):** actividad local detectada al iniciar juegos desde LauncherLess. No es el historial remoto completo de una tienda.
- **Logros:** definiciones, estado del jugador, cuenta y premios se asocian al origen/copia correspondiente. Steam y Epic no se mezclan para fabricar un total.
- **Preferencias:** opciones de usuario, incluida la copia elegida para logros del modo mando (`controller.achievements.copy.{gameId}`).
- **Proveedores y sincronización:** cuentas, sesiones protegidas, propiedad observada y resultados de trabajos mantienen su origen y fecha.
- **Ofertas:** usan una caché separada. Un enlace manual de oferta a un juego no debe cambiar la identidad del juego ni fusionar copias.

Los datos de tienda y los de sesión local miden cosas diferentes. Una cifra no disponible no debe representarse como cero recién confirmado. Las credenciales se protegen con DPAPI en los lugares descritos por sus servicios. Los backups no deben incorporar secretos ni perfiles WebView2.

Rutas que ayudan a investigar estado local:

- Biblioteca, copias de seguridad y logs: `%LocalAppData%\LauncherLess`.
- Navegador del modo mando: perfil persistente bajo `%LocalAppData%\LauncherLess\WebProfiles\ControllerBrowser`.
- Autenticación WebView2 de tiendas: perfiles separados administrados por `StoreWebViewHost`; no reutilizar el perfil del navegador del modo mando.

## 5. Funciones entregadas en modo mando

### Shell, navegación y foco

El shell se encuentra principalmente en `ControllerWindow.cs`. La función `Go(...)` cambia la sección, `Render()` reconstruye la superficie habitual y `Input(...)` despacha acciones del mando. Los parciales actuales son:

- `ControllerWindow.Console.cs`: Inicio, biblioteca, portada enfocada, arte de fondo, resumen y foco.
- `ControllerWindow.GameDetails.cs`: ficha de juego, selector de copia, acción primaria, favorito, menú contextual y logros por juego.
- `ControllerWindow.Store.cs`: catálogo de ofertas, filtros y detalle.
- `ControllerWindow.Browser.cs`: pestañas, WebView2, barra, cursor, teclado virtual y estado del navegador.

El foco visual es compartido entre teclado y mando. Al cambiar una vista, conserva la semántica de retorno: desde logros se vuelve al origen correcto; al salir de ficha se recupera la portada y la página; al volver del editor se recarga el juego por ID. No uses índices de lista como identidad persistente: filtros, ocultación y sincronización pueden reordenar juegos.

### Ficha del juego

La ficha es una vista dentro de la ventana existente, no una ventana adicional. Usa fondo del juego con capa oscura; la información y descripción van a la izquierda y las acciones a la derecha. Tiene selector de copias, una acción principal, menú `⋯`, favorito y resumen de logros. Las descripciones largas se abren en un panel desplazable.

La selección de copia para iniciar el juego es independiente de la copia usada para consultar logros. El movimiento del foco entre juegos no debe cambiar la selección de escritorio ni iniciar consultas remotas. Al entrar se prioriza una copia instalada; cuando no la hay, Steam, luego Epic y después el primer origen restante.

### Resumen y página de logros

`AchievementCopyView` y `LibraryStore.GetAchievementViewAsync(copyId)` permiten cargar datos guardados localmente. El resumen del juego enfocado debe proceder de una única copia seleccionada. Se elige la preferencia guardada mientras siga siendo válida; si no, Steam precede a Epic. Nunca se suman proveedores.

- El conteo desbloqueado se basa en estados explícitos `Unlocked`; los estados `Unknown` no se convierten en pendientes.
- Un porcentaje definitivo requiere catálogo completo, total mayor que cero y estados de jugador conocidos. Los datos parciales se muestran como parciales, nunca como un falso 0 % o 100 %.
- Steam muestra cantidad, porcentaje y barra cuando se pueden calcular.
- Epic puede mostrar categorías/premios oficiales solo si el proveedor los guardó y verificó. El 100 % de LauncherLess no es un trofeo oficial de platino.
- El resumen abre la pantalla existente de logros con filtros de todos/conseguidos/pendientes, búsqueda, orden y sincronización disponible según el origen.
- La carga de resumen es local y cancelable. Mover el foco no debe disparar sincronización de red. Al volver de sincronización, cambio de cuenta o copia, invalida y recarga el resumen pertinente.

Estados importantes que la interfaz debe distinguir: cargando, sin sincronizar, sin logros, progreso desconocido, progreso parcial o guardado/caché, desconectado y error recuperable.

### Instalación

`Services/GameInstallService.cs` ofrece `GetCapabilityAsync` y `RequestInstallAsync` con entorno y ejecutor sustituibles en fixtures. Revalida antes de abrir protocolos. La solicitud de instalación no lanza un juego, crea una sesión ni marca una copia como instalada.

- Steam: `steam://install/<appid>` si el AppID numérico y el protocolo registrado son válidos y la propiedad permite instalar.
- Epic: `com.epicgames.launcher://apps/<namespace>:<catalog-item>:<artifact>?action=installer`, con identidad codificada, protocolo disponible y propiedad confirmada.
- Si falta información de Epic, otro gestor administra la copia o la propiedad no está confirmada, se ofrece la acción alternativa del cliente/tienda. Los juegos no adquiridos conservan «Abrir tienda».
- La descarga, ubicación, confirmación y progreso pertenecen al cliente oficial. LauncherLess reconcilia la instalación mediante los escáneres existentes. No mostrar «Descargando» ni «Instalado» sin confirmación.
- Legendary y una descarga gestionada directamente por LauncherLess son una fase futura, no una dependencia actual.

## 6. Navegador del modo mando

El navegador es la sección superior «Navegador» con icono de mundo. Se implementa en `ControllerWindow.Browser.cs` usando `WebView2CompositionControl`: el control de composición permite superponer el teclado WPF sobre la página. El runtime de Microsoft Edge WebView2 debe estar instalado.

Comportamiento y datos:

- Hasta ocho pestañas; al reabrir, intenta restaurar URL activa y pestañas guardadas. El estado ligero se guarda protegido con DPAPI en `session.bin`; el perfil WebView2 persistente mantiene cookies en su carpeta dedicada.
- La inicialización es asíncrona y única durante el arranque; cada pestaña mantiene título, URL, estado de carga y control WebView2. Hay una vista de error recuperable y reintento si falla el runtime.
- Barra de navegación con atrás, adelante, recargar, nueva pestaña y dirección/búsqueda. Las entradas que no son URI se buscan en Google. Los popups se convierten en pestañas internas.
- La navegación admite HTTP/HTTPS y valida URI, puerto, credenciales incrustadas y longitud antes de navegar. Revisa `ControllerWindow.Browser.cs` antes de cambiar la política.
- La página comunica si un campo editable tiene el foco para abrir el teclado en pantalla. El teclado contiene caracteres españoles, incluida Ñ, y símbolos útiles para URL/búsqueda; usa eventos Unicode/teclas Win32 para enviar la entrada.
- Stick izquierdo mueve el cursor global dentro del área web; stick derecho desplaza; A hace clic; LT/RT cambian pestaña; B vuelve; X alterna controles/página; Y activa búsqueda o alterna shift según el contexto.
- WebView2 deshabilita DevTools y menús de contexto en esta superficie; las solicitudes de permisos se rechazan y las descargas se cancelan. Mantén estas decisiones al extender navegación.
- El cambio a otra sección desactiva el control para que el mando no siga moviendo cursor o scroll fuera del navegador. La entrada analógica comparte la protección de soltar y volver a pulsar que las acciones de botones.

La autenticación de las tiendas es una superficie distinta, con `StoreWebViewHost` y perfiles aislados. No fusiones perfiles, credenciales, cookies o políticas de navegación sin modificar también las reglas documentadas en `docs/STORE_BROWSER_AUTHENTICATION_PLAN.md`.

## 7. Tiendas, acceso web y límites confirmados

La aplicación tiene clientes y sincronización específicos por proveedor. Conserva las diferencias; una sesión válida no implica que todas las capacidades estén disponibles.

- **Steam:** importación de biblioteca y horas mediante inicio desde la página oficial, token web y cookies de Steam Community cifrados con DPAPI y capacidades separadas. Tras comprobar que Steam Community autentica el mismo SteamID, la sesión permite sincronizar logros desde la página de estadísticas del juego; la clave API avanzada sigue disponible como alternativa documentada. El formato SSR de Steam Community no es una API pública estable: si faltan la identidad, el catálogo o el progreso completo, no se debe fabricar un 0 % ni borrar los datos almacenados.
- **Epic:** captura automática de autorización del flujo oficial más alternativa manual. Se conserva `EpicAuthenticationService`, renovación de sesión, validación de identidad, importación paginada y protección de sesión. Instalación delegada mediante protocolo solo con identidad completa.
- **GOG:** importación iniciada por el usuario con su perfil WebView2/cookies. No moverla a un protocolo no verificado.
- **Rockstar:** el soporte descrito es descubrimiento local; la cobertura de importación de biblioteca y logros es distinta.
- **EA:** está aplazado. No afirmar soporte completo.

`docs/STORE_BROWSER_AUTHENTICATION_PLAN.md` contiene la matriz de implementación y pruebas reales pendientes. Sus secciones de estado incluyen resultados de la versión 0.10.6; léelas como historial, y compara la implementación actual antes de decidir qué falta en 0.10.7.

## 8. Ofertas y sincronización

La sección de tienda del modo mando utiliza `ControllerStoreCatalogService` y el modelo de ofertas existente. Mantén filtros, paginación/tamaño adaptativo, compatibilidad verificada y enlaces manuales. El filtro compatible debe basarse en evidencia verificada o vínculo manual; no infieras compatibilidad por título. Fanatical está excluido según el comportamiento actual.

La sincronización de bibliotecas y logros usa coordinadores/servicios ya existentes. Respeta:

- cancelación, exclusión de trabajos simultáneos cuando el proveedor lo exige y comprobación de respuestas tardías;
- conservación de datos válidos ante error temporal, perfil privado o respuesta parcial;
- diferencia entre caché, desconocido y cero confirmado;
- cuenta y copia de origen para cada fila/progreso;
- ninguna ventana de login se abre desde un trabajo automático.

## 9. Documentación existente: qué leer y cómo interpretarla

| Documento | Para qué sirve | Precaución |
|---|---|---|
| `README.md` | Requisitos, ejecución, estado del producto y principales flujos. | Es el resumen operativo más reciente; aun así, confirma detalles en código. |
| `docs/CONTROLLER_INTERFACE.md` | Comportamiento entregado del modo mando, ficha, logros, instalación y tienda. | Especificación funcional de referencia para esa UI. |
| `docs/STORE_BROWSER_AUTHENTICATION_PLAN.md` | Flujos web, seguridad, capacidades Steam/Epic/GOG y matriz de verificación. | Mezcla plan con estado de una versión anterior; verificar al implementar. |
| `docs/CONTROLLER_MODE_PLAN.md` | Antecedentes del modo mando y pruebas tempranas. | Algunas cifras de comprobaciones son históricas. |
| `docs/CONTROLLER_STORE_IMPLEMENTATION_PLAN.md` | Diseño detallado de la tienda de ofertas del modo mando. | Sus resultados de test/versionado pueden ser anteriores a HEAD. |
| `docs/ACHIEVEMENTS_IMPLEMENTATION_PLAN.md`, `ACHIEVEMENTS_DELIVERY.md`, `ACHIEVEMENTS_VALIDATION_*.md` | Modelo, decisiones y evidencia de logros. | Los informes fechados representan muestras y fechas concretas, no garantías actuales del proveedor. |
| `docs/EPIC_DELIVERY.md`, `EPIC_LIBRARY_RESEARCH.md`, `docs/GOG_ROCKSTAR.md` | Límites y evidencia de conectores. | Mantener explícito lo no verificado en vivo. |
| `docs/METADATA_AND_OFFLINE_SYNC.md`, `LOCAL_SESSION_TRACKING.md`, `LIBRARY_MANAGEMENT_DELIVERY.md` | Metadatos, actividad local, offline, organización y backups. | Usar para restricciones de su área. |
| `DESIGN.md` | Tokens y convenciones visuales. | Mantén consistencia con recursos WPF compartidos. |
| `ARCHITECTURE.md` | Contexto conceptual del modelo y conectores. | **Su encabezado indica 0.8.0-dev.1 y su descripción de esquema dice v3; están obsoletos. El esquema actual es v10.** No copies esos valores. |

Cuando se cambie una función entregada, actualiza la documentación funcional correspondiente, no solo un plan antiguo. Evita incluir secretos, identificadores privados o nombres de cuentas en evidencias.

## 10. Compilación, pruebas y empaquetado

El repositorio incluye un SDK local en `.tools/dotnet/dotnet.exe`; `build-installer.ps1` lo prefiere a un `dotnet` global. Comandos de desarrollo desde la raíz:

```powershell
& .\.tools\dotnet\dotnet.exe build LauncherLess.slnx --configuration Release
& .\.tools\dotnet\dotnet.exe run --project tests/LauncherLess.Checks --configuration Release
& .\.tools\dotnet\dotnet.exe run --project tests/LauncherLess.Checks --configuration Release -- --controller
```

En la última validación de la versión 0.10.7 indicada en el registro de trabajo: el build Release finalizó con 0 advertencias y 0 errores, las comprobaciones deterministas generales pasaron 384 casos y `--controller` pasó 62. Si el árbol cambió, vuelve a ejecutar las comprobaciones que correspondan; no presentes estos resultados pasados como validación de una edición nueva.

`tests/LauncherLess.Checks/Program.cs` define modos adicionales. Antes de usar uno, lee su rama y los métodos invocados. Algunos modos son diagnósticos o de integración real, por ejemplo:

- Potencialmente conectan a proveedor/cuenta: `--offers-live`, `--achievement-live`, `--steam-access`, `--steam-achievements-live`, `--epic-live`.
- Pueden importar o alterar biblioteca local real: `--import-achievements`, `--epic-sync-copy` y otros comandos de mantenimiento descritos en el código/informes.
- `--controller-library` inspecciona la biblioteca existente; aunque está descrito como lectura, no lo uses para publicar información privada.
- Preferir `--controller`, suite general, `--store-auth` o `--resilience` para fixtures deterministas, según el cambio.

Las capturas WPF de fixture se guardan bajo `artifacts/controller-ui/` y el directorio está ignorado por Git. Las pruebas de composición/layout no son una validación de navegación WebView2 en una página real ni sustituyen la prueba física de un gamepad.

Para crear el instalador cuando la solicitud lo requiera, ejecuta `./build-installer.ps1` en PowerShell. El script obtiene `Version` del proyecto, publica una aplicación autocontenida `win-x64` y llama a Inno Setup 6. El artefacto esperado para el código actual es `artifacts/installer/LauncherLess-Setup-0.10.7.exe`. No cambies versión por el mero hecho de compilar.

## 11. Validaciones manuales que todavía conviene distinguir

La existencia de código y fixtures no demuestra la aceptación de un proveedor o hardware real. El siguiente trabajo que afecte a estas áreas debe marcar el resultado como comprobado o pendiente:

1. Probar navegación, login y escritura en páginas reales con el runtime WebView2 instalado, incluido retorno tras cerrar/reabrir la aplicación.
2. Probar el cursor, teclado, triggers y restauración del foco con mando físico. La emulación de controles y la ventana WPF automatizada no cubren diferencias de hardware.
3. Probar la solicitud Steam y Epic con clientes instalados y juegos propios; confirmar que se abre el diálogo del cliente. La ejecución automatizada solo verifica URI/validación y un ejecutor sustituido.
4. Revisar la UI a 1280×720 y 1920×1080 si una edición afecta distribución, texto largo, imágenes ausentes o movimiento reducido.
5. Para autenticación web, volver a validar comportamiento actual del proveedor, privacidad y caducidad. Un resultado de una fecha anterior no garantiza que el endpoint siga igual.

## 12. Primeros pasos recomendados para continuar

Al recibir una nueva petición, el siguiente agente debería hacer lo siguiente:

1. Inspeccionar `AGENTS.md`, `git status`, `git log -5` y la versión real del proyecto.
2. Identificar qué archivos y pruebas cubren la petición; leer esta guía y el documento específico del área.
3. Explicar en una actualización breve qué componente existente va a modificar, y avanzar sin pedir decisiones que puedan deducirse del código o de estas instrucciones.
4. Implementar el flujo completo: estados vacíos, error, cancelación, retorno/foco, persistencia si aplica y casos de proveedor incompletos.
5. Ejecutar solo validaciones deterministas adecuadas; informar con precisión qué comprobó el test y qué queda para comprobación manual.
6. Actualizar README o documentación de área si cambió el comportamiento. Dejar cambios sin commit a menos que el usuario haya pedido commit y se haya obtenido la confirmación exigida por `AGENTS.md`.

## 13. Documentos y archivos de referencia rápida

- Proyecto y versión: `src/LauncherLess.Desktop/LauncherLess.Desktop.csproj`
- Shell del modo mando: `src/LauncherLess.Desktop/ControllerWindow.cs`
- Ficha/logros/instalación: `src/LauncherLess.Desktop/ControllerWindow.GameDetails.cs`, `src/LauncherLess.Desktop/Services/GameInstallService.cs`
- Navegador: `src/LauncherLess.Desktop/ControllerWindow.Browser.cs`
- Entrada del mando: `src/LauncherLess.Desktop/Services/ControllerInputService.cs`
- Logros y modelo: `src/LauncherLess.Desktop/Infrastructure/LibraryStore.Achievements.cs`, `src/LauncherLess.Desktop/Models/Achievements/AchievementModels.cs`, `src/LauncherLess.Desktop/Services/Achievements/AchievementSyncService.cs`
- Migraciones: `src/LauncherLess.Desktop/Infrastructure/DatabaseMigrations.cs`
- Login WebView2: `src/LauncherLess.Desktop/Services/Authentication/` y `docs/STORE_BROWSER_AUTHENTICATION_PLAN.md`
- Comprobaciones: `tests/LauncherLess.Checks/Program.cs` y las clases `*Checks.cs` del mismo proyecto
- Instalador: `build-installer.ps1`, `packaging/LauncherLess.iss`
