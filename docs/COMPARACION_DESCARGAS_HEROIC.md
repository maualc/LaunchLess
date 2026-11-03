# Descargas Epic: comparación con Heroic

Revisión: 2 de noviembre de 2026. Fuente: Heroic Games Launcher, commit `509a34feea8541b73c928e289f2cf262d432db4a`. Inspección del código fuente; Heroic no se ejecutó con cuentas reales durante esta revisión.

## Qué hace Heroic

| Etapa | Implementación observada | Aplicación a LauncherLess |
|---|---|---|
| Autenticación | `LegendaryUser.login` delega `auth --code` al motor y comprueba su resultado; el perfil usa `user.json`. | Nuestra integración comparte la sesión Epic existente. La carpeta y `user.json` deben coincidir con la configuración del proceso; ya se centralizan en `DownloadEngineProfilePaths` y se verificaron offline con un perfil ficticio. Compartir sesión no equivale al flujo de autenticación de Heroic. |
| Preparación | `getInstallInfo` ejecuta `info <app> --json --platform <platform>`, exige manifiesto y mantiene caché. | Se implementa lectura de `manifest.download_size` y `manifest.disk_size`. Una respuesta incompleta o inválida sigue siendo desconocida; no se inventan ceros. La consulta se ejecuta al abrir la preparación de Epic. |
| Disco | El diálogo consulta espacio en el destino y lo compara con `disk_size`. | Instalaciones nuevas comprueban tamaño instalado en el diálogo y antes de encolar. Transferencia, instalación y requisito temporal siguen siendo conceptos distintos; Legendary conserva la comprobación definitiva de actualizaciones y reanudaciones. |
| Instalación | `install <app> --platform ... --base-path ... --skip-dlcs -y`, con selección SDL o `--skip-sdl`; recibe salida incremental y crea log de instalación. | Los argumentos básicos coinciden. LauncherLess además fija `--game-folder` y protege la identidad de cuenta/copia y la propiedad de archivos. Se mantiene un resumen acotado y saneado de fallos, no un log completo con credenciales. |
| Fallos | Propaga el resultado del runner y distingue error y aborto. | Se elimina la suposición de que cualquier salida no cero exige revisar la cuenta; el mensaje de falta de disco se presenta explícitamente. |
| Cola | Elimina elementos por identidad y actualiza la colección de cola. | Se sustituye la falsa tarea con estado `Removed` por un evento `JobRemoved(id)`. El codec convertía aquel estado desconocido a `NeedsReview`, creando la fila vacía y el posterior «trabajo no encontrado». |

Fuentes fijadas al commit revisado:

- [Autenticación](https://github.com/Heroic-Games-Launcher/HeroicGamesLauncher/blob/509a34feea8541b73c928e289f2cf262d432db4a/src/backend/storeManagers/legendary/user.ts)
- [Rutas del perfil](https://github.com/Heroic-Games-Launcher/HeroicGamesLauncher/blob/509a34feea8541b73c928e289f2cf262d432db4a/src/backend/storeManagers/legendary/constants.ts)
- [Consulta del manifiesto](https://github.com/Heroic-Games-Launcher/HeroicGamesLauncher/blob/509a34feea8541b73c928e289f2cf262d432db4a/src/backend/storeManagers/legendary/library.ts)
- [Instalación y resultado del motor](https://github.com/Heroic-Games-Launcher/HeroicGamesLauncher/blob/509a34feea8541b73c928e289f2cf262d432db4a/src/backend/storeManagers/legendary/games.ts)
- [Diálogo, tamaños y espacio](https://github.com/Heroic-Games-Launcher/HeroicGamesLauncher/blob/509a34feea8541b73c928e289f2cf262d432db4a/src/frontend/screens/Library/components/InstallModal/DownloadDialog/index.tsx)
- [Cola](https://github.com/Heroic-Games-Launcher/HeroicGamesLauncher/blob/509a34feea8541b73c928e289f2cf262d432db4a/src/backend/downloadmanager/downloadqueue.ts)

## Incidencia confirmada y evidencia

Tras corregir el perfil, Rocket League supera la lectura de credenciales y Legendary termina por `Not enough available disk space! 39.39 GiB < 41.22 GiB`. Faltaban aproximadamente 1,83 GiB en ese intento; el espacio libre y el requisito pueden cambiar. No se debe omitir la comprobación con `--ignore-free-space`. El usuario necesita liberar espacio o elegir otro volumen para la instalación.

`dotnet run --project tests/LauncherLess.Checks --configuration Release -- --download-contracts` pasa 13 comprobaciones: separación de transferencia/instalación; ausencia de requisito temporal inventado; cero explícito; JSON inválido, incompleto, negativo o desbordado; eliminación por ID sin publicar una tarea vacía y conservación de archivos. Usa base temporal y no contacta Epic.

Pendiente de aceptación real: abrir la preparación con la cuenta del usuario y comprobar el tamaño recibido, instalar en un volumen con espacio suficiente, reanudar, actualizar y recorrer la UI en ambos idiomas. La prueba focal no sustituye la suite completa ni cierra LL-20/21/22.
