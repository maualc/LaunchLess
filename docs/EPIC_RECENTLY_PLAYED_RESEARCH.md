# Juegos recientes de Epic: investigación y propuesta

Investigación realizada el 3 de noviembre de 2026. Alcance: revisión del código y lectura selectiva de la configuración local; no se modificaron la configuración de Epic ni la biblioteca del usuario.

## Evidencia local confirmada

En este equipo existe:

`%LOCALAPPDATA%\EpicGamesLauncher\Saved\Config\WindowsEditor\GameUserSettings.ini`

Contiene secciones `[<EpicAccountId>_Launcher]`, con claves repetidas `LastPlayedGame`. El formato observado es:

```ini
[<EpicAccountId>_Launcher]
LastPlayedGame=<namespace>:<catalogItemId>:<appName>,2026-11-03T19:24:13.563Z
```

Se observaron entradas de Fortnite y de otra aplicación, con fechas distintas y varias cuentas. La fecha pertenece a cada entrada; no hay que usar la fecha de modificación del archivo. Los identificadores de cuenta reales se omiten de este documento.

También conviene soportar `Saved\Config\Windows\GameUserSettings.ini`, usado por otras versiones del launcher. La lectura local confirma una fuente utilizable para recientes, pero no demuestra que el servidor conserve o sincronice todo ese historial. Tampoco demuestra que estas entradas sean un historial exhaustivo de partidas completadas: deben tratarse como últimas ejecuciones registradas por el launcher.

## Causa en LauncherLess

- `EpicApiClient.Catalog.cs:GetPlaytimeAsync` lee exclusivamente `artifactId` y `totalTime` del servicio remoto. Su contrato devuelve segundos, sin fecha de última partida.
- `EpicLibrarySyncService.cs` y `LibraryStore.EpicMedia.cs` importan horas, no fechas locales del launcher.
- `LibraryStore.RecordEpicLaunchAsync` registra una fecha al lanzar desde LauncherLess. No recupera ejecuciones previas efectuadas desde Epic.
- Las consultas compartidas de biblioteca y perfil ya toman el máximo entre `PlaySessions.StartedAtUtc` y `GameCopies.LastPlayedAtUtc`, independientemente de la tienda. El orden reciente ya es común para Steam y Epic.
- `MainViewModel` construye `LibraryRecentlyPlayed` a partir de fechas no nulas y limita la lista a seis juegos; el perfil también limita sus recientes a seis. El número de tarjetas visibles no equivale a un total histórico.
- Existe `GameCopyOwnership.LastPlayedAtUtc`, adecuado para separar cuentas. La actualización de horas del snapshot Epic no restaura actualmente ese campo en `GameCopies`; debe corregirse al incorporar recientes para evitar arrastrar fechas entre cuentas.

## Implementación

1. `EpicRecentGamesReader` busca `WindowsEditor` y `Windows`, y lee solo la sección `<EpicAccountId>_Launcher` de la cuenta conectada. Procesa claves repetidas sin alterar los INI y tolera archivos ausentes o temporalmente inaccesibles.
2. Cada entrada se valida como `namespace/catalogItemId/appName` con fecha ISO 8601. Las fechas futuras más allá de cinco minutos y los valores no válidos se ignoran; fechas duplicadas se reducen a la más nueva.
3. `LibraryStore.ApplyEpicRecentGamesAsync` resuelve la identidad completa contra una copia Epic presente y no ambigua de esa cuenta. No empareja por título ni crea fichas desde entradas desconocidas. Guarda solo fechas más nuevas en `GameCopyOwnership.LastPlayedAtUtc` y actualiza la columna de biblioteca compartida `GameCopies.LastPlayedAtUtc`.
4. Al activar o sincronizar una cuenta Epic, se proyectan sus fechas en `GameCopies` y se limpian las proyecciones de la cuenta anterior antes de aplicar su snapshot. `RecordEpicLaunchAsync` también actualiza la fecha por cuenta cuando existe una cuenta activa. No se necesita una migración: ambas columnas existen.
5. La lectura ocurre al cargar LauncherLess, tras una sincronización Epic y al volver a enfocar la ventana, fuera del hilo de UI. El importador evita trabajo solapado y solo provoca una recarga visual cuando encuentra una fecha nueva. No usa polling ni un watcher continuo.
6. La biblioteca, las tarjetas de recientes y el perfil usan la ordenación existente basada en la última fecha de las copias y sesiones. Las copias Steam y Epic fusionadas siguen generando una única ficha. La lista visual mantiene su límite de seis.
7. La fecha importada no crea sesiones ni cambia las horas o la actividad. No se usa tiempo total, instalación o modificación de archivos como sustituto de una fecha de última ejecución.

Las columnas necesarias ya existen; para esta primera versión no se necesita una migración. Las fechas recuperadas deben persistir aunque Epic elimine una entrada de su lista corta. No usar `totalTime`, fecha de instalación, actualización de archivos o sincronización como sustitutos de una última partida desconocida.

## Validación

- La compilación Release del proyecto de escritorio se completó con cero advertencias y cero errores.
- No se ejecutaron pruebas automatizadas. Quedan como verificaciones recomendadas los fixtures con claves repetidas, dos rutas, múltiples cuentas, fechas inválidas, identidad ambigua, cambio de cuenta e importación repetida; así como confirmar en UI que horas, sesiones y actividad no cambian.

## Fuentes y límites

La prueba principal es el archivo local de este equipo y los puntos de código indicados arriba. La ubicación `WindowsEditor` y las entradas con fecha se verificaron directamente; no se asume que todas las versiones de Epic usen el mismo formato. La implementación depende de que Epic conserve la sección cuyo sufijo corresponde al ID de la cuenta autenticada.

Epic documenta la visualización de horas acumuladas en su [ayuda de tiempo jugado](https://www.epicgames.com/help/c-32735058/c-36403860/a10319123?lang=en-US), pero esa página no establece un contrato público para fechas de última ejecución. El [cliente de Legendary](https://github.com/legendary-gl/legendary/blob/master/legendary/api/egs.py) es una referencia de integración con servicios Epic; no sustituye la validación de un eventual campo remoto de última partida. Esa vía remota queda pendiente de confirmar y no es necesaria para aprovechar las entradas locales ya verificadas.
