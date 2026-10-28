# Entrega de logros 0.7.0-dev.1

Fecha: 27 de octubre de 2026.

Actualización del 28 de octubre: véase [la validación ampliada](ACHIEVEMENTS_VALIDATION_2026-10-28.md). Tras hacer públicos los detalles de juegos, Steam devuelve progreso completo en nueve juegos de la muestra y 179 desbloqueos. Epic se ha comprobado sobre los 406 ámbitos locales, con 19 lecturas completas y sin premio platino expuesto. Los datos siguientes conservan la evidencia de la entrega inicial.

## Implementación por fase

1. Contratos: catálogo, estados por cuenta, premios e integridad independientes. Steam reconcilia IDs; Epic admite respuestas dispersas solo si el contador oficial acredita todos los desbloqueos. Un ámbito Epic sin catálogo se registra como no expuesto.
2. Persistencia: esquema v4 con respaldo previo, conservación del legado sin atribución, transacciones y rechazo de resultados de una cuenta anterior. El perfil excluye datos sin verificar.
3. Sincronización: lectura individual y cola manual, una petición de ámbito por proveedor a la vez, hasta dos proveedores simultáneos, caché de 24 horas, ejecuciones persistidas y recuperación de interrupciones. La sesión Epic se comparte con el inventario y se renueva una vez ante autenticación rechazada. Los iconos usan un cliente sin credenciales, límites y escritura atómica.
4. Interfaz: copia elegida, filtros, búsqueda, secretos protegidos, estados de lectura, fechas remotas, métricas de perfil y separación del 100 % frente al premio oficial Epic.
5. Distribución: compilación Release y generación del instalador Windows. Se conserva la etiqueta de desarrollo hasta completar las validaciones externas indicadas abajo.

## Evidencias

- 101 comprobaciones deterministas correctas: migraciones, reapertura, rollback, versiones futuras, cuentas, parciales, cancelación, secretos, Steam y respuestas dispersas Epic, además de la regresión existente.
- Render WPF real en claro/oscuro, 1080×700 y 1440×900. Capturas locales en `artifacts/achievement-ui/`.
- Consulta Epic autorizada: seis ámbitos; uno con catálogo completo de 45 logros, 15 conseguidos y cero premios; cinco ámbitos sin catálogo expuesto. No se deduce progreso de esos cinco.
- Steam real: las dos consultas de la muestra reciben HTTP 403. El adaptador sintético pasa; hace falta revisar la clave y permisos guardados en Conexiones para validar el acceso real.
- Los informes de consulta contienen contadores y categorías, sin cuentas, tokens ni respuestas privadas. Se generan en `artifacts/achievement-live-validation.json`.
- Instalador generado en `artifacts/installer/LauncherLess-Setup-0.7.0-dev.1.exe`. No se ha sustituido la instalación habitual del usuario.

## Límites de cierre

Las cinco fases tienen implementación y commits separados. La aceptación externa sigue pendiente del acceso real a Steam, de una muestra con premio platino Epic y de la actualización instalada en el entorno habitual. No se afirma cobertura para todos los títulos Epic ni para otros proveedores. Volver a ejecutar la cola conserva lo completado y reevalúa pendientes mediante la caché; no se reanuda automáticamente al abrir la app.

Comandos reproducibles: `.tools/dotnet/dotnet.exe run --project tests/LauncherLess.Checks --configuration Release`, con `-- --achievement-live` para la consulta autorizada y `-- --render-achievements` para las capturas; `build-installer.ps1` genera el paquete.
