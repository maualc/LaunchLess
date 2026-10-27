# Entrega del conector Epic

Implementación autorizada en cuatro fases, con un commit por fase. La autorización de estos cuatro commits fue explícita; para trabajos futuros siguen vigentes las instrucciones de AGENTS.md.

| Fase | Versión | Código y comprobaciones |
| --- | --- | --- |
| Acceso | 0.6.0-dev.1 | Cliente HTTP, autorización web/código, cuenta, renovación y paginación. Comprobación real completada: 463 elementos, 459 no instalados; autorización y renovación correctas. El flujo se aclaró en dos pasos (iniciar sesión y obtener código) tras observar una respuesta null sin sesión web. |
| Biblioteca | 0.6.0-alpha.1 | Esquema v3 con copia previa y migraciones ordenadas; cuentas, sesión DPAPI, propiedad por cuenta, conciliación de instalaciones y tarjeta Epic en Conexiones. 38 comprobaciones simuladas y de SQLite correctas; cuenta real pendiente. |
| Medios y horas | 0.6.0-alpha.2 | Catálogo e imágenes con caché, tamaño y formato comprobados; contador por cuenta/copia, suma Steam+Epic sin duplicación y conservación ante fallos. 56 comprobaciones correctas. Importación real completa sobre copia temporal en curso. |
| Recuperación y distribución | 0.6.0-beta.1 | Pendiente |

## Reproducir las comprobaciones

`dotnet run --project tests/LauncherLess.Checks --configuration Release` ejecuta las comprobaciones sin iniciar sesión ni usar la biblioteca del usuario. El proyecto usa el mismo cliente y almacenamiento de la aplicación, con HTTP simulado y bases temporales.

`dotnet run --project tests/LauncherLess.Checks --configuration Release -- --epic-live` abre una ventana local para una cuenta autorizada. La contraseña y el segundo factor se completan en Epic; el código se introduce en esa ventana, no en consola. La prueba comprueba lectura y renovación y guarda un informe sin identificadores ni tokens en `artifacts/epic-live-validation.json`. La sesión renovada se cifra con DPAPI para que la siguiente fase pueda adoptarla sin repetir el inicio de sesión.

El perfil de cliente del launcher y sus rutas son un contrato de compatibilidad observado en el código citado en EPIC_LIBRARY_RESEARCH.md. La integración no se presenta como una API universal de biblioteca garantizada por EOS. La prueba con una cuenta real se declara por separado de las comprobaciones simuladas.
