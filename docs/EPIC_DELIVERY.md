# Entrega del conector Epic

> Historical delivery record from 27 October 2026. Its schema numbers, checks, and package version describe that delivery and do not validate the current tree. See [`../ARCHITECTURE.md`](../ARCHITECTURE.md) for the current architecture.

Versión: **0.6.0-beta.1**, 27 de octubre de 2026. Implementación autorizada en cuatro fases, con un commit por fase. Para trabajos posteriores siguen vigentes las instrucciones de AGENTS.md.

| Fase | Versión | Código y comprobaciones |
| --- | --- | --- |
| Acceso | 0.6.0-dev.1 | `2d08439`: autorización web/código, identidad, renovación y paginación. Prueba real: 463 elementos, 459 sin instalación detectada. Flujo de dos pasos para evitar el código null sin sesión web. |
| Biblioteca | 0.6.0-alpha.1 | `af5946c`: esquema v3 con copia previa, sesión DPAPI, propiedad por cuenta, instalaciones y tarjeta Epic. Conservación verificada sobre copia de la biblioteca existente. |
| Medios y horas | 0.6.0-alpha.2 | `d6d240f`: catálogo e imágenes con caché, contador por cuenta/copia y suma Steam+Epic sin duplicación. Prueba real completa con imágenes y contadores disponibles. |
| Recuperación y distribución | 0.6.0-beta.1 | GET con reintentos y Retry-After, renovación serializada tras 401, cancelación, errores tipados, registros limitados sin secretos, estados de copia e instalador Windows. 87 comprobaciones deterministas y 9 renders WPF. |

## Comprobación real y conservación

El usuario completó el inicio de sesión oficial y pegó el código en una ventana local; no se recibió por chat. La sesión renovable quedó cifrada para el usuario Windows actual. La app adopta ese archivo una sola vez al abrirse e inicia su primera sincronización; no lo distribuye dentro del instalador.

La importación completa se ejecutó sobre una **copia temporal** de la biblioteca real:

- 463 registros de inventario; 425 juegos importables y 38 elementos de contenido excluidos.
- 4 copias Epic instaladas y 421 sin instalación detectada.
- Biblioteca previa: 70 juegos. Resultado: 488 juegos, 425 copias Epic y las 66 copias Steam conservadas.
- 418 juegos añadidos, 4 copias actualizadas y 3 vinculadas a títulos existentes.
- Medios disponibles en los 425 juegos; 46 contadores de tiempo y 379 sin contador proporcionado. Ausencia de contador no equivale a cero ni a error.
- Cero tareas fallidas de catálogo, medios u horas en esta ejecución.
- Segunda sincronización: mismo número de juegos y copias, sin juegos añadidos ni incremento artificial de horas.

Informes locales ignorados por Git: `artifacts/epic-live-validation.json` y `artifacts/epic-live-sync-validation.json`. Incluyen indicadores, fechas y cantidades. La biblioteca original se conserva hasta que el usuario abra la nueva app y se ejecute su sincronización.

## Reproducir las comprobaciones

`dotnet run --project tests/LauncherLess.Checks --configuration Release` ejecuta 87 comprobaciones sin iniciar sesión ni usar datos del usuario. HTTP simulado y bases desechables cubren paginación/cursores, tipos inválidos, permisos, límites, reintentos, renovación concurrente, cancelación, inventarios parciales, cambios de cuenta, desconexión, horas, imágenes, instalaciones y migración/rollback.

`dotnet run --project tests/LauncherLess.Checks --configuration Release -- --epic-live` abre una ventana local para una cuenta autorizada. La contraseña y el segundo factor se completan en Epic; el código se introduce en esa ventana, no en consola. La prueba comprueba lectura y renovación y guarda un informe sin identificadores ni tokens en `artifacts/epic-live-validation.json`. La sesión renovada se cifra con DPAPI para que la siguiente fase pueda adoptarla sin repetir el inicio de sesión.

El perfil de cliente del launcher y sus rutas son un contrato de compatibilidad observado en el código citado en EPIC_LIBRARY_RESEARCH.md. La integración no se presenta como una API universal de biblioteca garantizada por EOS. La prueba con una cuenta real se declara por separado de las comprobaciones simuladas.

`dotnet run --project tests/LauncherLess.Checks --configuration Release -- --epic-sync-copy` copia la base con SQLite BackupDatabase, usa la sesión autorizada y sincroniza dos veces. Comprueba idempotencia y preservación de Steam y actualiza el archivo DPAPI con la sesión renovada para evitar reutilizar un token rotado. El modo opcional `--prepare-render` conserva otra copia en `artifacts/epic-ui/library.db`, que se retira después de la revisión.

`dotnet run --project tests/LauncherLess.Checks --configuration Release -- --render-epic-ui` necesita esa copia. Renderiza la aplicación WPF con RenderTargetBitmap: Conexiones a 1440×900 y 1080×700, tema claro/oscuro, biblioteca con 488 juegos, ficha instalada/no instalada, título largo e imagen ausente. Son renders nativos contra datos de prueba, no capturas de Steam ni pruebas manuales de teclado.

## Distribución y límites

`build-installer.ps1` publica x64 autocontenido y genera `artifacts/installer/LauncherLess-Setup-0.6.0-beta.1.exe`. Mantiene el AppId previo, instalación por usuario y datos fuera del directorio de binarios. Inno solicita cerrar aplicaciones que deban actualizarse. La migración desde la base previa se comprueba sobre copia consistente y conserva organización, copias e historial; una instalación interactiva en el equipo final y la revisión manual de teclado/foco quedan para validación del usuario. La entrega no instala automáticamente ni cierra su aplicación en uso.

Logros Epic, descargas gestionadas por LauncherLess y sesiones históricas quedan fuera de estas cuatro fases.
