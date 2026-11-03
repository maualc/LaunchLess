# Plan de mejora de descargas: interfaz, espacio, errores, prioridades y velocidad

Fecha: 2 de noviembre de 2026. Estado: implementación aplicada; aceptación de descargas reales Epic/GOG y cierre integral pendientes.

## 1. Resultado solicitado y alcance acordado

El usuario debe entender cuánto descargará, cuánto ocupará el juego, si cabe en el destino, qué está haciendo la aplicación y cómo resolver un bloqueo. Los errores principales deben ser frases como «Espacio insuficiente». El usuario ha elegido incluir prioridades y límites de velocidad en la primera entrega, además de claridad y recuperación.

Superficies: preparación de instalación/actualización/reparación; página Descargas; detalles de un trabajo; acciones equivalentes del modo consola. Plataforma: Windows 10/11, WPF, .NET 10, SQLite. Modo de uso: operar una cola de juegos; conservar Segoe UI, pinceles dinámicos, temas y estilo de controles actuales. La composición se adapta a ventanas Windows y escalado de pantalla.

El usuario ha solicitado implementar este plan. Conservar los cambios previos y los archivos ajenos sin seguimiento. El plan de auditoría y `COMPARACION_DESCARGAS_HEROIC.md` siguen siendo contexto. No crear commits sin la confirmación expresa requerida por las instrucciones del repositorio.

### Estado de implementación

| Unidad | Estado y evidencia |
|---|---|
| D00 | Inspección de Legendary, gogdl y Heroic registrada en `COMPARACION_DESCARGAS_HEROIC.md`. No se encontró un límite nativo utilizable en los contratos revisados. |
| D01 | Implementado: clasificador de fallos, diagnóstico saneado y opcional, migración aditiva y mensajes en inglés/español. |
| D02 | Implementado: evaluación compartida de espacio, consulta de volumen de Windows, validación de carpeta y resumen previo a encolar. |
| D03 | Implementado: cola renovada, fases, progreso/velocidad basados en datos observados, ETA solo con datos válidos y evento de eliminación conservado. |
| D04 | Implementado: prioridades, reordenación, «Siguiente», pausa global y persistencia. |
| D05 | Implementado con una decisión distinta a la alternativa de modificar/forkear motores: proxy HTTP loopback con presupuesto compartido, túneles HTTPS CONNECT sin interceptar TLS, conexión con el proxy del sistema y actualización de tasa en ejecución. El smoke check envió 512 KiB con el ajuste de 256 KiB/s y comprobó una duración mínima de 750 ms, compatible con la ráfaga inicial de hasta 256 KiB. Falta medir la tasa sostenida y aceptar descargas reales Epic/GOG. |
| D06 | Implementado en escritorio y Console: controles de prioridad, pausa, límites rápidos/personalizados, resumen de errores y detalles técnicos. |
| D07 | Parcial: migraciones y comprobaciones focales pasan; `DownloadsView` carga en inglés y español y la ventana principal la presenta sin errores de binding. El smoke check de arranque termina después en un fixture GOG que no tiene recibo verificable. La suite completa se detiene en una aserción de reconciliación de biblioteca Epic, fuera de las rutas de descargas. El instalador 0.11.7 y su manifiesto SHA-256 están generados. Falta aceptación visual y con instalaciones reales Epic/GOG. |

La prueba local del limitador es solo un smoke check, no una medición sostenida durante 60 segundos. Tampoco demuestra que cada versión distribuida de Legendary/gogdl respete las variables proxy en todos sus flujos. El límite se aplica al tráfico transportado por el proxy; no se han ejecutado instalaciones con cuentas reales en esta validación.

### Primera entrega completa

1. Preparación con tamaños, destino, espacio y estado de comprobación claros.
2. Cola legible con progreso por fase, resumen y acciones coherentes.
3. Errores tipados, breves, con recuperación y diagnóstico opcional.
4. Prioridades persistentes y orden explícito de ejecución.
5. Límite global real de velocidad para las descargas de juegos Epic y GOG.
6. Compatibilidad con trabajos existentes, restauraciones, cuentas y recibos de instalación.

Conservar un único trabajo activo inicialmente. Descargas paralelas, programación horaria, migración automática de instalaciones y traslado de parciales quedan como ampliaciones posteriores; no son requisitos para prioridades y limitación de velocidad.

## 2. Diagnóstico del estado actual

| Evidencia del código actual | Consecuencia para el usuario | Cambio requerido |
|---|---|---|
| `DownloadSetupWindow` mezcla tamaños y notas técnicas en un bloque de texto; ventana fija de 620×560. | Información difícil de comparar y posible recorte con traducciones o escalado. | Resumen alineado de magnitudes, alerta de espacio y contenido desplazable con acciones visibles. |
| `DownloadSizeEstimate` ya distingue transferencia, instalación y requisito libre, pero los datos no se presentan como una decisión clara. | El usuario descubre la falta de espacio al fallar el motor. | Evaluación común de almacenamiento y feedback antes de añadir a la cola. |
| Se ha añadido consulta de manifiesto Epic, pero los tamaños son estimaciones y las actualizaciones pueden reutilizar archivos. | Confundir tamaño final con espacio adicional produce falsos bloqueos. | Reglas específicas para instalación nueva, actualización, reparación y reanudación. |
| `ErrorMessage` combina texto de usuario con salida técnica. | La página muestra trazas largas y recomendaciones genéricas. | Código/argumentos de error separados del diagnóstico y traducción al presentar. |
| `ProgressParser` interpreta porcentajes y `BytesDownloaded` puede derivarse de porcentaje × total. | Un porcentaje de análisis o verificación puede parecer transferencia real. | Parsers por motor y fase; bytes observados y estimados separados. |
| El worker elige `Queued` por `CreatedAtUtc`; no hay prioridad ni límite de tasa. | El usuario no controla qué sigue ni el consumo de red. | Planificador persistente y control real de ancho de banda. |
| Se corrigió la señal de eliminación con `JobRemoved(id)`. | Evita la fila ficticia «requiere revisión» tras quitar un trabajo. | Mantener el contrato y cubrir también callbacks tardíos y reconstrucción de VM. |

El caso Rocket League mostró 39,39 GiB libres frente a un requisito del motor de 41,22 GiB. Son datos de aquel intento, no valores fijos del juego. La UI debe poder mostrar «Faltan 1,83 GiB» sin exigir interpretar el log.

## 3. Preparar una descarga

### Orden de la información

1. Juego, tienda y acción: «Instalar Rocket League».
2. Destino: unidad con nombre, carpeta y botón «Cambiar ubicación».
3. Resumen de tamaños y espacio.
4. Idioma/componentes solamente cuando el motor los admite y están verificados.
5. Prioridad y resumen del límite global de velocidad.
6. Acción «Añadir a la cola» o «Instalar» cuando la cola esté vacía.

Ejemplo esquemático del caso observado; el tamaño de transferencia no se deduce del error:

```text
Instalar Rocket League                                  Epic

Destino         Disco local (C:)     [Cambiar ubicación]
                C:\…\Games\LauncherLess

Descarga por internet                         Calculando…
Tamaño instalado estimado                      41,22 GiB
Espacio disponible                             39,39 GiB

⚠ Espacio insuficiente
  Faltan al menos 1,83 GiB en C:.
  [Cambiar ubicación]  [Volver a comprobar]

Prioridad        Normal ▾
Velocidad        Sin límite                    [Configurar]

                                      [Cancelar] [Instalar]
                                                  deshabilitado
```

Con espacio suficiente, mostrar «Quedarán aproximadamente X GiB» solo si se conoce un cálculo válido. Mostrar «Espacio adicional temporal: no disponible» en detalles cuando el motor no lo informa; no inventar una reserva arbitraria. Una barra de almacenamiento puede acompañar las cifras, con segmentos etiquetados para espacio usado, instalación prevista y espacio restante. La información debe seguir siendo comprensible sin color.

### Estados y reglas

- `Loading`: «Consultando tamaño…»; acciones de instalación deshabilitadas, Cancelar disponible. Consultar manifiesto y volumen de forma asíncrona con cancelación y revisión de petición; descartar respuestas de idioma/destino anteriores.
- `Ready`: mostrar datos y permitir encolar. Conservar el mismo resumen al modificar prioridad.
- `InsufficientSpace`: alerta dentro del diálogo, diferencia en bytes formateada, destino identificado y acción de cambio de unidad. Deshabilitar instalación. No depender de un MessageBox después del clic.
- `UnknownSize`: «El tamaño no está disponible». Ofrecer «Volver a consultar» y «Añadir sin estimación» si cuenta, identidad y destino son válidos. Explicar que se comprobará antes de instalar. No usar cero ni bloquear indefinidamente.
- `UnavailableVolume` / `NoWriteAccess`: mensaje y acción concreta. Validar escritura mediante un archivo temporal propio en el destino autorizado y retirarlo; comprobar tanto rutas existentes como nuevas sin tocar archivos de usuario.
- `AccountRequired`: «Conecta tu cuenta de Epic/GOG»; suspender la operación hasta verificar la cuenta propietaria. La estimación no autentica la propiedad por sí sola.
- Resultado obsoleto: refrescar al cambiar destino/idioma/componentes/operación y justo antes de encolar. Revalidar al iniciar el worker. Guardar fecha, origen y selección de cada estimación.

El diálogo podrá redimensionarse y tendrá contenido desplazable. Su pie permanece accesible al 200 % de escala; no ampliar simplemente una ventana fija que siga recortando textos.

## 4. Reglas de tamaños y almacenamiento

| Dato | Definición y presentación |
|---|---|
| Transferencia | Bytes que se prevé obtener por red. Etiqueta «Descarga por internet». No es el tamaño instalado. |
| Tamaño instalado | Huella final de la selección. «Tamaño instalado estimado» si procede de manifiesto sin prueba de la operación concreta. |
| Espacio adicional requerido | Bytes libres adicionales necesarios ahora, incluyendo temporal si el motor lo proporciona. No incluye de nuevo los archivos ya presentes. |
| Disponible | Espacio consultado en el volumen real del destino, no en la unidad de la app ni en una ruta derivada solo de la letra. |
| Faltante | `max(0, requisitoAdicional - disponible)` cuando el requisito existe. Si solo hay un límite inferior fiable, presentar «Faltan al menos…». |
| Espacio posterior | Estimación válida para instalación nueva y destino vacío. No restar el tamaño completo en una reparación o reanudación. |

Crear una política única `DownloadStoragePolicy` que reciba operación, estimación, volumen, archivos verificados y estado del destino. Entregar `Ready`, `Insufficient`, `Unknown` o `Unavailable`, cifras y motivo. Diálogo, encolado, worker y Console consumen ese resultado; la presentación no repite las reglas.

- Instalación nueva en carpeta vacía: el tamaño instalado del manifiesto sirve de límite inferior; si no cabe, bloquear. Si cabe y el temporal es desconocido, no afirmar garantía; Legendary/gogdl conserva su comprobación definitiva.
- Actualización/reparación: usar el requisito incremental del motor cuando exista. La huella final no se compara directamente con el espacio libre como si no hubiera instalación previa.
- Reanudación: descontar únicamente contenido reutilizable verificado por el motor. No usar `porcentaje × tamaño` ni la suma indiscriminada de archivos como prueba de contenido válido.
- Identificar volúmenes montados y destinos con enlaces mediante API Windows y resolución controlada. Un disco montado en una carpeta puede diferir de la raíz de la ruta. Tratar UNC/desconexión explícitamente; nunca asumir que una consulta fallida equivale a cero.
- Mantener bytes como `Int64` no negativos. `null` significa desconocido; cero confirmado es un valor real. Las fuentes inválidas no sobrescriben una observación válida sin marcar su antigüedad.
- Usar B, KiB, MiB, GiB y TiB con base 1024; velocidad MiB/s. Actualmente se usan divisiones binarias con etiquetas GB/MB: corregirlo en un formateador compartido. Cultura regional para números, sin alterar los códigos persistidos.
- Mostrar demanda de trabajos pendientes por unidad como previsión, no como reserva del sistema. No descontar dos veces lo que ya ocupa disco; los datos desconocidos impiden afirmar que «toda la cola cabe».

## 5. Página Descargas

Sustituir la tabla densa con diagnóstico completo por una lista de filas amplias que compartan jerarquía y controles. Utilizar las superficies y separadores actuales; no añadir paneles decorativos repetidos.

### Cabecera

«Descargas», resumen «1 activa · 2 en cola · 1 necesita atención», indicador «Límite: 10 MiB/s» y acceso a ajustes. Conexiones Epic/GOG en un menú «Cuentas», con estado y acción contextual; no ocupar la cabecera permanentemente con controles de GOG mientras se descarga Epic.

### Grupos y orden

1. En curso: trabajo activo, siempre visible primero.
2. Necesitan atención: fallos o cuenta/revisión pendientes, sin avance automático de estos trabajos.
3. En cola: posición y prioridad; orden idéntico al del planificador.
4. Historial: completadas/canceladas, plegable, con limpieza de historial explícita que no elimine juegos.

Cada trabajo muestra juego + tienda + operación, fase/estado, progreso, bytes reales, velocidad, tiempo estimado y destino resumido. Elegir una acción primaria por estado; las acciones secundarias van en menú. Un error visible ocupa como máximo título y explicación breve; «Ver detalles» abre el diagnóstico opcional.

```text
Rocket League · Epic                              [Cambiar ubicación]
Espacio insuficiente
Faltan al menos 1,83 GiB en C:.                    [Ver detalles] [⋯]

Otro juego · GOG                                   [Pausar]      [⋯]
Descargando    ━━━━━━━━━━━━━░░░░░░  64 %
8,4 / 13,1 GiB · 9,2 MiB/s · quedan aprox. 9 min
D:\Juegos · Prioridad alta

Tercer juego · Epic                               [Prioridad ▾] [⋯]
En cola · posición 1 · 22,4 GiB de descarga estimada
```

Vacío: «No hay descargas. Elige un juego de tu biblioteca para instalarlo». Proporcionar acceso a Biblioteca, no mostrar «0 %» sin trabajo. Al eliminar la fila enfocada, seleccionar la siguiente o el grupo; nunca dejar un control apuntando a un ID eliminado.

### Fases de progreso

Usar una fase separada de `DownloadJobState`: consultando, analizando archivos, descargando, verificando, preparando dependencias, finalizando. La barra será indeterminada cuando no haya progreso fiable para esa fase. Al pasar a verificar no mostrar una caída de 100 % descargado a 0 % como si hubiera perdido archivos.

`DownloadProgress` conserva por separado bytes de red observados, total de red conocido/estimado, bytes verificados y fuente del porcentaje. No calcular bytes «reales» desde un porcentaje de significado ambiguo. La ETA solo aparece durante transferencia con muestras suficientes; usar promedio suavizado y reiniciarlo tras pausa/cambio de fase. Al pausar, velocidad cero y sin ETA ficticia. Limitar publicación visual a unas pocas actualizaciones por segundo y persistencia a puntos periódicos y transiciones.

## 6. Errores comprensibles y recuperación

Crear `DownloadFailureCode` y `DownloadFailure` con código, parámetros numéricos/identidades no secretas, acciones permitidas, fecha y referencia al diagnóstico. Persistir códigos y parámetros; traducir en la VM/presentador. Nunca guardar la etiqueta traducida como identidad del fallo.

| Código propuesto | Título principal | Explicación breve | Acción primaria |
|---|---|---|---|
| InsufficientSpace | Espacio insuficiente | Faltan al menos {faltante} en {unidad}. | Cambiar ubicación / Volver a comprobar |
| AuthenticationRequired | Sesión caducada | Vuelve a conectar tu cuenta de {tienda}. | Conectar cuenta |
| AccountMismatch | Se necesita la cuenta original | Esta descarga pertenece a otra cuenta de {tienda}. | Conectar cuenta original |
| OwnershipUnavailable | No se ha podido verificar el acceso | Sincroniza la biblioteca de la cuenta propietaria. | Sincronizar |
| NetworkUnavailable | Sin conexión | La descarga puede continuar cuando vuelva la conexión. | Reintentar |
| ProviderUnavailable | La tienda no está disponible | Inténtalo de nuevo dentro de unos minutos. | Reintentar |
| RateLimited | La tienda ha limitado las solicitudes | Se podrá reintentar a las {hora}, si el proveedor la conoce. | Esperar / Reintentar al cumplirse |
| AccessDenied | No se puede escribir en esta carpeta | Elige una carpeta donde tengas permiso. | Cambiar ubicación |
| DestinationUnavailable | La unidad no está disponible | Conecta {unidad} o elige otro destino. | Volver a comprobar |
| VerificationFailed | No se pudieron verificar los archivos | Los archivos descargados se conservarán para reparar. | Reparar / Reintentar |
| EngineMissing | Falta un componente de descarga | Reinstala LauncherLess para recuperar el motor incluido. | Ver ayuda |
| IdentityChanged | La descarga necesita revisión | La copia o biblioteca cambió desde que se creó el trabajo. | Revisar descarga |
| Unknown | No se pudo completar la descarga | Puedes reintentarlo; el detalle técnico está disponible. | Reintentar |

Requisitos del clasificador:

1. Dar prioridad a errores tipados de cuenta, almacenamiento, rutas y cancelación. Después interpretar los patrones verificados de cada versión del motor en un adaptador central; nunca en XAML o VM.
2. Patrones de salida solo con fixtures del binario fijado; un texto no reconocido produce `Unknown`. El código de salida 1 por sí solo no significa autenticación.
3. Separar título, explicación, acciones y diagnóstico. El estado puede seguir siendo `Failed` sin convertir cada causa en un estado adicional de cola.
4. Detalles cerrados por defecto: motor/versión, fecha, código de salida y cola limitada de líneas saneadas. Botón «Copiar diagnóstico» confirma la copia y aplica el mismo saneamiento que el archivo/exportación. Ocultar secretos antes de persistir; limitar bytes, líneas y retención. Incluir headers Authorization, tokens, cookies, códigos OAuth, URLs firmadas y sus parámetros; evitar IDs personales innecesarios.
5. Cancelación solicitada no es error. Historial legacy con `ErrorMessage` se conserva como diagnóstico; clasificar solo patrones seguros y mostrar `Unknown` para los demás. No reescribir masivamente la biblioteca al abrir la pantalla.

### Cambiar ubicación y reintentar

- Antes de transferir y con carpeta vacía verificable: abrir preparación, recalcular espacio, comprobar identidad y ausencia de actividad, y actualizar el destino transaccionalmente antes de volver a encolar.
- Si hay parciales o no se sabe cuánto existe: ofrecer «Preparar descarga en otra ubicación», explicar que los parciales originales se conservarán y crear un reemplazo vinculado. No mover ni borrar archivos automáticamente. Retirar el trabajo anterior de la cola ejecutable para evitar dos descargas concurrentes de la misma copia.
- Instalación existente: cambiar el destino de Update/Repair requiere un flujo de traslado/adopción independiente. No cambiar el recibo ni simular otra carpeta como si fuera la misma instalación.
- Reintentar conserva la selección y revalida cuenta, copia, biblioteca, disco y capacidad. No ofrecer repetidamente «Reintentar» como solución principal a falta de espacio sin antes comprobar el volumen.
- «Quitar del historial» y «Eliminar archivos parciales» son acciones distintas. La segunda muestra carpeta y alcance y conserva las comprobaciones de propiedad actuales.

## 7. Prioridades y orden de cola

Persistir `Priority` (Alta/Normal/Baja) y `QueueOrder` por trabajo, sin usar títulos/etiquetas traducidas como datos. Valor legacy: Normal; orden inicial por creación e ID. Orden efectivo: prioridad descendente, orden manual ascendente, creación e ID como desempate estable.

- Cambiar prioridad afecta a trabajos pendientes. No interrumpir silenciosamente la descarga activa.
- «Subir» / «Bajar» reordenan dentro de la prioridad; ofrecer controles utilizables con teclado/mando, además de arrastre opcional. Renumerar de forma transaccional cuando proceda.
- «Descargar a continuación» coloca al principio de prioridad Alta; la descarga actual continúa. Mostrar esa explicación al ejecutar la acción.
- Un trabajo que necesita cuenta, espacio o revisión no bloquea eternamente otros trabajos listos. Guardar el bloqueo y avanzar al siguiente elegible; evitar bucles de reintento a alta frecuencia.
- Un cambio de prioridad y la selección del siguiente trabajo comparten `_jobsGate` y una transacción de orden cuando sea necesario. No arrancar dos workers por callbacks simultáneos.
- Pausa de cola global detiene admisión de nuevos trabajos y pausa el activo de forma controlada. Al reiniciar la app se conserva la elección; no reanudar por sorpresa una cola pausada por el usuario.

## 8. Límite real de velocidad — requisito de primera entrega

UI: «Velocidad máxima de descargas de juegos», Sin límite o valor numérico en MiB/s; atajos 1, 5, 10 y 25 MiB/s, con campo personalizado y validación. Aplicación global a Epic y GOG, persistida en bytes/s como entero de 64 bits. Aplicar la misma preferencia tras reinicio. Aclarar que afecta al contenido de juegos y dependencias; navegación, portadas y sincronización de biblioteca no forman parte del límite.

### Capacidad verificada y decisión técnica

La búsqueda en las fuentes incluidas de Legendary 0.21.1, gogdl 1.3.0 y los adaptadores Heroic revisados no encontró una opción nativa de tasa máxima. Esta es evidencia de inspección, no prueba de que ninguna versión futura la soporte. La unidad inicial debe confirmar `--help`, las rutas reales de descarga y versiones exactas antes de elegir implementación.

Orden obligatorio de decisión:

1. Si la versión fijada soporta un límite real, usar su contrato probado y exponer una capacidad por motor.
2. Si no lo soporta, incorporar una extensión pequeña y mantenible a cada motor distribuido, con parche/fork fijado y fuentes correspondientes. No pasar flags inventados a los ejecutables existentes. Mantener la revisión de licencias y el empaquetado reproducible de estos binarios y fuentes.
3. Puntos que investigar: `legendary/downloader/mp/manager.py` y `workers.py`; en gogdl, `dl/managers/*` y `dl/workers/*`, incluidas dependencias y rutas v1/v2. Añadir un control de tasa al consumo del cuerpo de descarga con reloj monotónico y cancelación, compartido entre todos los workers del trabajo. Un limitador independiente por worker multiplicaría el límite.
4. Propuesta: presupuesto compartido de bytes con reposición y ráfaga acotada; contabilizar payload leído de red, incluidos reintentos. No contabilizar bytes descomprimidos como tráfico. Verificar si el transporte precarga respuestas completas: limitar antes de grandes lecturas y cubrir también esa ruta.
5. Control en ejecución: preferir canal local autenticado/limitado al proceso hijo o mecanismo soportado por el motor. Si no se puede modificar en caliente de forma fiable, mostrar «Se aplicará al reanudar» y ofrecer pausa/reanudación controlada. No indicar «Aplicado» hasta recibir confirmación. Incluir la versión del contrato en capacidades.

No considerar equivalentes bajar `--max-workers`, matar/reiniciar periódicamente procesos o actualizar solo el indicador. No usar interceptación TLS ni políticas de red globales con privilegios administrativos para resolver este requisito de la app.

El alcance inicial mantiene un trabajo activo, así que el presupuesto global se transmite al motor activo. Si se añaden descargas paralelas posteriormente, el presupuesto debe repartirse entre procesos desde un coordinador común. La primera entrega no se declara completa con un control que solo funcione para una tienda o un slider sin efecto.

Criterio medible: con servidor local capaz de superar la tasa y workers múltiples, el payload medio de una ventana estable de 60 s no supera el límite más un 10 %, con ráfaga inicial documentada y acotada (objetivo ≤256 KiB). Probar valores bajos, cancelar durante espera, reintentos, cambio de tasa y Sin límite. La sobrecarga de protocolo y buffers del SO no se presenta como una garantía exacta del tráfico físico.

## 9. Diseño técnico y persistencia

Extender contratos existentes; no reemplazar a la vez toda la cola. Responsabilidades implementadas:

- `DownloadStoragePolicy` + `DestinationVolumeService`: evaluación pura y consulta de volumen/permiso.
- `DownloadFailureClassifier`: resultado de motor/excepción → código, parámetros y recuperación.
- `DownloadPresentation` o VM por fila: traducciones, formato, botones y detalles; sin SQL ni parser CLI.
- `DownloadSchedulingPolicy`: orden y elegibilidad, utilizado por worker y vista.
- `EngineDownloadCapabilities`: soporte de tamaños, fases, control de tasa, cambio de tasa y componentes, fijado a versión.
- `EngineProgressAdapters`: parser separado para Legendary/gogdl, con fixtures de sus formatos.

Migraciones aditivas: la versión previa era 16; las migraciones 17 y 18 añaden prioridad/orden, error estructurado, causa de pausa, estimaciones de tamaño y fase/progreso. No se reescribieron migraciones antiguas. La preferencia de velocidad y pausa global usa `Preferences`; los mensajes legacy siguen siendo legibles. No se añadieron estados nuevos a los CHECK existentes.

Los respaldos actuales omiten trabajos y secretos: preservar esa política salvo decisión explícita independiente. Restaurar/reemplazar biblioteca debe invalidar callbacks de la generación anterior, reconstruir la cola y conservar la disciplina de mantenimiento. Las preferencias globales restauradas deben tener validación y valores por defecto compatibles.

No persistir cifras de espacio libre como verdades actuales: son observaciones con fecha. Los cambios de idioma actualizan la presentación, no el código de error, prioridad, tasa, identidad o destino. Los eventos `JobRemoved` y `JobChanged` siguen separados. Un callback tardío no debe volver a insertar un ID retirado; usar generación/revisión y consultar existencia al aplicar en UI.

## 10. Accesibilidad, idiomas y comportamiento de ventana

- Resumen en texto y cifras alineadas; no depender de rojo/verde para decidir si cabe.
- Foco visible y orden lógico para teclado y mando. Detalles abiertos/cerrados mantienen el foco; eliminar trabajo enfoca un vecino válido.
- Accessible names para prioridad, tasa, unidad y botones de cada juego. No anunciar cada cambio de byte; anunciar transiciones de estado y errores.
- Textos equivalentes en español e inglés; no traducir la salida del motor mediante sustituciones improvisadas. Rutas y títulos largos tienen resumen más acceso al valor completo.
- Diseñar para ventana compacta, maximizada y DPI 100/150/200 %. Sin scroll horizontal para leer un fallo; acciones de seguridad siempre alcanzables.
- Console consume las mismas causas, acciones y política de almacenamiento; detalles técnicos accesibles sin monopolizar la pantalla. Las funciones de cola y tasa deben poder configurarse con mando o abrir una pantalla de ajustes accesible.

## 11. Unidades de implementación y orden

Cada unidad debe producir un diff revisable, sus pruebas pertinentes y evidencia; ninguna unidad es autorización de commit. No asignar fechas hasta medir la adaptación de los motores.

| Unidad | Trabajo concreto | Dependencias | Criterio de salida |
|---|---|---|---|
| D00 | Capturar estado inicial; fijar binarios/fuentes; probar capacidades de tasa y formatos CLI. | Ninguna | Matriz verificable de ambos motores y decisión de extensión para tasa. |
| D01 | Error estructurado, clasificador, migración compatible, catálogo de mensajes y detalles opcionales. | D00 | Falta de disco muestra «Espacio insuficiente»; ningún log técnico aparece por defecto. |
| D02 | Política de tamaños/volúmenes, resumen de preparación y refresco al cambiar selección. | D00–D01 | Datos conocidos/desconocidos y falta de espacio correctos para cada operación. |
| D03 | Lista de descargas, grupos, progreso por fase y recuperación de foco/eventos. | D01–D02 | Sin filas fantasma, desbordamiento ni bytes inventados. |
| D04 | Prioridad, orden manual, pausa de cola, persistencia y selección atómica del siguiente. | D03 | Orden visible coincide con ejecución después de reinicio y cambios rápidos. |
| D05 | Implementación de tasa en ambos motores, build reproducible, capacidad y canal de control. | D00; puede avanzar junto a D01–D04 | Límite medido con múltiples workers y cancelación segura en Epic/GOG. |
| D06 | Ajustes de tasa y prioridad en desktop/Console; recuperación de destino y reintento. | D02–D05 | Configuración tiene efecto real, se conserva y se presenta con acciones válidas. |
| D07 | Migraciones, regresiones completas, accesibilidad, aceptación real y paquete. | D01–D06 | Evidencia por escenario; manifiesto y paquete contienen binarios/fuentes de la versión probada. |

Archivos iniciales: `DownloadSetupWindow.xaml(.cs)`, `DownloadsView.xaml`, `ViewModels/MainViewModel.Downloads.cs`, `MainWindow.xaml.cs`, `ControllerWindow.cs`/sus parciales de descargas, `Models/DownloadJob.cs`, `DownloadSizeEstimate.cs`, `DownloadJobState.cs`, `Services/Downloads/*`, `Infrastructure/LibraryStore.Downloads.cs`, `DatabaseMigrations.cs`, recursos de localización y `tests/LauncherLess.Checks`. Incorporar nuevos archivos solo para las responsabilidades anteriores. Los parches de motores, scripts de build, licencias, fuentes y hash forman parte del trabajo D05/D07.

## 12. Plan de pruebas y aceptación

### Datos y errores

- Reproducir el ejemplo: 41,22 GiB requeridos y 39,39 GiB libres → título «Espacio insuficiente», diferencia 1,83 GiB, acción de destino y bloqueo previo. Cambiar a una unidad suficiente actualiza el resultado sin recrear la ventana.
- Probar cero, `null`, JSON incompleto, números negativos/desbordados, tamaño de instalación conocido con transferencia desconocida y respuesta tardía tras cambiar idioma/destino.
- Actualización con gran huella final pero pequeño requisito incremental no se rechaza por comparar la huella completa. Reanudar no resta bytes supuestos de un porcentaje.
- Disco desconectado, montaje en carpeta, UNC, permiso denegado y espacio que se agota entre preparación e inicio; no iniciar efectos sobre un destino inválido.
- Fixture por cada error conocido, código 1 sin contexto → Unknown, cancelación voluntaria → pausa/cancelación. Diagnóstico con secretos sintéticos → redacción antes de persistir/copiar; detalle cerrado inicialmente en ambos idiomas.

### Cola y persistencia

- Alta antes que Normal antes que Baja; empates estables, reordenación manual, cambio durante descarga activa sin interrupción oculta.
- Quitar dos veces/callback tardío/reinicio después de quitar: sin fila vacía, resurrección ni comando contra ID inexistente. Separar pruebas de historia y borrado de parciales.
- Trabajo bloqueado no impide el siguiente elegible; pause global persiste y no produce bucles. Restore/merge/cambio de cuenta nunca atribuye el trabajo a otra identidad.
- Cambiar destino vacío y reemplazar trabajo con parciales conserva archivos originales y no arranca dos trabajos de la misma copia. Update/Repair no reescriben recibos de otra instalación.

### Progreso y tasa

- Fixtures de todas las fases de ambos motores: porcentaje de verificación no incrementa transferencia; total desconocido sin ETA ficticia; pausa limpia velocidad y conserva estado.
- Servidor HTTP local con respuestas grandes/streaming, rango/reanudación, fallos y varios workers. Tasa global respeta presupuesto conjunto, no por worker; cambio de tasa confirmado o pendiente explícito; cancelación rompe esperas del limitador.
- Probar payload comprimido frente a tamaño instalado, reintentos y dependencias GOG. Sin límite conserva rendimiento y reanudar no corrompe contenido.

### Aceptación visual y real

- Recorrer preparación, activa, cola, pausa, error, éxito e historial con teclado/mando, en ambos idiomas y DPI 100/150/200 %. Capturas por estado, no solo una pantalla vacía.
- Descargar un título pequeño Epic y otro GOG en entorno de prueba con cuentas autorizadas; pausar/reanudar, verificar/reparar y medir tasa. Completar un caso de disco insuficiente sin borrar juegos reales.
- El build Release del proyecto de comprobaciones terminó con 0 advertencias y 0 errores; las 28 comprobaciones de contratos de descargas y 16 de localización pasan. La suite completa se detiene en `Añade, vincula y reconcilia legado`, una aserción de sincronización Epic no modificada por esta implementación. El instalador `LauncherLess-Setup-0.11.7.exe` se generó con su manifiesto y hash SHA-256. Estos resultados no sustituyen la aceptación visual ni las pruebas reales de Epic/GOG descritas arriba.

La entrega solo se acepta cuando la UI permite contestar «cuánto ocupa», «si cabe», «qué está haciendo», «por qué se bloqueó», «cómo lo resuelvo», «qué va después» y «cuánta red usará» con datos válidos y acciones comprobadas.
