# Instrucciones del repositorio

## Preparación para un repositorio público

- Tratar todo cambio incluido en Git como contenido que podrá ser público.
- Añadir únicamente archivos necesarios para compilar, ejecutar, mantener o documentar el producto publicado.
- Mantener `docs/` solo con archivos `RELEASE_NOTES_*.md`. No añadir planes internos, investigación, auditorías, handoffs, notas de trabajo ni prompts.
- No añadir credenciales, claves API, tokens, cookies, sesiones, certificados o claves privadas, datos personales, identificadores de cuentas reales, bases de datos, copias de seguridad ni logs locales.
- Excluir capturas, grabaciones, archivos temporales, vistas previas, datos de pruebas personales, salidas de compilación, cachés y binarios generados. Los instaladores solo se versionan si el usuario lo solicita expresamente como artefacto de distribución.
- Antes de preparar cambios, revisar `git status --short` y los diffs, incluidos los archivos nuevos. Añadir rutas explícitas y revisadas; no usar `git add .`, `git add -A` ni `git add --all`.
- Si no está claro si un archivo es necesario o apropiado para publicar, dejarlo fuera y consultarlo antes de incluirlo.

## Diálogos de la aplicación

- Todo popup o diálogo nuevo debe integrarse visualmente en LauncherLess y respetar su tema, tipografía, botones, foco y navegación por teclado. Para flujos propios de la aplicación, no usar `MessageBox` nativo de Windows.

## Logo oficial de LauncherLess

- El logo elegido por el usuario es el cohete vertical: punta y cuerpo central negros, dos formas laterales de L (azul a la izquierda y gris a la derecha) y llama negra separada abajo. No sustituirlo por el planeta ni por el cohete inclinado de las exploraciones anteriores.
- El recurso maestro es `src/LauncherLess.Desktop/Assets/Brand/launcherless-logo.svg`; el PNG transparente derivado para la aplicación es `src/LauncherLess.Desktop/Assets/Brand/launcherless-logo.png`. Mantener las proporciones y los espacios del logo al generar iconos de otros tamaños.
- El fondo y los huecos entre piezas deben tener transparencia real. Conservar un reborde blanco limpio en todas las piezas para que el cuerpo negro y la llama se vean sobre la interfaz negra. No añadir un recuadro ni un fondo blanco al logo.

## Instaladores

- Generar y guardar todos los instaladores en `artifacts/installer`, junto con sus manifiestos correspondientes.

## Publicación de instaladores en la web

- Cuando el usuario pida subir un installer/EXE de LauncherLess a la web, usar el Site público existente `LauncherLess | Descargas`, slug `launcherless-downloads`, en ChatGPT Sites. Buscarlo por nombre/slug y reutilizarlo; no crear otro Site ni guardar su ID en este repositorio.
- Tomar el ejecutable de la versión solicitada desde `artifacts/installer/LauncherLess-Setup-<version>.exe` y subirlo directamente al almacenamiento R2 del Site mediante `PUT /api/releases/<filename>`. La página actualiza la lista automáticamente y conserva las versiones anteriores.
- Mantener fuera de este repositorio el código fuente del sitio, los instaladores y los archivos de empaquetado. El código del sitio pertenece al repositorio de origen separado que administra Sites; los EXE se alojan en R2 y no requieren cambios ni commits en `LauncherLess`.
- La carga usa `Authorization: Bearer <UPLOAD_TOKEN>`, con el valor guardado como secreto en Sites. Si no hay un token disponible en la sesión, generar uno nuevo, actualizar el secreto y desplegar la versión guardada para aplicar el cambio. Pasar el token al proceso de carga solo por entrada estándar; no imprimirlo ni guardarlo en archivos locales, argumentos, notas o Git.
- Tras subir una versión, comprobar que aparece en la página pública y que su enlace devuelve el archivo esperado. Informar al usuario de la URL de descargas y de la versión subida.

## Commits

- Pedir confirmación al usuario antes de ejecutar cualquier commit. Preparar los cambios y mostrar un resumen concreto antes de solicitarla.
- No interpretar una petición de investigar, planificar o implementar como autorización para hacer commits.
- Escribir asuntos concretos y específicos en inglés que identifiquen el comportamiento o recurso cambiado y la superficie donde aparece; incluir el proveedor o flujo cuando ayude a distinguir el cambio.
- Preferir la estructura `<verbo> <elemento concreto> <superficie>` y describir un resultado observable. Por ejemplo: `Show Steam screenshots and IGDB trailer previews in Console`.
- Evitar títulos amplios que puedan describir muchos cambios, como `Improve Console game media presentation`, además de `Update app`, `Fix issues` y `Changes`. No añadir detalles accesorios que no expliquen el propósito principal.
- No usar prefijos como `feat:` o `fix:` a no ser que se pida.

## Plan reservado para la versión 1.0.0: plataformas, Conexiones e imágenes

Este plan queda aplazado al hito **1.0.0** por decisión del usuario. Consultarlo al preparar esa versión y usarlo como alcance acordado; no comenzar su implementación en versiones anteriores salvo petición expresa del usuario. Guardar el plan no autoriza su ejecución, cambios de versión, commits ni publicaciones. Al retomarlo, comprobar el estado real del código y de los servicios externos: las referencias siguientes describen la investigación inicial y no acreditan validación con cuentas reales.

### Fondo de auroras boreales (aplazado a 1.0.0)

- El usuario pidió retirar la integración de auroras de la versión actual porque el resultado no se parecía a su referencia. No volver a incluir una opción, imagen ni código de auroras en versiones anteriores a **1.0.0**, salvo petición expresa.
- Al preparar 1.0.0, retomar la idea desde cero usando como referencia la imagen del usuario: cortinas verdes y turquesas suaves sobre cielo azul muy oscuro, con horizonte ártico bajo. Revisar una vista previa dentro de Console antes de cerrar el diseño.
- El recurso generado para la integración anterior se eliminó. Si la imagen original ya no está accesible al retomar el trabajo, pedir al usuario que la vuelva a adjuntar.

### Objetivo y decisiones acordadas

- Añadir Battle.net, Xbox/Microsoft Store, itch.io y RetroAchievements; ampliar EA, Ubisoft y Rockstar; adaptar Amazon y las conexiones existentes al modelo común.
- Entregar por fases: detección y lanzamiento local primero; biblioteca de cuenta, estadísticas y logros solo después de validar cada capacidad.
- Cubrir logos de plataformas, iconos, portadas y cabeceras de juegos.
- Añadir Conexiones nativas en Console, manejables con mando y con estado y servicios compartidos con escritorio.
- Mantener el catálogo actual de Tiendas del navegador integrado. Las tiendas nuevas se abren en el navegador externo.
- RetroAchievements concede un único platino de LauncherLess por juego al completar un conjunto principal, verificado y no vacío, en Softcore o Hardcore. Mostrar el progreso Hardcore por separado y excluir conjuntos no oficiales.
- Conservar el diseño actual: Segoe UI, superficies neutras, foco visible y protagonismo de las imágenes de juegos. Mantener funcionamiento local, sin cuenta de LauncherLess ni servidor nuevo.

### Base técnica compartida

- Usar `ConnectionProviderRegistry` como catálogo común para escritorio, Console, filtros y marcas. Mantener los identificadores actuales y añadir `BattleNet`, `Xbox`, `Itch` y `RetroAchievements`.
- Distinguir biblioteca de cuenta, detección local y servicio de progreso. Una plataforma puede tener varias capacidades; cliente instalado no significa cuenta conectada, ni juego instalado significa compra o licencia vigente.
- Registrar nombre, categoría, recurso de marca, capacidades implementadas/habilitadas, destinos oficiales y disponibilidad de acciones. Señalar las funciones experimentales.
- Separar contratos internos: `IInstalledGameProvider` para instalaciones y advertencias; `IAccountLibraryProvider` para identidad e instantáneas; `IProviderArtworkSource` para imágenes de productos confirmados; `IProviderAchievementSource` para catálogo y progreso por cuenta/juego.
- Distinguir resultados completos, parciales, fuente no disponible y acceso caducado. Un fallo que devuelve una lista vacía no representa una biblioteca vacía.
- Crear un servicio común de acciones de conexión para detectar, conectar, sincronizar, cancelar, cambiar cuenta y desconectar; los eventos de escritorio y Console delegan en él.
- Reutilizar modelos actuales de cuentas, copias, trabajos e imágenes. Ampliarlos solo donde falte información necesaria.
- Identificar copias por proveedor/producto, separando cuenta e instalación. Mantener el identificador estable local al reconciliar detección e inventario remoto.
- En Xbox distinguir instalación, historial, propiedad confirmada y suscripción cuando la fuente aporte evidencia. No convertir historial en biblioteca adquirida.
- Conservar agrupación conservadora: coincidencias ambiguas generan sugerencias; remasters, entregas, variantes incompatibles y versiones de consola permanecen separados por defecto.
- Reconciliar los identificadores locales actuales de EA/Ubisoft con futuros IDs remotos mediante evidencias explícitas, no solo por título.
- Añadir migraciones consecutivas desde el esquema vigente, sin reescribir migraciones anteriores. El esquema observado durante la planificación era 20; comprobarlo al retomar.
- Persistir identidad adicional y acceso verificado, resultado/fecha de detección o sincronización, asociaciones de RetroAchievements y modalidad de logros cuando no estén ya representados, y procedencia/selección de imágenes cuando falte.
- Integrar proveedores remotos en `SyncCoordinator`, conservando cancelación, exclusión por proveedor, pausa y recuperación de red. Detección local disponible sin Internet.
- Validar primero una cuenta candidata y activar de forma atómica. Una sincronización antigua no puede publicar resultados después de un cambio de cuenta.
- Proteger secretos localmente; excluirlos de logs, backups y Git. Desconectar conserva juegos, historial, imágenes manuales y archivos instalados.

### Tarjetas de Conexiones y Console

- Mostrar diez plataformas en este orden estable: Steam, Epic, GOG, Amazon, Battle.net, Xbox, EA, Ubisoft, Rockstar e itch.io. Añadir RetroAchievements en una sección separada de logros para emulación: once tarjetas en total.
- Mantener una o dos columnas adaptables en escritorio. Mover acciones debajo del encabezado cuando el ancho no permita situarlas a la derecha; contemplar traducciones y escalado de Windows.
- Cada tarjeta muestra marca, nombre, función disponible, estado textual, cuenta si existe, recuento pertinente, última operación correcta, acción principal, opciones, progreso/cancelación y errores locales.
- Para integraciones locales: `Buscar instalados` inicialmente y `Actualizar instalaciones` después; ofrecer abrir cliente y elegir carpeta cuando proceda.
- Para cuenta: `Conectar`, `Sincronizar` o `Reconectar` según estado; opciones de cambiar cuenta, desconectar y gestionar importados.
- Para RetroAchievements: configurar/conectar y luego sincronizar logros; opciones de vincular juegos, cambiar cuenta y desconectar.
- Permitir gestionar/retirar importados también en proveedores locales. Reutilizar retirada lógica con confirmación, preservando historial y otras copias y sin borrar archivos instalados.
- Cubrir estados sin configurar, preparado para detectar, en operación, conectado, sin resultados, cliente ausente, reconexión necesaria, sin red, parcial, error recuperable y función experimental deshabilitada.
- No exigir cliente si el método de detección no lo necesita; no exigir reconexión por un fallo de red sin evidencia de fallo de autenticación. No mostrar botones de conexión ficticios.
- Añadir pantalla propia de Conexiones en Console, sustituyendo el salto actual al escritorio para consultar y operar conexiones.
- Compartir datos/acciones; navegación direccional consistente, foco visible, desplazamiento automático, confirmar sobre acción enfocada y volver cerrando primero opciones/confirmaciones.
- Restaurar foco después de diálogos y operaciones; las actualizaciones de progreso no roban foco.
- Usar diálogos de autenticación compartidos y navegador del sistema cuando el proveedor lo requiera. Introducir claves en controles protegidos sin historiales; conservar alternativa de escritorio cuando una autenticación lo necesite.

### Logos y arte de juegos

- Empaquetar logos con la aplicación; no descargarlos en ejecución ni generar marcas con IA. Conservar proporciones, contraste y recursos existentes válidos.
- Battle.net: recurso verificable de Simple Icons o marca oficial apropiada. itch.io: kit oficial con variantes negra/blanca. RetroAchievements: recurso verificable de Simple Icons o del proyecto oficial.
- Xbox: obtener recurso oficial con condiciones aplicables a la aplicación; si no se confirma, usar nombre `Xbox` y símbolo genérico de mando. La guía de fansites no se considera autorización general para distribuir el logo en esta aplicación.
- Sustituir la excepción específica de Amazon por un componente común que admita geometría sencilla, PNG transparente, variantes de tema y respaldo textual accesible.
- El conversor observado solo interpreta trazados SVG sencillos. Normalizar SVG con transformaciones/máscaras o convertirlos a PNG durante preparación; no añadir un intérprete SVG general para estos recursos.
- Documentar fuente, versión/fecha y atribuciones en `Assets/Connections/README.md`; incluir únicamente recursos usados. La licencia de Simple Icons no sustituye las condiciones de cada marca.
- Generalizar `GameArtworkResolver` para todos los proveedores. Prioridad: selección manual; metadatos seleccionados explícitamente; imagen del producto confirmado; imagen de otra copia ya agrupada del mismo juego; respaldo local con título/iniciales.
- Obtener imágenes de catálogos/metadatos del proveedor o reutilizar IGDB cuando el usuario ya lo tenga configurado. No exigir nuevas claves ni hacer scraping de buscadores. Mostrar selección manual ante candidatos ambiguos.
- Distinguir portada vertical, cabecera e icono. No estirar portadas como cabeceras; usar composición neutra cuando falte panorámica.
- Canalizar descargas por `MetadataImageStore`, manteniendo validación/límites, carga diferida, cancelación y caché ante fallos. Imágenes de bibliotecas reales permanecen en datos locales, fuera de Git.

### Fases de implementación

**A. Base común y presentación**

- Ampliar registro, contratos, estados y servicio de acciones; adaptar las siete tarjetas existentes y añadir las cuatro nuevas con capacidades reales.
- Implementar Conexiones en Console, recursos de marca y resolución general de imágenes; corregir textos que confundan detección local con cuenta.
- Aceptación: once tarjetas reconocibles y operables en ambas interfaces, con capacidades pendientes explicadas y sin acciones engañosas.

**B. Battle.net local**

- Leer registro de Windows y complementar con `%ProgramData%/Battle.net/Agent/product.db`, resolviendo ProgramData desde Windows sin asumir unidad C. Lecturas limitadas y tolerantes a bloqueo/corrupción.
- Mantener catálogo de productos, variantes y ejecutables; excluir componentes de agente/cliente. Distinguir Classic/retail; excluir betas/pruebas por defecto y permitir incluirlas expresamente.
- Verificar instalación antes de ofrecer jugar. Lanzar mediante Battle.net cuando autenticación/DRM lo requieran; delegar instalación/actualización al cliente.
- Registrar horas solo al observar el proceso del juego. Aceptación: detección repetible sin duplicados, variantes correctas y ninguna sesión por abrir solo el cliente.

**C. Xbox local y mejoras de EA, Ubisoft y Rockstar**

- Xbox: enumerar aplicaciones del usuario mediante Windows; importar solo juegos con evidencia de clasificación/manifiesto, no todas las aplicaciones.
- Activar juegos empaquetados mediante identidad de paquete/aplicación. Añadir juegos Win32 de Xbox cuando sus manifiestos permitan identificarlos; no cambiar permisos de WindowsApps.
- Delegar instalación/mantenimiento a Xbox/Store. Registrar sesiones solo si se observa el juego y explicar limitaciones cuando no sea posible.
- EA/Ubisoft/Rockstar: mejorar detección de clientes en rutas personalizadas, evitar falsos positivos por editor, conservar exclusión de instalaciones de otras tiendas y verificar rutas/ejecutables.
- Añadir recuentos y detección por tarjeta, imágenes comunes y desinstalación solo con mecanismo nativo verificado.
- Aceptación: cada tarjeta detecta sus juegos; actualizar no altera otras plataformas ni convierte instalaciones en compras.

**D. itch.io**

- Detectar herramientas oficiales y comprobar compatibilidad. Consultar instalaciones mediante Butler sin modificar la base del cliente.
- Importar juegos de Windows, excluyendo herramientas y otros contenidos. Distinguir juego, instalación y variante; obtener imágenes del producto.
- Lanzar mediante `itch-setup --run-game` cuando esté disponible, conservando configuración del cliente.
- Incorporar biblioteca de cuenta tras validar acceso soportado; no importar todas las colecciones gratuitas como adquisiciones.
- Primera entrega dependiente del cliente instalado; no añadir un motor nuevo de descargas gestionadas por LauncherLess.

**E. RetroAchievements**

- Configurar usuario y clave API protegida; validar acceso antes de activar cuenta.
- Vincular juegos emulados existentes con selección explícita de sistema/juego; no crear copias ficticias de tienda ni interpretar historial como propiedad.
- Añadir identificación automática con algoritmos compatibles de rcheevos, sin asumir MD5 genérico; conservar vinculación manual para formatos/sistemas no soportados.
- Consultar conjuntos principales, imágenes, progreso y desbloqueos; separar Softcore/Hardcore y mostrar frescura/fechas. Aplicar la regla de platino acordada.
- Sincronizar a petición, al abrir Logros con datos caducados y mediante la programación existente. El emulador genera desbloqueos; LauncherLess los consulta.

**F. Bibliotecas de cuenta y datos remotos**

- Orden: Battle.net, Xbox, EA, Ubisoft y Rockstar. Publicar por proveedor sin bloquear integraciones locales ya terminadas.
- Antes de desarrollar cada conexión, verificar identidad, autenticación reproducible/MFA, enumeración/paginación, IDs estables/reconciliación local, renovación/caducidad/cambio de cuenta, semántica de biblioteca/historial/suscripción y fuentes concretas de horas/logros.
- Battle.net dispone de una referencia de compatibilidad mediante sesión web y endpoints `games-and-subs`/`classic-games`; validarla contra el servicio real. OAuth por sí solo no acredita una biblioteca universal.
- Si se verifican requisitos, activar el adaptador. Si solo funciona biblioteca, publicar biblioteca sin inventar horas/logros. Si solo existe historial, etiquetarlo como historial.
- Si no se valida el acceso, mantener integración local y capacidad remota deshabilitada con límite documentado. No recurrir a lectura de memoria, contraseñas guardadas ni suplantación de dispositivos.

### Pruebas y criterios de cierre

- Ampliar `LauncherLess.Checks` con grupos invocables para proveedores locales, conexiones, imágenes y RetroAchievements.
- Probar detección repetida, rutas personalizadas, archivos ausentes/bloqueados/corruptos/excesivos, productos desconocidos, componentes del cliente, variantes y juegos de otras tiendas.
- Probar agrupación ambigua, reconciliación, lanzamiento sin atribuir horas al cliente, resultados remotos parciales, cambio de cuenta durante sincronización y desconexión sin pérdida de historial/archivos.
- Probar imágenes ausentes/corruptas, prioridad manual, caché sin red y navegación de tarjetas con teclado/mando.
- Probar RetroAchievements con conjuntos vacíos/incompletos, Softcore completo, Hardcore completo, datos caducados y ausencia de doble platino.
- Probar migraciones desde versión anterior conservando copias, organización, imágenes y sesiones. Usar fixtures sintéticas/anonimizadas; no versionar respuestas de cuentas reales.
- Revisar visualmente escritorio y Console en una pasada conjunta y otra de confirmación tras corregir: oscuro/claro, ventana mínima, 1440x900/pantalla grande, escalado 100/150/200 %, español/inglés, textos largos/errores/bibliotecas grandes.
- Validar cancelación/caducidad/MFA, una muestra de lanzamientos reales por proveedor, reinicio tras operaciones y uso sin red. Separar evidencia de compilación, checks y cuentas reales; ninguna sustituye a otra.
- Publicar capacidades completas por fases. Actualizar README/arquitectura y añadir notas de versión solo para lo entregado; conservar atribuciones. No guardar este plan en docs/ ni añadir capturas, cachés, datos personales o artefactos generados a Git.
- Terminado: once tarjetas útiles en escritorio/Console; acciones respaldadas por capacidades; marcas trazables e imágenes correctas; fallos sin pérdida de datos; progreso/platino de RetroAchievements según lo acordado; cada capacidad remota validada o explícitamente deshabilitada; compilación y checks relevantes correctos y límites comunicados.

### Referencias técnicas para revalidar al retomar

- Battle.net local: https://github.com/JosefNemec/PlayniteExtensions/blob/master/source/Libraries/BattleNetLibrary/BattleNetLibrary.cs
- Battle.net cuenta: https://github.com/JosefNemec/PlayniteExtensions/blob/master/source/Libraries/BattleNetLibrary/Services/BattleNetAccountClient.cs
- Xbox: https://github.com/JosefNemec/PlayniteExtensions/blob/master/source/Libraries/XboxLibrary/XboxLibrary.cs
- Butler: https://itch.io/docs/butler/launcher-integration.html
- Lanzamiento itch.io: https://itch.io/docs/itch/integrating/protocol-urls.html
- Marca itch.io: https://itch.io/press-kit
- Simple Icons: https://github.com/simple-icons/simple-icons
- Marca Xbox (alcance limitado a fansites): https://www.xbox.com/en-US/legal/fansiteguidelines
- API RetroAchievements: https://api-docs.retroachievements.org/
- Identificación de juegos RetroAchievements: https://docs.retroachievements.org/developer-docs/game-identification.html
