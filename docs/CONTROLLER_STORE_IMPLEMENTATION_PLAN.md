# Tienda de ofertas para modo mando: especificación de implementación

Estado: implementación realizada sobre la versión 0.10.3. Base: commit e325085. La prueba con mando físico sigue pendiente. Fecha: 30 de octubre de 2026.

## 1. Resultado obligatorio y decisiones cerradas

Sustituir la lista de descuentos vinculados de Ofertas por una tienda navegable con mando. Mostrar todas las ofertas vigentes del catálogo habilitado, pertenezcan o no a la biblioteca. Añadir filtro opcional de compatibilidad confirmada. La vinculación manual nunca será requisito de entrada.

Referencias: menú lateral y promociones de la captura de PlayStation Store; selección horizontal con fondo contextual y ficha completa de las otras capturas. Usar identidad, tipografía, colores e iconos de LauncherLess. No introducir logotipos PlayStation, carrito, compra interna, suscripciones, vídeos ni descargas que el producto no soporte.

Decisiones:

- Categorías: Destacados, Grandes descuentos, Gratis por tiempo limitado, Todas las ofertas, Seguimiento.
- Selección manual; no rotación automática del destacado en modo mando.
- Región y tiendas habilitadas compartidas con escritorio. Búsqueda, categoría, orden y filtro de mando independientes de los filtros de escritorio y biblioteca.
- Fanatical excluido en todos los caminos, incluso desde cachés anteriores.
- Botón principal de ficha: «Ver oferta en la tienda» o «Reclamar en la tienda» para regalos verificables. Abre navegador solo tras confirmación del usuario mediante el botón.
- Se reutilizan servicios, caché, seguimiento y política de URL. No nuevas credenciales, proveedores, bases de datos ni migraciones.
- La implementación de este documento no autoriza commit, push, publicación ni cambio de versión. Seguir AGENTS.md para los commits.

## 2. Diagnóstico real del código actual

- `ControllerWindow.cs`: `LoadControllerOffersAsync` consulta únicamente un snapshot IsThereAnyDeal de `OffersCacheStore`, requiere juegos compatibles en `_games` y vínculos manuales. `RenderOffers` construye un StackPanel completo sin virtualización; `ShowOfferDetails` muestra un modal.
- `ReloadAsync` carga primero la biblioteca compatible para todas las pantallas y depende de `_games`. La firma de cambios solo contempla ID, precio y juego vinculado para ofertas; omite caducidad, región, seguimiento e imágenes.
- `Search` siempre cambia a Biblioteca; `Filters` edita filtros de biblioteca; Actualizar ejecuta `_vm.RefreshAsync()`, que no es la actualización específica del catálogo de ofertas.
- La ventana contiene un ScrollViewer anónimo que envuelve `_body`. No colocar dentro otra tienda con scroll ilimitado: rompería la medición y virtualización.
- `Input` usa `PredictFocus` para movimiento general y LB/RB para destinos globales. No sirve por sí solo para una matriz paginada.
- `ControllerWindow.Console.cs` ya implementa marco móvil, transiciones y `MotionEnabled`. Reutilizarlo y adaptar el registro de controles de la nueva vista.
- `MainViewModel.Offers.cs`: `_lastOfferFeed`, `OfferListings`, `ApplyOffersFeed`, `RefreshOffersInBackgroundAsync`, `ToggleOfferTrackedAsync` y `SetOfferTrackedState` contienen la integración existente.
- `OfferListing` está definido al final de `MainViewModel.Offers.cs`, no en Models/Offers. `CanWatchPrice` restringe alertas de precio, no equivale a poder guardar seguimiento.
- `OfferEditorialSelector` contiene clasificación y agrupación; su límite actual es seis. En esta tienda tomar como máximo cinco destacados sin modificar el límite global del escritorio.
- `OfferUrlPolicy` ya valida destinos multitienda. El `IsSupportedOfferDestination` del ViewModel solo excluye Fanatical; no es un validador de URL. El método privado de ControllerWindow solo acepta IsThereAnyDeal y debe dejar de usarse para esta tienda.
- `VerifiedControllerCatalog.Resolve` opera sobre GameCopy e identidades exactas, con correcciones manuales prioritarias. No prueba compatibilidad de cualquier edición de un mismo título.

## 3. Distribución de responsabilidades y archivos

Crear:

| Archivo | Responsabilidad |
| --- | --- |
| `Models/ControllerStoreModels.cs` | Enums y records de ofertas y filtros de la tienda |
| `Services/ControllerStoreCatalogService.cs` | Proyección pura del catálogo y filtros |
| `Services/ControllerOfferCompatibilityResolver.cs` | Evidencia de mando por identidad exacta; devuelve Unknown ante identidad ambigua |
| `ControllerWindow.Store.cs` | Composición WPF y sesión de navegación, separadas de la ventana principal |
| `MainViewModel.Offers.cs` | Lectura/actualización de feed, puente de catálogo, seguimiento y revisión de cambios |
| `tests/LauncherLess.Checks/ControllerChecks.cs` | Fixtures locales y comprobaciones puras/WPF del catálogo y la vista |

Modificar solo donde corresponda: `ControllerWindow.cs`, `ControllerWindow.Console.cs`, `MainViewModel.Offers.cs`, `MainWindow.Controller.cs` si hace falta integrar callback, registro de checks en Program y documentación. Usar rutas bajo `src/LauncherLess.Desktop/` salvo tests y docs.

La composición de Ofertas se aloja en el partial de la tienda, fuera de Render de la ventana. No se duplica OffersCatalogService ni se crea otro MainViewModel.

## 4. Contratos de datos nuevos

Los nombres siguientes son el contrato propuesto para el código nuevo, no APIs existentes. Implementarlos o justificar cualquier cambio en la entrega.

```csharp
enum ControllerStoreCategory { Featured, HighestDiscounts, Giveaways, All, Tracked }
enum ControllerStoreRoute { Browse, Detail }
enum ControllerStoreSort { Recommended, DiscountDescending, Title, PriceAscending }
enum ControllerStoreSupportFilter { Any, FullOrPartial, FullOnly }
enum ControllerStoreZone { GlobalNavigation, Categories, Toolbar, Hero, Catalog, DetailActions }

record ControllerStoreQuery(
    ControllerStoreCategory Category, string Search,
    string? StoreId, ControllerStoreSort Sort,
    ControllerStoreSupportFilter Support);

record ControllerStoreFocus(
    ControllerStoreZone Zone, string? SectionId,
    string? OfferKey, int AbsoluteIndex, string? ControlId);
```

Añadir `ControllerStoreItem` con `GameOffer Offer`, `string OfferKey`, `string ProductKey`, `long? OwnedGameId`, `bool IsTracked`, `ControllerSupport Support`, `string? SupportEvidence`, `bool SupportIsUserOverride`. `OfferKey = Offer.StableKey`; no usar el título como clave de tarjeta. Guardar país en el contexto de captura y en la clave de seguimiento existente.

`ProductKey` identifica producto Y edición para deduplicación editorial; no usar `OfferListing.EditorialIdentityKey` como garantía de edición: su clave popular puede agrupar por juego base. Encapsular/reutilizar la identidad de agrupación de OfferEditorialSelector para las secciones editoriales. El catálogo All conserva ofertas por proveedor/tienda y edición, identificadas por OfferKey.

Crear captura inmutable de entrada con revisión monotónica, país, tiendas habilitadas, ofertas completas, claves seguidas, vínculos explícitos con proveedor, fecha por fuente, `IsPartial`, `IsStale`, estado de carga y error. Copiar arrays/diccionarios; no pasar ObservableCollection o ICollectionView mutable al servicio puro.

Snapshot de salida: revisión, consulta, destacados, secciones con ID estable, lista de catálogo ordenada y estado visible. Guardar `nowUtc` como argumento de la selección. Ninguna regla temporal del servicio debe leer DateTime.Now internamente.

Estado de navegación de retorno: consulta, sección, clave enfocada, índice absoluto, página y desplazamiento lógico. No guardar referencias a controles WPF que puedan reciclarse.

## 5. Puente con el catálogo de escritorio

En MainViewModel.Offers añadir una API estrecha para capturar TODOS los datos de `_lastOfferFeed` y seguimiento, independiente de `FilteredOfferListings`, `VisibleOfferListings`, páginas o búsqueda de escritorio. La captura no devuelve `_libraryGames` filtrados; la biblioteca completa se carga una vez desde LibraryStore para resolver propiedad y evidencia.

Añadir evento `ControllerOfferCatalogChanged` con revisión después de aplicar feed/estado, no antes. `OffersFeedUpdated` existente reenvía eventos del servicio y no garantiza que ApplyOffersFeed haya terminado; no usarlo como única notificación de estado aplicado.

Contrato del puente implementado en MainViewModel:

```csharp
public ControllerStoreCatalogInput CaptureControllerOfferCatalog();
public Task EnsureControllerOfferCatalogAsync(CancellationToken ct);
public Task RefreshControllerOfferCatalogAsync(CancellationToken ct);
public Task SetControllerOfferTrackedAsync(GameOffer offer, bool tracked, CancellationToken ct);
public event Action<long>? ControllerOfferCatalogChanged;
```

`Capture` se invoca en Dispatcher y no hace I/O. `Ensure` lee caché solo cuando falta feed del ámbito; `Refresh` fuerza la actualización y aplica su resultado. Ambos propagan errores controlables y aceptan cancelación. La revisión solo se incrementa al publicar estado nuevo. Si otra operación cambia ámbito mientras se espera, no aplicar su resultado al ámbito actual.

La implementación actual expone `ControllerOfferListings`, fechas por fuente, estado parcial/obsoleto y un evento monotónico. `EnsureControllerOfferCatalogAsync` devuelve pronto si ya existe un feed, incluso en fixtures que solo tienen datos en memoria; si no hay feed ni servicio configurado da error recuperable. Los vínculos manuales y preferencias de mando se cargan desde LibraryStore al entrar. La captura aún usa `OfferListing` como adaptador del catálogo de escritorio; si esa vista se vuelve dependiente de filtros, sustituirla por una captura inmutable antes de reutilizarla.

El servicio puro implementa `Create(source, fetchedAtUtc, isPartial, isStale, statusMessage, nowUtc)` y `Query(snapshot, query)`. Devuelve listas inmutables para secciones, catálogo y seguimiento. La ventana vuelve a leer juegos/preferencias al publicar cambios de feed; si el volumen crece, cachear esa evidencia por revisión sin reducir los criterios exactos.

Emitir revisión nueva cuando cambien feed, seguimiento, región, tiendas o evidencia de compatibilidad. La tienda consume la notificación en Dispatcher, captura el estado y proyecta. Deduplicar eventos equivalentes y desuscribirse al cerrar. No reconstruir toda la pantalla por cada PropertyChanged.

Al entrar:

1. Mostrar vista persistente y estado de carga; no exigir `_games.Count > 0`.
2. Si ya hay feed del ámbito actual, proyectarlo inmediatamente.
3. Si falta, exponer un método awaitable que use `_offersService.ReadCachedAsync(CurrentOfferCountry, CurrentOfferStoreIds, ct)` y aplique el resultado. Respetar `_offersService == null` en fixtures o configuraciones incompletas mediante estado recuperable; no NullReferenceException.
4. No iniciar otra sincronización HTTP por entrar o por enfocar tarjetas. Reutilizar el refresco automático existente.
5. Actualizar manualmente con `RefreshOffersInBackgroundAsync(ct, forceRefresh: true)` y ApplyOffersFeed, o mediante un método público awaitable que encapsule ambos. Usar guard de actualización en curso. No llamar a RefreshAsync de biblioteca.

Desviar `ReloadAsync` cuando `_screen == "Ofertas"`: no ejecutar carga de biblioteca compatible ni RenderOffers antiguo. El timer de veinte segundos de biblioteca no reconstruye la tienda. Al salir conservar sesión de navegación; al cerrar liberar eventos, timers y cancelaciones.

## 6. Selección, filtros y orden: algoritmo normativo

Orden de evaluación:

1. Tomar el feed completo del país/tiendas habilitados; no exigir CountryCode igual a país para ofertas globales admitidas por OffersCatalogService.
2. Excluir Fanatical por tienda/activación con la política existente. Excluir estados Ended y Upcoming de esta primera tienda. Fechas ausentes significan vigencia no confirmada; no inventar fin ni cronómetro.
3. Resolver metadatos de propiedad y mando; no alterar la elegibilidad general por no encontrar biblioteca.
4. Aplicar tienda local, texto y filtro de mando. Buscar por título con Trim y comparación cultural sin distinguir mayúsculas, como escritorio; no fuzzy matching para identidad.
5. Categorizar y ordenar. Aplicar desempates por título ordinal sin mayúsculas y OfferKey ordinal. No utilizar orden de llegada de la red.

Definición de categorías:

- Featured: aplicar OfferEditorialSelector a candidatos filtrados y timestamps originales; hasta cinco destacados, luego secciones populares, grandes descuentos y regalos. No repetir producto/edición entre hero y secciones de descuento. No descartar el resto del catálogo porque no entre en estas secciones.
- HighestDiscounts: juegos completos con precio positivo y rebaja real, orden por porcentaje descendente y fama para desempatar; no reutilizar solo HighestDiscounts editorial, pues este excluye los populares y el usuario debe poder encontrarlos aquí.
- Giveaways: reutilizar la condición de regalo temporal de juego completo del selector. Excluir pruebas, acceso temporal, betas, DLC y contenido adicional. Extraer helper compartido si es privado; no copiar una versión divergente.
- All: catálogo vigente completo, con tipos claramente etiquetados. DLC/lotes pueden aparecer aquí si ya los entrega el proveedor; nunca disfrazarlos de juego completo.
- Tracked: ofertas vigentes seguidas; si ninguna está vigente, mostrar «No hay ofertas seguidas vigentes». No prometer que no existen seguimientos guardados.

Search no vacía: sustituir la portada editorial por resultados de la categoría actual y mantener categoría/filtros indicados en cabecera. Al borrar, regresar a su composición normal.

Recommended conserva el ranking compartido para juegos conocidos y coloca los restantes detrás con desempate estable. DiscountDescending ordena descuento nulo al final. Title usa título. PriceAscending se habilita solo si los resultados con precio tienen una única moneda y representación numérica comparable; si aparecen monedas distintas, deshabilitar y volver a Recommended con explicación visible. Comparar OfferMoney correctamente, no etiquetas formateadas ni MinorUnits de escalas distintas. Gratis y precio ausente deben tener posiciones definidas: gratis primero, precio ausente al final.

Mantener pesos actuales 75 % fama / 25 % descuento, mínimo hero 20 % y límite de ocho horas por fuente para hero. No modificar esos valores para que una fixture concreta aparezca. Secciones y catálogo pueden seguir mostrando caché vigente antigua con aviso breve; no llamar a esos precios «actualizados».

## 7. Identidad, propiedad y compatibilidad con mando

Separar tres conceptos: coincidencia de producto, propiedad de una copia y soporte de mando de esa copia. Ninguno se deduce solo del título o de que otro juego de la franquicia sea compatible.

Prioridad para resolver:

1. Vínculo manual con proveedor + ID de oferta, si sigue apuntando a un juego existente. No aplicar el diccionario actual indexado solo por OfferId a otros proveedores: puede colisionar.
2. Identidad exacta de la tienda: Steam App ID; Epic namespace + catalog item + artifact cuando todos estén disponibles; otras tiendas mediante identificadores realmente almacenados.
3. Alias editoriales pueden ayudar a mostrar nombre/ranking; no son evidencia suficiente de soporte de mando ni de edición. No asumir que CanonicalGameId equivale a un ID Steam.

Para una copia exacta usar VerifiedControllerCatalog.Resolve y sus preferencias. Corrección manual conserva prioridad y se rotula como ajuste del usuario. Para vínculos a juego con varias copias y sin identidad suficiente de la oferta, no transferir automáticamente soporte de otra tienda: devolver Unknown para la oferta.

Ofertas de juegos no poseídos pueden mostrar evidencia ya disponible de identidad exacta. Si solo se conoce App ID y no existe metadata verificada guardada, devolver Unknown; no lanzar consultas de soporte por cada tarjeta ni consultar toda la tienda masivamente. El resolver devolverá fuente/identidad para poder ampliar la evidencia en una entrega posterior.

Filtros: Any incluye Unknown y Unsupported; FullOrPartial incluye Full y Partial; FullOnly solo Full. Control independiente de `_partial`, que pertenece a Biblioteca. Texto «Compatibilidad desconocida» en ficha para Unknown; no mostrar un icono positivo. «En tu biblioteca» requiere vinculación fiable y nunca es condición de entrada.

## 8. Seguimiento y enlaces

Exponer `SetControllerOfferTrackedAsync(GameOffer offer, bool tracked, CancellationToken ct)` como método awaitable del puente. Reutilizar LibraryStore.SetOfferTrackedAsync, OfferTrackingKey y propagación de estado; mantener los comandos de escritorio existentes. No ejecutar el comando actual y dar por terminada una operación que internamente es fire-and-forget.

Deshabilitar el botón mientras se guarda; actualizar solo tras éxito o revertir si se usa cambio optimista. Actualizar todas las representaciones de la misma clave y categoría Tracked. Diferenciar seguir de alertas de precio: respetar CanWatchPrice para estas últimas.

Antes de abrir: validar URL absoluta con OfferUrlPolicy.IsTrustedOfferUrl; conservar el callback OpenTrustedOfferFromController y la validación final del host. No ampliar la lista de dominios para resolver errores de datos. Eliminar la dependencia de la whitelist privada IsThereAnyDeal de ControllerWindow en este flujo.

Al volver del navegador, refrescar vigencia y estado sin cambiar ruta/foco. Si una oferta caduca estando abierta, conservar ficha con aviso «Esta oferta ha terminado» y deshabilitar acción de compra; seguimiento puede seguir modificándose. No cambiar el producto abierto silenciosamente.

## 9. Vista WPF y límites de layout

Sustituir el ScrollViewer anónimo central del shell por un Grid host: biblioteca existente en su ScrollViewer y ControllerStoreView como vistas hermanas; solo una visible. Mantener header y footer en DockPanel. La tienda debe recibir altura finita. No colocar VirtualizingStackPanel dentro de ScrollViewer exterior que la mida con infinito.

Estructura StoreView: Grid con dos columnas (menú/cuerpo) y cabecera local; cuerpo Browse o Detail. Usar DynamicResource de DESIGN.md. Fondo propio de tienda al entrar; limpiar imagen heredada de Inicio. Ficha y hero pueden usar artwork con degradado; textos y estados siempre legibles sobre imágenes claras y oscuras.

Medidas iniciales, en DIP y calculadas con ActualWidth/ActualHeight del host, no con resolución física:

- Margen interior 24; separación lateral 24; menú 220 si ancho >=1400, 184 entre 1000 y 1399. En ancho menor a 1000 usar selector de categorías horizontal de 48 de alto y una sola columna de contenido.
- Grid de catálogo: columnas = Clamp(Floor((anchoContenido + 16) / (200 + 16)), 2, 6). Ancho de tarjeta = (anchoContenido - 16*(columnas-1))/columnas; mismas medidas en toda la página.
- Portada de catálogo 3:4 con Stretch=Uniform; área de título fija para dos líneas y espacio fijo de precio/tienda. No dejar que un título cambie la altura de una tarjeta.
- Hero altura Clamp(0.44*altoContenido, 220, 400); si altoContenido <520 usar hero compacto de 200, sin descripción. Imagen horizontal UniformToFill; si solo hay vertical, composición con portada Uniform y fondo de color, sin estirarla.
- Fuente título ficha 32–40, texto principal 20–24, secundarios mínimo 16. Controles de al menos 44 DIP. No escalar toda la tienda con Viewbox.
- Redimensionado con debounce 100 ms; recalcular columnas conservando OfferKey seleccionado, luego página nueva = índice/elementosPorPágina. No reconstruir ficha ni perder modal al cambiar tamaño.

Catálogo: paginación explícita de dos filas; elementosPorPágina = columnas*2. Construir solo la página visible y precargar imágenes de la siguiente, no miles de botones. Esto es la estrategia de virtualización de la primera entrega; no implementar además un WrapPanel de todos los resultados.

Portada: hero y secciones horizontales de una fila, cada una con ventana de columnas elementos. Scroll vertical propio del área de secciones cuando falte alto; el menú y footer permanecen fijos. Solo desplazar lo necesario para ver completo el objetivo enfocado. No permitir que BringIntoView del marco animado produzca scroll.

## 10. Tabla de navegación y acciones

La vista expone `bool TryHandle(ControllerAction action)`: devuelve true si consumió entrada. Invocarla en ControllerWindow.Input después de normalizar `_swap`, antes del Context de biblioteca y del PredictFocus genérico. Mantener captura de modales y QuickMenu; no ejecutar dos acciones por pulsación.

| Situación | Acción | Resultado |
| --- | --- | --- |
| Menú lateral | Arriba/abajo | Mover foco; no cambiar categoría hasta Confirm |
| Menú lateral | Confirm | Activar categoría, conservar foco del menú |
| Menú lateral | Derecha | Última tarjeta válida de esa categoría o primera |
| Catálogo | Izquierda/derecha | Índice adyacente en la fila; izquierda desde primera columna vuelve a menú |
| Catálogo | Arriba/abajo | Misma columna; limitar al último elemento existente en fila incompleta |
| Catálogo paginado | Cruzar borde derecho de última columna o abajo de última fila | Página siguiente si existe; conservar fila o columna respectivamente |
| Catálogo paginado | Arriba desde primera fila | Toolbar; paginación anterior mediante botón Anterior de toolbar |
| Catálogo/hero | Confirm | Abrir ficha de la oferta enfocada y guardar bookmark |
| Catálogo/hero | Context | Seguir/dejar de seguir esa oferta; no abrir menú del último juego de Biblioteca |
| Ficha | Back | Volver al bookmark, misma oferta si sigue existiendo |
| Browse | Back | Si foco está en contenido, volver al menú; desde menú, volver a Inicio |
| Cualquier vista tienda sin modal | Search | Abrir teclado existente con consulta de tienda |
| Toolbar | Filtros | Panel modal de tienda, no filtros de biblioteca |
| Cualquier destino sin modal | LB/RB | Conservar destinos globales actuales; no usarlos además para categorías |

Cada destino de toolbar y acción de ficha necesita ControlId estable. Navegación mediante coordenadas lógicas, no orden accidental del árbol visual. No circular entre extremos sin indicación. Última página nunca deja foco en celda vacía.

Search y Filters deben despachar por pantalla activa. Reutilizar Keyboard existente con callback de la tienda y restaurar foco al cerrar; Confirm en el teclado no activa oferta. Panel de filtros: tienda, mando (Todos/Completo o parcial/Solo completo), orden y Limpiar filtros locales; región informativa con acceso a ajustes si se necesita cambiarla.

Glyphs/hints derivan de `_labels`, `_input.PlayStation` y `_swap`; usar vector o texto legible, nunca caracteres de una fuente no garantizada. Enter/Escape y teclado físico equivalentes. AutomationProperties.Name incluye título, tienda, precio y descuento; elementos decorativos no focusables. Añadir Tab/Shift+Tab lógico y mantener visible el foco.

## 11. Movimiento, imágenes y asincronía

- Marco: reutilizar duración 170 ms y registrar los botones de la nueva vista, incluyendo los que no se construyan con ControllerWindow.Button. Un único marco visual, sin doble borde contradictorio.
- Preview: debounce 120 ms al cambiar foco; crossfade de dos capas 180–230 ms. Solo aplicar la imagen si OfferKey y generación siguen vigentes. No hacer fade-out a negro por cada pulso de stick.
- Reducir movimiento: cancelar animaciones activas, establecer valores finales y cambiar preview sin transición. Respetar MotionEnabled; no cambiar texto, foco ni layout por animación.
- Imágenes: FileImageConverter/caché existente. Carga no bloqueante; placeholder inmediato; no llamadas de red desde getters. Si la ruta existente bloquea el hilo UI, añadir wrapper asíncrono que reutilice la caché, no otra caché paralela.
- Al salir/cerrar: cancelar preview y selección pendientes; liberar suscripciones. No usar `_unwire` de Render para eventos de la sesión permanente de tienda; mantener sus disposables separados.
- Todo resultado async lleva generación/ámbito. Si usuario cambia de región, tienda, pantalla o cierra ventana, descartar resultados anteriores aunque terminen después. Tratar OperationCanceledException como cancelación normal.

## 12. Actualización, foco y estados

Aplicar snapshots como un conjunto coherente en Dispatcher. Durante navegación activa, preservar el orden visible: si cambian solo precio/seguimiento, actualizar tarjetas por clave; si cambia la composición, marcar pendiente y aplicarla al pasar 800 ms sin entrada direccional o al volver de ficha. Caducidad e invalidación de URL deshabilitan acciones inmediatamente aunque la reorganización espere.

Al reconciliar foco: misma OfferKey; si no existe, mismo ProductKey/edición; si no existe, índice anterior limitado al nuevo rango; si lista vacía, acción de recuperación. No usar título para restaurar foco. Para Tracked, al quitar una oferta de seguimiento enfocar la siguiente en el mismo índice o la anterior si era la última.

Comprobar vencimientos cada minuto mientras tienda visible; detener timer al salir. Reutilizar refresco de red de cuatro horas, continuación de catálogos parciales y actualización manual existentes. No crear otro timer de peticiones.

Estados obligatorios: InitialLoading, Ready, RefreshingWithContent, EmptyCatalog, EmptyFilter, Partial, Stale, FailedWithoutContent. Partial/Stale son avisos combinables con contenido; no sustituirlo por pantalla de error. No usar `Count == 0` como sinónimo de carga pendiente. Sin contenido: Actualizar y Ajustes; filtros vacíos: Limpiar filtros y Volver. Mensaje breve en tienda, diagnósticos largos en Ajustes.

## 13. Pruebas y aceptación reproducible

Crear fixtures locales sin HTTP real con Steam, Epic, GOG, Humble, GMG e IsThereAnyDeal; incluir Fanatical antiguo para demostrar exclusión. Inyectar reloj y datos. Añadir checks puros al runner existente, más fixture WPF para comportamiento; no probar solo valores que copien constantes de implementación.

Casos mínimos:

1. Biblioteca vacía y sin vínculos: ofertas multitienda visibles; no estado vacío falso.
2. Búsqueda/filtros/página de escritorio restrictivos: tienda recibe catálogo completo.
3. País/tiendas cambian y llega respuesta antigua: no contamina nuevo ámbito.
4. Steam identidad exacta Full, Partial, Unsupported, Unknown y override; alias, secuela y edición similar no heredan soporte.
5. Unknown visible en All; desaparece con FullOrPartial; Partial desaparece con FullOnly.
6. Fanatical excluido aunque venga de ITAD; fuente fallida conserva contenido válido; caché >8h fuera de hero.
7. Mínimo hero: 19 % excluido, 20 % admitido si cumple resto; popularidad conserva pesos; máximo cinco para mando.
8. Regalos futuros, terminados, pruebas y DLC no entran en Giveaways; All etiqueta contenido adicional.
9. Ediciones separadas, deduplicación editorial correcta; monedas distintas no ordenadas numéricamente como si fueran iguales.
10. Seguimiento exitoso cambia ambas vistas; fallo de persistencia no muestra éxito; doble pulsación no duplica guardado.
11. Ficha y navegación sin vínculos, URL válida de cada tienda, URL insegura rechazada, caducidad en ficha deshabilita abrir.
12. Abrir/volver restaura foco, consulta, categoría y página. Eliminar selección durante actualización elige vecino correcto.
13. Última fila incompleta, primera/última página, cambio de columnas y cambio rápido de foco no dejan celda vacía ni artwork incorrecto.
14. Search/Filters/Actualizar/Context en tienda ejecutan operaciones de tienda; LB/RB globales siguen funcionando.
15. Imágenes ausentes, títulos largos, descripción HTML y sin precio no rompen medidas ni ejecutan contenido HTML.
16. Reducir movimiento detiene marco/preview; cerrar durante carga no produce acceso a ventana cerrada ni eventos retenidos.

Prueba visual en 1280x720, 1920x1080, 3440x1440 y escala Windows 150 %, en ambos temas. Revisar foco en borde, primera y última filas, ficha, filtros y estado vacío. Guardar imágenes en artifacts/controller-ui/; no añadirlas al control de versiones salvo política explícita. Una inspección conjunta, correcciones y una confirmación final; evitar bucle de retoques sin criterio.

Comandos comprobados en Program.cs; ejecutar desde la raíz del repositorio:

```powershell
.tools/dotnet/dotnet.exe run --project tests/LauncherLess.Checks -- --controller
.tools/dotnet/dotnet.exe run --project tests/LauncherLess.Checks -- --offers
.tools/dotnet/dotnet.exe run --project tests/LauncherLess.Checks -- --controller-store
.tools/dotnet/dotnet.exe build src/LauncherLess.Desktop/LauncherLess.Desktop.csproj -c Release
```

El tercer argumento es nuevo: registrarlo en Program.cs durante la implementación, antes de ejecutarlo. No ejecutar `--offers-live` para esta validación. Prueba con mando físico se reporta separadamente; no afirmar que pasó si solo se inyectaron acciones.

## 14. Resultado de implementación y seguimiento

- Implementados: catálogo completo desde el feed aplicado, categorías, búsqueda, filtros, ordenar, seguimiento, detalle, validación de enlaces, control de ofertas obsoletas/caducadas, compatibilidad explícita, host finito independiente, cambios de layout por ancho y artwork alternativo sin imagen.
- Integración: no consulta la caché específica dentro de la ventana ni depende de ofertas vinculadas; usa los métodos de feed de MainViewModel y LibraryStore.
- Validación actual: build Release limpio; `--controller` pasa 38 comprobaciones y guarda capturas en `artifacts/controller-ui/store-1280.png` y `store-1920.png`; `--offers` pasa 108 comprobaciones.
- Fuera de validación: mando físico. Las acciones se verificaron mediante navegación teclado/UI del fixture WPF, no con hardware.
- Siguiente mejora posible: extracción de `ControllerStoreViewModel` si la tienda recibe más estados o filtros. No es requisito para la implementación actual.

## 15. Secuencia de trabajo para el implementador

1. Leer AGENTS.md, PRODUCT.md, DESIGN.md, este documento y archivos del diagnóstico. Verificar git status; respetar cambios ajenos. Leer craft-floor de Impeccable antes de editar UI.
2. Implementar records, reloj/inputs de selección y pruebas puras. Resolver identidad/edición y soporte antes de diseñar etiquetas.
3. Crear puente de catálogo y seguimiento awaitable. Verificar catálogo completo sin biblioteca y sin modificar filtros de escritorio.
4. Implementar ControllerStoreViewModel, revisión/generaciones, estado de consulta y navegación. Probar reconciliación sin WPF.
5. Integrar host finito y StoreView. Retirar `_linkedOffers`, LoadControllerOffersAsync, RenderOffers y ShowOfferDetails del camino activo cuando la nueva vista funcione. Eliminar métodos muertos sin afectar detalles de juegos/logros.
6. Conectar Input/Back/Search/Filters/Actualizar, hints y registro de foco; luego artwork y movimiento. No dejar controles visibles que no puedan usarse con mando.
7. Integrar actualización, expiración, errores, seguimiento y restauración al volver del navegador. Comprobar salida y reapertura sin duplicar eventos.
8. Ejecutar checks pertinentes y revisión visual, corregir en bloque. Revisar regresiones de Biblioteca, Logros y escritorio. Documentar resultados y límites reales.
9. Entregar resumen de archivos, pruebas, decisiones desviadas y capturas revisadas. Generar instalador solo si forma parte de la petición de implementación; no cambiar número de versión por iniciativa propia.

Finalización: la implementación no se considera completa si solo reproduce el aspecto con ofertas ficticias, sigue dependiendo de vínculos manuales, abre Biblioteca al buscar, pierde el foco al actualizar o crea todos los controles del catálogo a la vez.
