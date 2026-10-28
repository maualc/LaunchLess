# Organización, sincronización y copias de seguridad — 0.9.0-beta.2

Este documento registra la implementación de las fases 0.9.0-alpha.1 a 0.9.0-beta.2. La biblioteca y el historial siguen siendo locales. La sincronización entre equipos no forma parte de esta entrega.

## 0.9.0-alpha.1 — Duplicados y agrupación

- El gestor de juegos muestra sugerencias por similitud de título con un umbral conservador, elimina diferencias de puntuación y mayúsculas y evita cruzar marcadores de edición como Deluxe, Remastered, VR o GOTY.
- Las sugerencias requieren confirmación. La fusión manual deja elegir el juego principal.
- Fusionar conserva el título y la portada del principal, une etiquetas y colecciones, mantiene el favorito si lo tenía cualquiera, y solo mantiene el estado oculto cuando ambos grupos estaban ocultos. Copias, sesiones y logros permanecen asociados a sus fuentes.
- Separar mueve las copias seleccionadas y sus sesiones a un juego nuevo. Evita dejar el grupo original sin copias y no permite reorganizar un juego con una sesión activa.
- No se fusiona por similitud automáticamente. Los títulos que no se reconocen pueden corregirse desde el gestor manual.

## 0.9.0-alpha.2 — Cola de sincronización

- Steam y Epic programan la biblioteca según el intervalo seleccionado (1, 4, 12 o 24 horas). Los logros de juegos añadidos o jugados en los últimos 30 días se revisan a diario; el catálogo completo se revisa semanalmente.
- La cola, la próxima ejecución, los intentos, el estado y el historial de ejecuciones quedan en SQLite. Al reiniciar, los trabajos interrumpidos vuelven a estado pendiente.
- Un trabajo de un proveedor se ejecuta de forma serial. Hasta dos proveedores pueden trabajar a la vez. Los fallos esperan al siguiente intervalo; la caducidad de sesión solicita reconexión y conserva la biblioteca anterior.
- Las importaciones manuales satisfactorias también actualizan la próxima ejecución para evitar repetir de inmediato el mismo trabajo.
- La opción de pausa se guarda localmente y aparece en el menú de la bandeja. «Sincronizar ahora» fuerza la biblioteca y los logros completos incluso si la cola está pausada. Si se activa el inicio con Windows, la app puede arrancar minimizada en la bandeja.
- GOG continúa con importación iniciada por la persona usuaria porque su sesión vive en un perfil local de WebView2. Rockstar ofrece detección local; EA y la sincronización de logros de GOG/Rockstar siguen fuera del alcance. No se guarda una sesión web para transferirla entre equipos.

## 0.9.0-alpha.3 — Ajustes locales

Se pueden personalizar tema claro/oscuro/sistema, color de acento, tamaño de portada, densidad, orden predeterminado y visibilidad de recientes, estantería y estadísticas. Se puede activar/desactivar la sincronización, cambiar el intervalo, iniciar con Windows o iniciar minimizado. Restaurar valores predeterminados actualiza las preferencias y elimina la entrada de inicio de Windows.

## 0.9.0-beta.1 — Copia y reemplazo

- `.llbackup` contiene una instantánea SQLite, el manifiesto versionado y las portadas manuales disponibles. Cada archivo declarado tiene tamaño y SHA-256.
- La validación rechaza rutas inseguras, enlaces simbólicos, entradas duplicadas, archivos no declarados, hashes incorrectos y copias mayores de 2 GB descomprimidos o de 10.000 entradas.
- La exportación elimina sesiones y claves protegidas, desconecta las cuentas en la copia y convierte las sesiones activas en interrumpidas. Las imágenes remotas no se descargan dentro del respaldo.
- Restaurar por reemplazo requiere cerrar las sesiones de juego activas, crea un respaldo automático anterior, verifica el esquema, la integridad SQLite y las claves foráneas y usa un archivo de reversión si falla el cambio.
- Las credenciales y sesiones de proveedor no se restauran. El usuario vuelve a conectar sus cuentas y verifica las rutas instaladas en ese equipo.

## 0.9.0-beta.2 — Combinar bibliotecas

La vista previa cuenta juegos nuevos, coincidentes, títulos y portadas en conflicto, grupos incompatibles y sesiones nuevas. Las coincidencias usan identidad estable y, si las bibliotecas se crearon por separado, identidad de copia (tienda e identificador del proveedor). Si una fuente apunta a varios grupos locales, la combinación se bloquea para evitar una fusión accidental.

La combinación conserva título, portada y agrupación locales; une etiquetas, colecciones y favoritos; combina copias, sesiones y progreso compatible; y usa la observación más reciente para horas remotas. Ejecutarla repetidamente con la misma copia es idempotente. Las cuentas ya conectadas en el destino mantienen sus credenciales; las cuentas importadas que no existen allí quedan desconectadas.

## Verificación y límites

La suite automatizada usa tiendas HTTP simuladas y bibliotecas SQLite temporales. La última ejecución pasa 174 comprobaciones, incluidas sugerencias de duplicados, fusión y separación, identificación entre bibliotecas distintas, reintentos de cola, importación idempotente, archivos corruptos, manifiestos repetidos y rutas Zip Slip. Compilación de escritorio y suite terminan sin advertencias ni errores.

La cola necesita que LauncherLess siga ejecutándose; salir desde «Salir» en la bandeja finaliza el proceso. La integración de GOG no se sincroniza automáticamente en segundo plano, la integración EA continúa aplazada y no hay sincronización de biblioteca entre equipos. El respaldo manual sirve como transferencia, no como servicio de sincronización.
