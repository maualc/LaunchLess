# Especificación funcional de LauncherLess

**Fecha:** 2 de noviembre de 2026

**Base de referencia:** versión 0.11.7 indicada en el README del repositorio.
**Propósito:** describir el producto completo, sus reglas y sus límites; distinguir lo que ya ofrece la aplicación de lo que aún está pendiente.

## Cómo leer este documento

- **Disponible:** función implementada en la versión de referencia.
- **Disponible con límites:** existe, pero depende de lo que exponga cada tienda, cuenta, instalación o dispositivo.
- **Pendiente:** objetivo de producto aún no implementado o cuya aceptación final sigue abierta.

La palabra «debería» expresa el comportamiento que se espera del producto. Las etiquetas indican si ese comportamiento ya está disponible. Esta especificación complementa el README y los documentos técnicos; no reemplaza sus instrucciones de instalación ni sus detalles de implementación.

## 1. Propósito del producto

LauncherLess debe reunir en una biblioteca local los juegos de PC que una persona posee o mantiene instalados en distintas tiendas, carpetas y emuladores. Desde esa biblioteca debe poder encontrar un juego, saber qué copias tiene, iniciar una copia adecuada y consultar la actividad y los logros que las fuentes permitan verificar.

La aplicación debe ahorrar el cambio constante entre lanzadores sin intentar sustituir las funciones que pertenecen a cada tienda. Cada cliente oficial sigue siendo responsable de su autenticación, instalación, actualización y DRM salvo en los flujos de descarga Epic y GOG que LauncherLess gestiona expresamente.

El resultado principal para la persona usuaria es una colección ordenada y fiable que puede utilizar desde el escritorio o desde una pantalla completa manejada con mando.

## 2. Usuarios y necesidades

LauncherLess está dirigido a jugadores de PC que:

- Tienen juegos repartidos entre Steam, Epic Games Store, GOG y otros lanzadores.
- Conservan juegos instalados fuera de una tienda o añaden ejecutables propios.
- Juegan a ROM mediante emuladores.
- Quieren ordenar la colección, ocultar elementos o marcar favoritos.
- Quieren saber cuánto han jugado y qué logros se han registrado, sin confundir datos ausentes con cero.
- Quieren usar el mismo catálogo desde un escritorio y desde el sofá con un mando.

La versión de referencia usa **un perfil local**. No exige una cuenta de LauncherLess, ni publica un perfil público, ni sincroniza la biblioteca entre equipos.

## 3. Principios del producto y reglas de datos

1. **La biblioteca pertenece al usuario.** Los juegos, la organización y el historial se guardan localmente en el equipo.
2. **Un juego puede tener varias copias.** «Juego» representa la obra en la biblioteca; «copia» identifica su adquisición o instalación concreta en Steam, Epic, GOG, Rockstar, una carpeta local o un emulador. Las acciones siempre deben dirigirse a una copia identificada.
3. **La integración no debe inventar capacidades.** Si una tienda no ofrece horas, logros, propiedad o estado de instalación, la interfaz debe mostrar que el dato no está disponible, que está almacenado en caché o que no es compatible. No debe convertirlo en un cero confirmado.
4. **La sincronización debe ser idempotente.** Repetir una importación no debe duplicar juegos, copias, horas ni sesiones.
5. **Los datos de cada proveedor conservan su origen.** Horas, logros, premios y estado de sincronización deben poder atribuirse al proveedor y a la cuenta o copia que los suministró.
6. **El usuario conserva el control de acciones externas.** Comprar, reclamar, autenticar, instalar mediante un cliente externo y desinstalar requieren una acción iniciada por la persona usuaria.
7. **La organización manual tiene prioridad.** Los cambios manuales de título, metadatos o imágenes no deben ser sobrescritos silenciosamente por una actualización remota.
8. **Las ediciones equivalentes pueden agruparse con prudencia.** Las ediciones remasterizadas y las versiones de consola se mantienen separadas por defecto. Una coincidencia ambigua no debe fusionar juegos automáticamente.

### Reglas de tiempo y logros

- El tiempo total de un juego debe sumar el contador remoto autoritativo de cada copia disponible. Cuando una copia no tiene contador remoto, se usan las sesiones locales registradas para esa copia. El mismo tiempo no se cuenta dos veces.
- Una sesión local es una actividad iniciada desde LauncherLess cuyo proceso de juego se ha podido observar. El cierre de LauncherLess guarda el intervalo conocido, pero no debe cerrar el juego.
- El historial de sesiones locales no puede reconstruirse a partir del total histórico que ofrece una tienda.
- Los logros se muestran por proveedor. Un juego solo cuenta como «platino» global si una copia con un conjunto completo y verificable de logros está al 100 %. El 100 % y los premios oficiales de la tienda son datos distintos.

## 4. Superficies y navegación

### Aplicación de escritorio — Disponible

- **Biblioteca:** inicio, filtros, colecciones y ficha del juego.
- **Perfil:** resumen de actividad, tiempo, sesiones, juegos destacados y datos de logros disponibles.
- **Ajustes:** apariencia, idioma, sincronización, inicio de Windows y copias de seguridad.
- **Conexiones:** cuentas de tiendas, importación y estado de sincronización.
- **Ofertas:** juegos gratis, descuentos, promociones y alertas compatibles.
- **Tiendas:** navegación por las tiendas integradas.
- **Descargas:** cola de instalación, actualización y reparación gestionada por LauncherLess.

La biblioteca permite volver a Inicio con `Alt+Izquierda`, enfocar la búsqueda con `Ctrl+F` y actualizar con `F5`.

### Modo consola — Disponible con límites

Es una presentación a pantalla completa de la biblioteca local y sus servicios compartidos. Sus destinos son **Inicio, Biblioteca, Logros, Ofertas, Tiendas, Descargas, Navegador, Perfil y Ajustes**. Debe funcionar con mando, ratón y teclado, restaurar la ventana de escritorio al salir y conservar el estado compartido con esa interfaz.

La biblioteca del modo consola incluye juegos o copias cuya compatibilidad con mando está confirmada. El soporte parcial puede incluir inicio de sesión o configuración que requiera teclado; el usuario puede excluir esos juegos. Los elementos desconocidos o no compatibles no deben presentarse como compatibles.

## 5. Requisitos funcionales

### 5.1 Inicio y almacenamiento local — Disponible

- Crear o inicializar la biblioteca local al primer inicio y explicar cómo añadir juegos o conectar una tienda si está vacía.
- Mantener la base de datos, preferencias, cachés e imágenes locales bajo `%LocalAppData%\LauncherLess`.
- Aplicar migraciones de base de datos de forma segura y conservar una copia previa cuando una migración lo requiera.
- Si falla el inicio o la carga de la biblioteca, informar del problema de forma comprensible y registrar detalles técnicos acotados sin escribir credenciales.
- Mantener una sola instancia visible de la aplicación y permitir recuperar la ventana ya abierta.

### 5.2 Importación, alta y edición de juegos — Disponible con límites

LauncherLess debe permitir construir la colección desde:

- **Steam:** biblioteca de la cuenta conectada, datos de juego y, cuando Steam lo expone, horas, última actividad, logros y recursos visuales.
- **Epic Games:** inventario de Windows de la cuenta autorizada, estado de instalación detectado, recursos visuales y horas cuando estén disponibles.
- **GOG:** biblioteca de PC adquirida mediante el flujo de cuenta de GOG; las estadísticas son opcionales.
- **Rockstar:** instalaciones locales reconocidas y verificadas. No se afirma importación de propiedad o estadísticas remotas.
- **Instalaciones locales:** juegos detectados en ubicaciones reconocidas o añadidos por el usuario.
- **Emuladores:** juego con plataforma, ejecutable del emulador, ROM y argumentos configurables.

El alta o edición manual debe permitir fijar título, tipo de juego, plataforma, ejecutable, argumentos, ROM cuando corresponda, etiquetas, metadatos, imagen y pertenencia a colecciones. Los argumentos de un juego emulado pueden insertar la ruta de la ROM mediante `{rom}`; si se omite el marcador, LauncherLess añade la ROM al final.

La exploración de instalaciones no debe añadir una entrada si no puede verificar los indicios mínimos requeridos por ese proveedor. En particular, Rockstar requiere un identificador de desinstalación reconocido y un ejecutable existente.

### 5.3 Biblioteca y organización — Disponible

La biblioteca debe ofrecer:

- Búsqueda por título y acceso al catálogo en una cuadrícula de carátulas y una lista lateral.
- Filtros por favoritos, ocultos, tienda/origen y colecciones; selector de colección y grupos de colecciones plegables.
- Orden por título, actividad reciente o tiempo jugado.
- Vistas de juegos recientes y colección completa, cuyo tamaño y densidad se pueden ajustar.
- Favoritos y ocultación sin eliminar datos ni historial.
- Menú contextual por juego con acciones apropiadas para su tipo y estado.
- Alta, edición y organización de copias, además de agrupar o separar juegos cuando la identidad de una coincidencia se haya revisado.
- Gestión de colecciones y membresías sin perder las copias ni las sesiones al reorganizar una entrada.
- Recomendaciones de agrupación conservadoras: las coincidencias ambiguas se presentan para revisión y no se resuelven por similitud de título solamente.
- Eliminación o desinstalación dirigida a una copia concreta. La desinstalación solo se habilita si se conoce un mecanismo nativo verificado.

### 5.4 Ficha del juego y acciones — Disponible

La ficha debe mostrar carátula/fondo, título, orígenes, última actividad, tiempo total y selector de copia. La información disponible incluye resumen, descripción, fecha de lanzamiento, géneros, desarrolladores, editoras y etiquetas.

La acción principal depende de la copia seleccionada:

- **Jugar:** para una instalación utilizable, ejecutable local o emulador configurado.
- **Abrir tienda o lanzador:** cuando la copia no está instalada y la instalación corresponde al cliente oficial.
- **Instalar / actualizar / reparar:** para copias Epic o GOG cuando se use la cola de LauncherLess.
- **Deshabilitada con explicación:** si falta el ejecutable, la cuenta, la ruta o un identificador necesario.

El usuario puede elegir qué copia iniciar, editar información y organización, marcar favorito, ocultar, consultar logros y ejecutar las acciones permitidas para esa copia. LauncherLess debe evitar dobles lanzamientos por pulsaciones repetidas y no debe inferir qué copia usar solo a partir de la carátula.

### 5.5 Metadatos e imágenes — Disponible con límites

- Importar de Steam descripción, fecha de lanzamiento, géneros, desarrolladores, editoras, clasificación disponible y recursos visuales.
- Permitir buscar metadatos opcionales de IGDB por juego, revisar la coincidencia y aceptar su asociación antes de importar.
- Permitir editar metadatos manualmente y asignar o quitar portada, fondo e icono.
- Mantener atribución de fuente y proteger las modificaciones manuales frente a sincronizaciones posteriores.
- Permitir gestionar imágenes en lote cuando la operación tenga una elección explícita de qué elementos reemplazar.
- Usar imágenes descargadas en caché; una imagen ausente o fallida debe tener un reemplazo legible con título o iniciales.

La cobertura depende de las fuentes y puede fallar por privacidad, cambios en una tienda, límites del servicio o ausencia de metadatos.

### 5.6 Perfil y actividad — Disponible con límites

El perfil debe resumir el catálogo y la actividad local con intervalos de **52 semanas, 14 días y 7 días**. Puede mostrar tiempo jugado, sesiones, juegos recientes y más jugados, actividad por periodo y métricas de logros disponibles.

Las sesiones históricas se forman con lanzamientos observados por LauncherLess. Las horas totales de las tiendas pueden formar parte del tiempo acumulado, pero no deben convertirse falsamente en sesiones o actividad diaria histórica. Los logros incompletos o no sincronizados deben quedar identificados como tales.

### 5.7 Logros — Disponible con límites

- Mostrar logros de Steam y Epic únicamente cuando el catálogo y el progreso sean accesibles para la cuenta y el juego.
- Permitir sincronizar el juego seleccionado o iniciar una cola para los juegos compatibles.
- Ofrecer búsqueda, filtros de todos/conseguidos/pendientes/secretos y ordenación.
- Mantener estados de carga, error, caché, soporte parcial y progreso incompleto visibles; una respuesta fallida no debe borrar el último resultado válido.
- Mostrar nombre, descripción, icono, secreto y fecha de desbloqueo cuando el proveedor los entregue.
- Contar platino solo con un conjunto completo, no vacío y verificado al 100 %. Separar el progreso completo de los premios oficiales Epic y sus XP.

No se afirma importación de logros para GOG o Rockstar. Un juego sin catálogo publicado o con estadísticas privadas puede no ofrecer ningún progreso verificable.

### 5.8 Conexiones y sincronización — Disponible con límites

La pantalla **Conexiones** debe explicar qué cuenta está conectada, qué datos ofrece cada integración, cuándo se actualizó y qué acción permite volver a importar o desconectar.

- **Steam:** iniciar sesión en la página oficial o configurar SteamID64 y clave Web API como alternativa. La importación de juegos depende de que Steam permita consultar los detalles de la biblioteca. El flujo web puede habilitar la lectura de logros de Steam Community sin pedir una clave separada.
- **Epic:** autenticar mediante el diálogo de LauncherLess, con compatibilidad para proveedores federados y el retorno por código cuando sea necesario. Google puede requerir completar la autorización en el navegador del sistema y devolver el código al diálogo local.
- **GOG:** autenticar en su formulario oficial y elegir explícitamente **Importar biblioteca** para actualizar el inventario.
- **Desconectar o cambiar de cuenta:** conservar juegos e historial ya importados. Desconectar no debe eliminar la biblioteca local ni cerrar la sesión independiente de compras.
- **Epic, ajuste de importación:** se puede limitar la incorporación de entradas nuevas a juegos instalados; este límite no elimina los que ya estaban importados.
- **Escaneo local:** buscar instalaciones compatibles de Epic, GOG y Rockstar.

La sincronización automática se puede activar, pausar y configurar en intervalo; también debe poder iniciarse manualmente, mostrar etapa/progreso, cancelarse cuando sea seguro y reintentarse tras fallos. Si se pierde la conexión, debe esperar o pausar operaciones remotas y reanudarlas cuando vuelva la conectividad. El usuario debe distinguir entre valor actual, valor en caché, valor ausente, fallo y dato no compatible.

Una página de tienda utilizada para navegar o comprar tiene una sesión web separada de la cuenta que importa la biblioteca. Cerrar sesión o cambiar de usuario en **Tiendas** no debe desconectar la sincronización de la biblioteca.

### 5.9 Descargas e instalaciones Epic/GOG — Disponible con límites

La cola de **Descargas** gestiona, cuando la copia y la cuenta lo permiten:

- Instalar, actualizar, reparar, pausar, reanudar, cancelar, reintentar y desinstalar.
- Elegir carpeta, idioma y operación; mostrar tamaño estimado y espacio libre antes de empezar.
- Mostrar estado, porcentaje, bytes, velocidad, ETA si se puede calcular y mensaje de error accionable.
- Conservar trabajos y progreso compatible entre reinicios, y resolver operaciones pendientes sin iniciar una segunda descarga accidentalmente.
- Permitir borrar archivos parciales cuando corresponda y limpiar entradas históricas terminadas.
- Instalar redistribuibles comunes de GOG; explicar cuándo un juego antiguo puede necesitar el cliente oficial.

Epic usa la sesión activa de Epic. GOG usa su flujo de autenticación propio. Steam continúa descargando mediante Steam; Rockstar depende del lanzador oficial.

### 5.10 Ofertas y avisos de precio — Disponible con límites

La sección **Ofertas** reúne snapshots en caché de ofertas compatibles: descuentos de Steam/Epic/GOG, regalos y promociones de catálogos conectados, y precios de tiendas consultados a través de IsThereAnyDeal cuando el usuario proporciona una clave.

Debe permitir buscar, paginar, cambiar vista de cuadrícula/lista y filtrar por tipo, tienda, país y criterios disponibles; las promociones deben indicar tienda, plataforma de activación, precio y condiciones cuando se reciban. La navegación de compra o reclamación se abre en la tienda correspondiente, no ejecuta una compra desde LauncherLess.

El usuario puede guardar filtros de ofertas y vincular manualmente una oferta con un juego de la biblioteca. Un enlace manual no debe cambiar ni fusionar la identidad de un juego.

Las alertas de precio son optativas. Se configuran por objetivo y moneda exacta; la primera observación establece una referencia sin enviar una alerta inmediata. Solo se avisa cuando una muestra posterior cruza el umbral definido. La ausencia temporal de precios no equivale a una bajada.

### 5.11 Tiendas integradas — Disponible con límites

**Tiendas** ofrece un navegador embebido para Steam, Epic y GOG. Debe permitir atrás, adelante, recargar/detener, volver al inicio y abrir fuera del programa. La sesión web, carrito y ventanas emergentes del proveedor deben sobrevivir a cambios entre escritorio y modo consola; al reiniciar se recupera la sesión y se abre la página de inicio.

La navegación por tiendas no debe modificar la conexión de biblioteca. Las descargas del navegador y los permisos de dispositivos permanecen bloqueados. Si el proveedor requiere un navegador externo o el contenido integrado falla, LauncherLess debe indicarlo y ofrecer recuperación en su página inicial o abrir fuera.

### 5.12 Navegador del modo consola — Disponible

El **Navegador** del modo consola permite hasta ocho pestañas, persistencia local del perfil y de las direcciones abiertas, búsqueda en Google, atrás/adelante, recarga, cierre y cambio de pestañas. El mando mueve un puntero virtual, desplaza la página, activa controles y abre un teclado en pantalla cuando un campo recibe el foco.

El menú debe permitir borrar cookies y datos de navegación. El aislamiento del navegador debe bloquear permisos WebView2 y descargas iniciadas por las páginas.

### 5.13 Ajustes — Disponible

#### Escritorio

- Apariencia oscura, clara o según Windows.
- Idioma inglés o español.
- Color de énfasis, incluido color personalizado.
- Tamaño de carátula, densidad, orden predeterminado y visibilidad de secciones recientes, estantería y estadísticas.
- Sincronización automática, intervalo, pausa/reanudación y preferencias de inicio con Windows y minimización al área de notificación.
- Restablecimiento de las preferencias configurables.

#### Modo consola

- Monitor, fondo y animación de fondo.
- Escala de texto 100/125/150 %, negrita, alto contraste, estilo/color de foco, foco reforzado y movimiento reducido.
- Ampliación de carátula enfocada.
- Mando activo, símbolos Xbox/PlayStation/automáticos y repetición de navegación.
- Incluir o excluir juegos con compatibilidad parcial.
- Inicio directo en modo consola e idioma.
- Acceso a ajustes avanzados de escritorio para operaciones que necesitan ventanas, rutas o controles más completos.

### 5.14 Copias de seguridad y restauración — Disponible

- Exportar un archivo versionado `.llbackup` con juegos, copias, sesiones, logros, preferencias e imágenes manuales compatibles.
- Validar el contenido antes de restaurar y crear una copia automática del estado previo.
- Restaurar reemplazando la biblioteca o combinarla con la existente; mostrar una vista previa de conflictos antes de combinar.
- Mantener la combinación idempotente y evitar duplicados por identificadores estables o identidad de copia.
- Excluir credenciales y perfiles de los motores de descarga. Tras una restauración que reemplaza la biblioteca, explicar que hay que reconectar cuentas y revisar rutas locales.
- Dejar los archivos originales en manos del usuario; la desinstalación de la aplicación no debe borrar la biblioteca local.

### 5.15 Modo consola, mando y accesibilidad — Disponible con aceptación física pendiente

- Entrar desde el escritorio y salir sin perder la ventana, monitor, juego seleccionado y posición de navegación.
- Mostrar en Inicio una fila horizontal de juegos recientes o, si no hay sesiones registradas, una selección útil de juegos compatibles.
- Navegar la biblioteca en páginas de carátulas, buscar y filtrar sin teclado físico mediante teclado en pantalla.
- Ver detalles, copias disponibles, acción de lanzamiento/instalación, logros y estadísticas.
- Usar foco claramente visible; el foco no debe confundirse con la sección seleccionada ni saltar por movimiento del ratón.
- Dar prioridad al panel o diálogo abierto: confirmar/back, Escape y botones del mando actúan primero sobre el elemento más interno.
- Suspender la entrada del mando cuando LauncherLess pierde el foco y descartar botones que se mantengan pulsados durante un cambio de foco.
- Ofrecer navegación con teclado y ratón como alternativa al mando.

La documentación registra pruebas simuladas e integración SDL3, pero la aceptación física con mandos Xbox, DualSense y DualShock, USB/Bluetooth, sueño/reanudación y Steam activo aún debe verificarse antes de prometer cobertura universal.

### 5.16 Instalación y distribución de Windows — Disponible

- Ejecutarse en Windows 10 22H2 y Windows 11, x64, como aplicación WPF autocontenida.
- Instalarse por usuario sin exigir permisos de administrador.
- Actualizarse sobre una versión existente sin sobrescribir la biblioteca y generando copia previa cuando una migración lo precise.
- Dejar los datos locales al desinstalar.
- Informar de que el instalador de referencia no está firmado y puede generar el aviso de editor desconocido.

## 6. Requisitos de calidad

### Fiabilidad e integridad

- Cada sincronización debe poder reintentarse sin alterar el total por duplicación.
- Los resultados incompletos o rechazados no deben borrar resultados correctos previos.
- El cambio de cuenta no debe atribuir datos de una cuenta anterior a la nueva.
- Las rutas de desinstalación, lanzamiento y guardado deben actuar sobre la copia correcta y pedir confirmación cuando puedan destruir datos.
- Las operaciones de base de datos y restauración deben ser transaccionales o recuperables.

### Privacidad y seguridad local

- Mantener sesiones renovables y secretos protegidos por Windows DPAPI cuando corresponda; no escribir contraseñas, códigos de autorización, cookies, tokens ni respuestas privadas en diagnósticos.
- Limitar y rotar los registros locales, registrando etapas y categorías de error, no payloads privados.
- Mantener el perfil de compra separado del perfil de autenticación de biblioteca y del perfil del navegador de consola.
- Ofrecer al usuario control de borrado de datos de navegación y de credenciales mediante las acciones de desconexión correspondientes.

### Usabilidad, accesibilidad y rendimiento

- Interfaz nativa Windows con navegación clara, texto legible, foco visible, estados vacíos y errores explicados.
- Mantener búsquedas y filtros utilizables en bibliotecas grandes; paginar o virtualizar cuando una vista pueda contener muchos juegos, ofertas o logros.
- No bloquear la interfaz mientras se consulta una tienda, se carga una imagen o se actualiza una cola.
- Respetar tema, idioma y preferencias de movimiento, foco y contraste en sus superficies aplicables.
- Mantener nombres accesibles en controles importantes y conservar atajos de teclado.

### Operación sin conexión

La biblioteca, organización, fichas almacenadas, historial y contenido en caché deben seguir accesibles sin conexión. Las acciones que requieren una cuenta o una tienda deben explicar que necesitan conexión, conservar el dato local vigente y poder reintentarse.

## 7. Funciones pendientes o por consolidar

Estas ideas forman parte de la dirección del producto, pero no deben anunciarse como disponibles hasta completar su implementación y validación:

1. **Estados personales de progreso:** backlog, en curso, terminado o abandonado, separados de los logros del proveedor.
2. **Filtros guardados o colecciones inteligentes de biblioteca:** reutilizar búsquedas y criterios de biblioteca; los filtros guardados de Ofertas sí existen.
3. **Gestión local de partidas guardadas:** configurar rutas, crear snapshots versionados, restaurar y definir retención.
4. **Sincronización de partidas en la nube:** estudiar proveedores después de la gestión local; indicar conflictos y pedir confirmación antes de sobrescribir archivos locales o remotos.
5. **Emuladores reutilizables:** perfiles de emulador, ayuda para metadatos y carátulas de ROM y evaluación de RetroAchievements.
6. **Más conectores:** mantener los contratos comunes de biblioteca, instalación, tiempo, imágenes y logros; ampliar a Ubisoft Connect, EA y Rockstar después de validar sus fuentes de cuenta y capacidades. Amazon Games ya dispone de conexión y biblioteca con instalación gestionada por Nile; logros y horas remotas no están disponibles.
7. **Validación de hardware del modo consola:** comprobar los mandos y escenarios descritos arriba en dispositivos reales.
8. **Distribución estable:** completar la verificación externa de proveedores y criterios de lanzamiento antes de declarar estable la versión.

No forman parte del alcance actual: una cuenta de LauncherLess, varios perfiles locales, biblioteca sincronizada entre equipos, perfil público, aplicación móvil, overlay dentro de los juegos, control remoto del sistema, compras automáticas, desinstalación no verificada o sincronización remota de partidas sin gestión local previa.

## 8. Criterios generales de aceptación

LauncherLess cumple su objetivo funcional cuando una persona puede:

1. Abrir la aplicación sin cuenta de LauncherLess y conservar una biblioteca local entre reinicios.
2. Añadir un juego propio o conectar una tienda compatible y entender qué datos se importarán.
3. Buscar, filtrar, ordenar, marcar favorito, ocultar y organizar juegos en colecciones.
4. Distinguir un juego de sus copias y elegir exactamente qué copia abrir, instalar, reparar o desinstalar.
5. Consultar tiempo y sesiones sin duplicados ni ceros inventados cuando faltan datos remotos.
6. Consultar logros con un estado claro de integridad, proveedor y fecha de última actualización.
7. Usar una copia de seguridad para reemplazar o combinar la biblioteca y recuperar el estado anterior si algo falla.
8. Utilizar ofertas y alertas sin abrir automáticamente una compra ni alterar la identidad del catálogo.
9. Navegar en modo consola, encontrar un juego compatible, ejecutar la acción indicada y volver a LauncherLess con la posición recuperada.
10. Entender en todo momento si una acción se ejecuta en LauncherLess, en el cliente oficial o en el navegador externo.

## 9. Fuentes del repositorio

Esta especificación resume el estado del producto documentado en `PRODUCT.md`, `README.md`, `ARCHITECTURE.md` y los planes y entregas de `docs/`, en especial conexiones, sesiones, logros, sincronización, copias de seguridad, ofertas y modo consola. Ante una diferencia, revisar primero el comportamiento del código actual y actualizar esta especificación junto con la documentación de la función afectada.
