# Investigación de rendimiento del modo consola

Fecha: 2 de noviembre de 2026 (Europe/Madrid).

## Alcance y evidencia

Revisión de las nueve secciones, fichas, menús, accesibilidad, imágenes, entrada SDL, foco, animación y actualizaciones asíncronas. Se estudió el código actual del workspace, que incluye las correcciones pendientes de cabecera y etiqueta de juegos recientes posteriores a `ddc1b2d`.

Se preparó un banco de medición desechable en `artifacts/console-perf/`, ignorado por Git. Usa Release, WPF real, una base independiente con 514 juegos sintéticos locales y recursos visuales de la aplicación. No modifica la biblioteca del usuario. El equipo expone 16 procesadores lógicos y WPF informa RenderingTier 2.

Resultados reproducibles con:

```powershell
.\.tools\dotnet\dotnet.exe run --project artifacts\console-perf\Perf.csproj --configuration Release
```

Los resultados completos están en `artifacts/console-perf/results.txt`. El banco permanece local y no forma parte del producto. No se midieron mando físico, Bluetooth, latencia de pantalla, FPS reales, composición GPU, red de proveedores ni carátulas reales. Los tiempos de Render siguientes incluyen solo su tramo síncrono; no incluyen completar cargas asíncronas ni el layout/pintado posterior. No equivalen al tiempo total que percibe el jugador.

## Hallazgo crítico: bucle del marco de foco

`ControllerWindow.Console.cs`, `InitializeConsolePresentation`, suscribe `UpdateConsoleFocus` a cada `LayoutUpdated` de la raíz. En ese actualizador, la asignación de `Clip` crea una nueva `RectangleGeometry` cuando el marco necesita recorte. Esa asignación sucede ANTES de comprobar si la posición y el tamaño del marco siguen iguales. Las animaciones de Left/Top/Width/Height añaden más actividad de layout durante transiciones.

Experimento controlado: Ajustes, fondo detenido, misma ventana y misma fila enfocada. Para el segundo caso se puso `_focusTarget = null` únicamente en el banco, conservando el foco real de teclado en la fila. Cada intervalo observado dura aproximadamente dos segundos.

| Condición | Notificaciones LayoutUpdated | CPU como porcentaje de UN núcleo | Sonda de dispatcher a 32 ms: media / p95 |
|---|---:|---:|---:|
| Fila enfocada, seguimiento visual activo | 756.585 | 98,4 % | 50,16 / 54,80 ms |
| Misma fila, seguimiento visual desactivado | 0 | 0,0 % | 41,52 / 50,29 ms |
| Foco en la cabecera | 0 | 0,0 % | 41,42 / 50,28 ms |

Otra ejecución independiente registró 788.103 notificaciones y 97,6 % de un núcleo con la fila enfocada. El valor 0,0 % corresponde al redondeo y resolución temporal del contador en una ventana corta; no afirma coste matemáticamente nulo.

Esto confirma un bucle de invalidación asociado al actualizador del foco en contenido desplazable. La creación/asignación del recorte antes de la guarda es el desencadenante identificado en el código; una corrección debe validar que se elimina el bucle conservando el recorte al hacer scroll. El mecanismo de recorte añadido en los cambios recientes necesita corregirse: ocultar el marco al salir del viewport solucionó el artefacto visual, pero introdujo trabajo repetido en esta ruta.

Consecuencia: la aplicación puede gastar prácticamente un núcleo incluso quieta. El mismo dispatcher atiende el mando y las animaciones; ambos quedan afectados. Este es el primer problema que debe resolverse.

## Entrada y respuesta del mando

`Services/ControllerInputService.cs` usa un DispatcherTimer de 32 ms. SDL_PumpEvents, SDL_UpdateGamepads, lectura de botones, Process y los suscriptores Action/Sampled se ejecutan en el hilo WPF. Action invoca directamente el manejador de navegación: el temporizador no puede procesar la siguiente muestra hasta terminar el trabajo síncrono y el trabajo anterior pendiente del dispatcher.

Los 32 ms son un intervalo solicitado, no una garantía. La sonda equivalente obtuvo medias de 41–50 ms y una ejecución exploratoria bajo carga llegó a 146,81 ms de máximo. Son intervalos de una sonda de software, no latencias físicas del mando. Si una pulsación y su liberación caben entre dos muestras, el polling de estado puede no observarla; falta verificar esa situación con hardware.

La espera de repetición Normal de 380 ms solo afecta a mantener una dirección; la primera pulsación tiene una ruta inmediata dentro de Process. No debe confundirse esta preferencia con el retraso inicial denunciado.

SDL tiene actualmente un contrato explícito de propiedad en el hilo UI. Mover solo ReadSample a Task.Run sería incorrecto: cualquier cambio de hilo debe mantener inicialización, bombeo, lectura y liberación bajo un propietario coherente.

## Fondo animado

`Presentation/ConsoleAmbientBackground.cs` invalida el dibujo mediante otro DispatcherTimer, a 30 Hz. Reconstruye cinco bandas, 1.810 puntos de borde, 15 StreamGeometry por fotograma en ondas, partículas y luces. Las estrellas utilizan 238 partículas; las ondas, 146.

Medición de 300 grabaciones DrawingContext por estilo, a tamaño lógico 1920×1080:

| Estilo | Media CPU de grabación | p95 | Asignaciones administradas por fotograma |
|---|---:|---:|---:|
| Ondas negras | 0,469 ms | 0,587 ms | 181.578 bytes |
| Ondas azules | 0,352 ms | 0,521 ms | 181.507 bytes |
| Estrellas negras | 0,094 ms | 0,153 ms | 48.635 bytes |

Las ondas generan aproximadamente 5,45 MB/s de asignaciones administradas a 30 Hz, sin contar memoria nativa. El cálculo geométrico aislado no explica por sí solo un bloqueo largo en este equipo. El coste de rasterización/transparencias de pantalla completa queda pendiente de traza GPU; no se puede inferir de esos tiempos.

Con foco en la cabecera, las sondas del fondo registraron 42 notificaciones de layout en dos segundos, frente a cientos de miles con la fila y su marco activos. Las ondas consumieron alrededor del 4,7 % de un núcleo en esa observación. Esto refuerza que el fondo también es víctima del bucle de foco. Sus 30 Hz seguirán siendo menos fluidos que una salida a 60 Hz incluso después de arreglar los bloqueos.

## Costes comunes de reconstrucción y accesibilidad

Render destruye el contenido con Children.Clear y crea de nuevo los controles. Después ejecuta ApplyAccessibilityAppearance. Este método reconstruye la paleta completa, sustituye 17 brushes dinámicos y recorre tanto el árbol lógico como el visual de TODA la ventana, incluidos controles de superficies ocultas. El escalado recopila listas y conjuntos, y vuelve a asignar tamaños y pesos aunque las preferencias no hayan cambiado.

| Pantalla sintética | Render síncrono: media | Asignación por Render | Pase adicional de accesibilidad: media / asignación |
|---|---:|---:|---:|
| Inicio | 3,810 ms | 814 KB | 2,335 ms / 626 KB |
| Biblioteca | 4,178 ms | 944 KB | 2,730 ms / 725 KB |
| Ajustes | 2,868 ms | 694 KB | 1,097 ms / 538 KB |
| Descargas vacías | 1,329 ms | 433 KB | 0,786 ms / 402 KB |
| Perfil | 2,780 ms | 561 KB | 1,514 ms / 794 KB |

Render ya incluye su propio pase de accesibilidad; la última columna es una medición separada, no debe sumarse otra vez para estimar el Render normal. Se midieron cinco Render y quince pases independientes por pantalla. El perfil añade contenido asíncronamente, por lo que sus dos operaciones no recorren necesariamente el mismo número de elementos.

La suscripción global a Loaded vuelve a programar accesibilidad al materializar controles. Existe agrupación de solicitudes, pero sigue siendo un recorrido global. Estos costes no prueban una pausa larga aislada; sí muestran asignaciones y trabajo innecesarios que se acumulan con reconstrucciones, imágenes y notificaciones.

## Revisión por pantalla

| Superficie | Problema observado en código | Corrección que debe prepararse |
|---|---|---|
| Inicio | Cada GotKeyboardFocus llama PreviewGame: borra el fondo, busca imagen y reconstruye título, acciones y resumen de logros. ResolveArtwork crea un FileImageConverter nuevo cada vez, perdiendo su caché propia por instancia. Carga local con BitmapCacheOption.OnLoad en el hilo llamante. | Foco inmediato; carga de imagen separada con caché compartida y límite de memoria; cancelar resultados antiguos y no volver a preparar el mismo juego. Conservar zoom y desplazamiento de vecinas. |
| Biblioteca | Está paginada y solo crea las tarjetas visibles, lo cual limita el árbol. Sin embargo, cada foco también ejecuta PreviewGame y prepara un hero de hasta 1600 px, aunque solo se vea con opacidad 0,12. Cambiar de página reconstruye contenido y accesibilidad. | Evitar trabajo de hero innecesario o diferirlo; actualizar solo la página y conservar recursos estáticos. |
| Biblioteca de Logros | Cada TrophyLibrary recarga toda la biblioteca y ejecuta GetAchievementViewAsync secuencialmente para TODAS las copias Steam/Epic, incluso al cambiar página u orden. Cada vista abre conexión y consulta cuenta/catálogo/progreso. La tarea está en segundo plano, pero la espera y el trabajo se repiten. Generaciones evitan mostrar resultados antiguos, pero no cancelan ese cálculo entero. | Resumen agregado por juego/copia, caché invalidada al sincronizar y consulta por lotes; paginación sobre snapshot. Mantener reglas de progreso verificado. |
| Detalle de logros | Utiliza ListBox y límites de altura, no una creación manual ilimitada de filas. Los cambios de colección vuelven a programar accesibilidad global. | Verificar virtualización efectiva en su contenedor real y escalar únicamente filas materializadas. No asumir que ListBox implica virtualización garantizada en toda composición. |
| Ficha del juego | Reutiliza PreviewGame y resúmenes; la ruta de imágenes local puede bloquear. Los resúmenes sí disponen de cancelación y comprobaciones de generación. | Conservar esa cancelación, compartir caché de imagen y actualizar las partes que cambian. |
| Ofertas | Tras cargar datos en Task.Run, la continuación vuelve a UI y resuelve compatibilidad para cada oferta. El resolver puede recorrer las copias de la biblioteca por oferta. El coste depende de cuántas ofertas tengan identidad consultable. RenderControllerStore reconstruye menú, barra y contenido. | Índices por tienda/id y por juego; construir snapshot fuera del hilo UI; actualizar catálogo sin reconstruir chrome. Medir con catálogo real: no se ha cuantificado esta ruta. |
| Perfil | Agregaciones en Task.Run y juegos recientes limitados a seis; prácticas favorables. Render repetido vuelve a iniciar cargas y reconstruye identidad/resumen. | Reutilizar snapshot y separar identidad de estadísticas; cachear por alcance con invalidación. |
| Descargas | Cada JobChanged encola Render completo y restituye foco. El parser limita progreso a unos 800 ms, pero sigue reconstruyendo toda la lista por actualización y puede haber varios trabajos/notificaciones. | Actualizar propiedades del trabajo existente; agrupar notificaciones pendientes; reconstruir solo ante cambios estructurales o de acciones. |
| Tiendas | Sesión WebView se conserva al cambiar presentación, lo cual evita un reinicio costoso. Puntero/scroll dependen del mismo muestreo WPF; proveedor web puede consumir recursos aparte. | Medir chrome y proceso WebView por separado; mantener sesiones y no atribuir toda carga web al fondo nativo. |
| Navegador | Puntero, scroll y entrada web comparten el temporizador del mando. Varias pestañas pueden añadir carga en procesos WebView. | Medir pestaña activa/inactiva, suspender cuando sea compatible con sesiones y recuperar sin perder contexto; no cambiar cookies ni flujo de proveedores. |
| Ajustes | Reproduce directamente el bucle del marco dentro del ScrollViewer. Guardar una opción suele reconstruir la página y reaplicar recursos globales. | Eliminar primero el bucle; actualizar valor/marca localmente y aplicar solo las preferencias que cambian. |
| Menús y teclado | Árboles adicionales, navegación recorre descendientes y la accesibilidad recorre toda la ventana; el marco comparte el problema de recorte. | Registrar controles navegables por panel y aplicar escala al nuevo panel una vez. Mantener confinamiento/restauración del foco. |

No se confirma un fallo de SDL, Bluetooth o del controlador físico con la evidencia disponible. La aplicación ya presenta un problema nativo reproducible sin mando conectado.

## Orden de corrección propuesto

1. **Crítico: hacer idempotente el foco.** Comparar tanto rectángulo como recorte antes de escribir propiedades; reutilizar/fijar geometrías; no asignar Clip si no cambia. Agrupar solicitudes y evitar trabajo global en LayoutUpdated. Animar mediante transforms o un dibujo que no fuerce medir/organizar el árbol. Mantener el recorte correcto al hacer scroll y evitar marcos duplicados.
2. **Entrada.** Una vez liberado el dispatcher, medir pulsación → procesamiento → primer fotograma. Revisar prioridad y cadencia del polling; si se separa SDL, trasladar todo su ciclo de vida de forma coherente. Preservar release-to-arm, confirmación única y repetición configurable.
3. **Recursos y accesibilidad.** Paletas congeladas reutilizables; no reemplazar brushes salvo cambio de tema/contraste. Aplicar tipografía únicamente a elementos nuevos o preferencias cambiadas. Mantener 100/125/150 %, negrita, contraste y foco reforzado.
4. **Imágenes y selección.** Caché de heroes compartida; decodificación local fuera de UI cuando proceda y Freeze antes de publicar; prioridades para el juego realmente seleccionado; invalidación por archivo/versión. Mostrar foco y selección antes de trabajo secundario.
5. **Datos y actualizaciones.** Snapshot de Logros y compatibilidad de Ofertas indexada; progreso de descargas por propiedades; caché de Perfil; cancelación de peticiones reemplazadas.
6. **Fondo.** Después de eliminar el bloqueo, medir composición. Separar elementos estáticos, reutilizar buffers/geometrías posibles y reducir asignaciones; decidir 30 Hz estables o modo 60 Hz según el presupuesto medido. Mantener la preferencia de animación y movimiento reducido.

## Criterios de validación de la futura implementación

- Con fondo detenido y una fila quieta enfocada, el número de layouts debe estabilizarse, no crecer a cientos de miles; CPU debe aproximarse al caso equivalente sin marco.
- Repetir el mismo banco antes/después, con métricas separadas de CPU UI, asignaciones y composición. No imponer umbrales de milisegundos universales basados solo en este equipo.
- Registrar latencia del mando físico y fotogramas, con percentiles y máximos, en Inicio/Biblioteca/Ajustes y bajo descarga activa. Objetivo operativo: evitar bloqueos de UI superiores a 50 ms y mantener presupuesto de 16,7 ms para UI a 60 Hz o 33,3 ms para un fondo a 30 Hz, validando con trazas reales.
- Matriz visual: 720p/1080p, escala Windows 150 %, texto 100/150 %, contraste normal/alto, movimiento normal/reducido, imágenes ausentes y reales.
- Recorrer las nueve secciones, menús, teclado, ficha y logros; verificar selección, cancelación, foco tras scroll, controles web y progreso de descarga.
- La suite funcional del mando ya existente debe seguir pasando, pero no detecta por sí sola este bucle ni sustituye las mediciones.

## Optimizaciones implementadas después de la investigación

Se ha corregido el bucle del marco: solo cambia su geometría de recorte cuando cambian sus límites. Conserva el recorte y la ocultación al salir del área visible. La geometría queda congelada. El sondeo SDL continúa en el hilo propietario WPF, con prioridad Input e intervalo solicitado de 16 ms; conserva las preferencias de repetición.

La paleta solo se reconstruye al cambiar el contraste. La accesibilidad captura las bases antes de aplicar la escala y evita asignar tamaños/pesos que ya coinciden; se eliminaron enumeraciones redundantes. Las imágenes del fondo reutilizan la caché acotada de la ventana. Las ondas reutilizan sus dos buffers de puntos y las llamadas repetidas de reproducción/estilo no invalidan el fondo. El progreso de descarga actualiza texto y barra existentes; los cambios de estado o acciones siguen reconstruyendo y restaurando el foco. Las consultas de trofeos abandonan el recorrido entre copias cuando su vista deja de ser vigente.

Repetición del mismo banco Release con 514 juegos sintéticos (`artifacts/console-perf/results-optimized.txt`):

| Medida | Antes | Después |
|---|---:|---:|
| LayoutUpdated con fila quieta, fondo detenido, ~2 s | 756.585 | 0 |
| CPU del mismo caso, porcentaje de un núcleo | 98,4 % | 0,0 % (redondeado) |
| Pase de accesibilidad de Ajustes, media | 1,097 ms | 0,101 ms |
| Render síncrono de Biblioteca, media | 4,178 ms | 1,465 ms |
| Asignaciones por frame de ondas negras | 181.578 B | 152.378 B |

La sonda de dispatcher del banco conserva 32 ms para comparar: no mide la frecuencia nueva del servicio ni la latencia física. El render de Perfil tuvo ruido (p95 8,765 ms); no se atribuye una mejora a esa pantalla con esta muestra. Se mantienen las limitaciones del banco: falta medir mando físico, carátulas reales, composición GPU y carga de WebView/proveedores. El fondo mantiene su frecuencia de 30 Hz.

La biblioteca de Logros reutiliza su snapshot al paginar, ordenar y abrir los logros de un juego. Se invalida al navegar entre secciones o recibir una actualización del perfil. Una carga sustituida abandona el recorrido entre copias. La prueba funcional verifica que paginar conserva el snapshot.

Validación Release: `dotnet run --project tests/LauncherLess.Checks --configuration Release -- --controller` finalizó con **165 comprobaciones correctas**. Incluye regresiones para el layout estable con foco, progreso de descarga sin reemplazar controles y reutilización del snapshot de Logros, además de los recorridos y preferencias existentes.

Continúan como trabajo posterior la indexación del catálogo de ofertas y la decodificación asíncrona de imágenes. El instalador se regenera cuando se solicite.

### Primera carga de Logros — 2 de noviembre de 2026

La primera carga ya utiliza `GetAchievementCardSummariesAsync`: una consulta agregada calcula los recuentos de todas las copias y selecciona las cuentas una vez por proveedor. Sustituye el recorrido que abría una conexión y cargaba definiciones, textos, estados y premios completos por cada copia antes de dibujar las doce tarjetas. Conserva la selección del catálogo y de la cuenta del detalle, y no muestra porcentajes completos para datos parciales o antiguos sin verificar.

Abrir un detalle ya no descarta el resumen de la biblioteca. La actualización de categorías del resumen de trofeos se agrupa en el dispatcher para evitar reconstruirla por cada elemento añadido a la colección.

Validación: compilación Release y 33 comprobaciones específicas correctas mediante `dotnet run --project tests/LauncherLess.Checks --configuration Release -- --achievements`. Incluyen equivalencia de totales, datos antiguos, progreso parcial, cambio de cuenta y desconexión. La suite general se detiene después de Logros en `MediaChecks` (texto sin fecha de última partida). No se han medido tiempos en la biblioteca real ni la descarga remota de imágenes; no se atribuyen mejoras numéricas a esta revisión.
