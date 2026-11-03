# Plan de optimización gráfica: escritorio y consola

## Objetivo y estado

Reducir el consumo sostenido de GPU, CPU y memoria gráfica conservando la apariencia, la navegación con mando y la respuesta de la aplicación. Los cambios principales ya están implementados; queda una captura comparable por pantalla antes de cuantificar el beneficio.

La revisión del código identifica candidatos, no porcentajes de responsabilidad. El fallo de navegación de Perfil corregido anteriormente era una excepción de foco y se tratará como prueba de regresión independiente.

## Implementado en esta pasada

- Consola: se rasterizan y conservan los fondos de ondas y la viñeta en texturas de diseño, el dibujo animado baja de 40 a 30 FPS y las cintas usan menos segmentos por fotograma.
- Consola: el fondo animado se detiene detrás de Navegador y Tiendas. Las pestañas ocultas del navegador integrado se silencian y suspenden; WebView2 se reanuda automáticamente cuando vuelve a mostrarse.
- Tiendas en escritorio y consola: WebView2 ocultos de proveedores inactivos y ventanas emergentes se suspenden tras actualizar su visibilidad. Las ventanas emergentes se ocultan en segundo plano y conservan el perfil y la sesión para restaurarse al volver. Si una ventana de acceso o pago está activa, se conserva en primer plano.
- Consola: las actualizaciones del marco de foco por layout y scroll se agrupan por prioridad de renderizado.
- Consola: el mando se sondea cada 16 ms con el foco y cada 100 ms en segundo plano.
- `tools/Measure-LauncherLessGpu.ps1` captura uso GPU 3D, CPU y memoria de LauncherLess y sus procesos descendientes, rotulado por modo y pantalla. Espera 15 segundos y guarda el CSV bajo `artifacts/performance`.

La compilación Release termina sin advertencias ni errores. No se afirma una reducción porcentual hasta medir la nueva compilación en las mismas pantallas y condiciones.

## Evidencia del código

| Componente | Comportamiento observado | Implicación que se debe medir |
|---|---|---|
| `Presentation/ConsoleAmbientBackground.cs` | Suscripción a `CompositionTarget.Rendering`, limitada ahora a 30 FPS. Los fondos de ondas estáticos y la viñeta se rasterizan y reutilizan. | El fondo sigue generando trabajo decorativo al moverse; comparar su coste en todas las pantallas que lo muestran. |
| `ControllerWindow.Console.cs` | El fondo ya se pausa al perder activación, minimizar, desactivar animaciones o activar alto contraste. | Verificar que estos estados detienen realmente los dibujos y que no hay suscripciones residuales. |
| `StorefrontBrowserView.cs` y `ControllerWindow.Browser.cs` | WebView2 de páginas ocultas se suspende tras el cambio de visibilidad. | Medir los subprocesos WebView2 pertenecientes a LauncherLess y confirmar la reanudación de las tiendas. |
| `ControllerWindow.Console.cs` | Las actualizaciones de foco originadas por layout y scroll se agrupan a prioridad de renderizado. | Determinar cuánto layout y composición genera en reposo y al navegar. |
| `MainWindow.xaml.cs` | Ofertas actualiza el progreso del carrusel cada 80 ms. El temporizador ya se detiene fuera de la pestaña, sin activación o sin visibilidad. | Medir el coste de cada actualización y comprobar que no invalida el resto de la pantalla. |
| `MainWindow.xaml` | La lista lateral tiene virtualización y reciclaje; varias galerías usan otros paneles dentro de scrolls. | Contar elementos realmente creados y detectar materialización de tarjetas fuera del área visible. |
| `Presentation/Converters.cs` | Las imágenes ya se decodifican con ancho limitado y caché débil acotada. | Buscar decodificaciones repetidas, tamaños inadecuados y presión de memoria; conservar las optimizaciones existentes. |
| `ControllerWindow.cs` | `RenderCore()` reconstruye el cuerpo; algunas actualizaciones de descargas ya modifican controles existentes. | Medir reconstrucciones evitables y ampliar las actualizaciones parciales donde aporten mejora. |

## 1. Medir y aislar el consumo

- Usar compilación Release sin depurador y registrar GPU, controlador, resolución, DPI, frecuencia de pantalla y modo de energía.
- Medir escritorio y consola en Inicio, Biblioteca, Perfil, Ajustes, Ofertas, Descargas y Tiendas/Navegador. Incluir arranque limpio y repetir después de visitar una página web con contenido animado.
- Por escenario: 15 segundos de estabilización y 60 segundos de captura, con tres repeticiones. Separar reposo, navegación/scroll y actividad de descargas o sincronización.
- Repetir a 1080p y a la resolución nativa del equipo; probar un monitor de alta frecuencia cuando esté disponible.
- Medir por proceso y motor GPU: LauncherLess, sus procesos WebView2 y el compositor de Windows por separado. Registrar uso medio y picos, tiempo de GPU, CPU, memoria gráfica y latencias p50/p95 de interacción.
- Capturar trazas con Windows Performance Recorder/Analyzer o herramientas gráficas equivalentes disponibles. Añadir contadores de dibujos del fondo, llamadas a `RenderCore`, actualizaciones de foco, layout y navegadores activos/suspendidos.
- Para una captura rotulada de LauncherLess, abre el modo y la pantalla deseados y ejecuta `.\tools\Measure-LauncherLessGpu.ps1 -Presentation desktop -Screen Biblioteca`. Cambia `desktop` por `console` y etiqueta la pantalla que estás midiendo. Repite la misma duración y condiciones después de instalar la nueva compilación.
- Comparar fondo animado frente a fotograma estático y navegadores recién abiertos frente a ocultos. Mantener constantes resolución, datos y actividad externa.

Resultado: una tabla antes/después por pantalla y una lista de componentes ordenada por coste demostrado. Ejecutar primero los cambios con mayor impacto medido.

## 2. Detener el trabajo gráfico que no se ve

- Centralizar la política de actividad visual para ambos modos: visible y activo, visible sin foco, minimizado, bandeja y juego ejecutándose con el launcher oculto.
- Detener animaciones decorativas, temporizadores visuales y seguimiento de foco cuando no sean necesarios; mantener descargas, sincronización y seguimiento de partidas.
- Para WebView2 ocultos: solicitar suspensión cuando el control esté realmente invisible, comprobar el resultado y reanudar antes de mostrar/interactuar.
- Gestionar carreras entre suspensión, cambio rápido de pestaña, carga y cierre mediante generaciones o cancelación. Mantener sesiones, formularios, carritos y ventanas de autenticación.
- Inicializar páginas bajo demanda y evitar mantener superficies gráficas de pestañas inactivas sin necesidad. No destruir sesiones como sustituto de la suspensión.

Aceptación: cero dibujos decorativos propios sostenidos en minimizado/bandeja; ausencia de crecimiento de suscripciones y procesos tras cambios repetidos de modo. La suspensión de páginas puede fallar y debe gestionarse sin romper la navegación.

## 3. Reducir el coste de los fondos de consola

- Separar fondo estático y elementos móviles; prerenderizar gradientes, halos y detalles constantes. El fondo de estrellas ya reutiliza texturas: usarlo como referencia, validando también su memoria.
- Reutilizar recursos y reducir reconstrucción de geometrías, grupos de opacidad y superposición de capas a pantalla completa.
- Comparar dibujo vectorial optimizado con una superficie de resolución acotada escalada a la ventana. El sistema de coordenadas 1280 × 720 actual no limita por sí solo la resolución final de rasterización.
- Comparar 30 FPS de fondo con el comportamiento actual; mantener la respuesta de controles independiente del ritmo decorativo. Elegir frecuencia y resolución a partir de coste y revisión visual, no solo reduciendo FPS.
- Desuscribir el renderizado cuando se use un fotograma estático o la animación esté detenida.
- Si las mediciones lo justifican, ofrecer un ajuste de calidad sencillo con animado equilibrado y estático; conservar la preferencia del usuario y el movimiento reducido.

Aceptación: reducción medible en los fondos más costosos, sin parpadeos, cortes en el bucle, pérdida visible de calidad ni interferencias con mando y foco.

## 4. Reducir layout y reconstrucciones en ambos modos

- Sustituir el cálculo global de foco por invalidación agrupada al cambiar foco, scroll, tamaño o transformación. Mantener seguimiento por fotograma solo durante animaciones que lo requieran.
- Evaluar transformaciones para mover el marco sin relanzar layout por posición y tamaño en cada paso. Preservar recorte, escalado y accesibilidad.
- Evitar reconstruir toda una pantalla por cambios de progreso, estado o datos que solo afecten a una fila. Agrupar notificaciones y conservar foco y scroll.
- Revisar el progreso del carrusel de escritorio: actualizar solo su indicador y agrupar cambios. Cambiar su frecuencia únicamente si las mediciones muestran beneficio.
- Verificar que escritorio oculto y consola no mantienen dos presentaciones costosas actualizándose a la vez.

Aceptación: ninguna reconstrucción periódica del cuerpo en una pantalla estática sin cambios; ninguna actualización continua de foco en reposo; conservar las pruebas de navegación Perfil/Ajustes y de carátulas.

## 5. Galerías e imágenes

- Medir tarjetas materializadas con bibliotecas de 100, 1.000 y 5.000 juegos. Virtualizar y reciclar las galerías que creen controles fuera del área visible; mantener la lista lateral ya virtualizada.
- Ajustar tamaños de decodificación a tarjeta, cabecera y DPI, evitando texturas sobredimensionadas y recargas al alternar pantallas.
- Evaluar una caché con presupuesto de memoria y reutilización de imágenes recientes si la caché débil provoca recargas demostrables.
- No aplicar `BitmapCache` globalmente: probarlo solo en capas estables y medir memoria gráfica y coste de invalidación.

La galería de escritorio ya muestra juegos en bloques de 32 con carga progresiva y la lista lateral ya recicla sus elementos. La virtualización adicional queda condicionada a que la captura demuestre un número alto de tarjetas o texturas activas fuera de pantalla.

## 6. Verificación y entrega

- Ejecutar la misma matriz de mediciones después de cada bloque útil. Comparar las tres repeticiones y reportar variabilidad.
- Objetivo provisional: reducir al menos un 50 % el tiempo medio de GPU del peor escenario decorativo detectado. Revisar el objetivo tras obtener la línea base; no es una mejora ya obtenida ni un porcentaje universal de GPU.
- Las pantallas estáticas deben acercarse al consumo de referencia en reposo del equipo, sin ciclos de dibujo propios continuos. Evitar trasladar el coste de GPU a CPU o disparar memoria.
- Validar cambios repetidos escritorio/consola, minimizar/restaurar, bandeja, lanzamiento de juego, scroll, descargas, DPI, temas y movimiento reducido.
- Probar reanudación de tiendas, cookies, carritos, autenticación y varias pestañas. Automatizar suspensiones fallidas y navegación rápida donde sea posible.
- Comparar capturas y fluidez visual; entregar informe con cifras, limitaciones y un instalador solo cuando se solicite la implementación y empaquetado.

Orden inicial: medición → actividad y WebView2 ocultos → fondos de consola → foco y actualizaciones parciales → galerías e imágenes → validación final. La primera medición puede cambiar el orden de las optimizaciones.

## Referencias técnicas

- [WPF: layout y diseño](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/optimizing-performance-layout-and-design).
- [WPF: coste de renderizado y hardware](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/optimizing-performance-taking-advantage-of-hardware).
- [WPF: virtualización y rendimiento de controles](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/optimizing-performance-controls).
- [WebView2: requisitos y resultado de TrySuspendAsync](https://learn.microsoft.com/en-us/dotnet/api/microsoft.web.webview2.core.corewebview2.trysuspendasync).
