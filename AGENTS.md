# Instrucciones del repositorio

## Rama de trabajo

- Usar `development` como rama habitual para el trabajo de LaunchLess en todos los chats, salvo que el usuario indique otra rama expresamente.

## Preparación para un repositorio público

- Tratar todo cambio incluido en Git como contenido que podrá ser público.
- Añadir únicamente archivos necesarios para compilar, ejecutar, mantener o documentar el producto publicado.
- Mantener `docs/` solo con documentación pública del producto (`ARCHITECTURE.md`, `DESIGN.md`, `PRODUCT.md`), notas de versión en `docs/releases/RELEASE_NOTES_*.md` y recursos visuales del `README.md` (`docs/readme/`, `docs/screenshots/`). No añadir planes internos, investigación, auditorías, handoffs, notas de trabajo ni prompts.
- No añadir credenciales, claves API, tokens, cookies, sesiones, certificados o claves privadas, datos personales, identificadores de cuentas reales, bases de datos, copias de seguridad ni logs locales.
- Excluir capturas, grabaciones, archivos temporales, vistas previas, datos de pruebas personales, salidas de compilación, cachés y binarios generados. Los instaladores solo se versionan si el usuario lo solicita expresamente como artefacto de distribución.
- Antes de preparar cambios, revisar `git status --short` y los diffs, incluidos los archivos nuevos. Añadir rutas explícitas y revisadas; no usar `git add .`, `git add -A` ni `git add --all`.
- Si no está claro si un archivo es necesario o apropiado para publicar, dejarlo fuera y consultarlo antes de incluirlo.

## Diálogos de la aplicación

- Todo popup o diálogo nuevo debe integrarse visualmente en LaunchLess y respetar su tema, tipografía, botones, foco y navegación por teclado. Para flujos propios de la aplicación, no usar `MessageBox` nativo de Windows.

## Logo oficial de LaunchLess

- El logo elegido por el usuario es el cohete vertical: punta y cuerpo central negros, dos formas laterales de L (azul a la izquierda y gris a la derecha) y llama negra separada abajo. No sustituirlo por el planeta ni por el cohete inclinado de las exploraciones anteriores.
- El recurso maestro es `src/LaunchLess.Desktop/Assets/Brand/launchless-logo.svg`; el PNG transparente derivado para la aplicación es `src/LaunchLess.Desktop/Assets/Brand/launchless-logo.png`. Mantener las proporciones y los espacios del logo al generar iconos de otros tamaños.
- El fondo y los huecos entre piezas deben tener transparencia real. Conservar un reborde blanco limpio en todas las piezas para que el cuerpo negro y la llama se vean sobre la interfaz negra. No añadir un recuadro ni un fondo blanco al logo.

## Instaladores

- Generar y guardar todos los instaladores en `artifacts/installer`, junto con sus manifiestos correspondientes.

## Publicación de instaladores en la web

- Cuando el usuario pida subir un installer/EXE de LaunchLess a la web, usar el Site público existente en ChatGPT Sites (actualmente `LauncherLess | Descargas`, slug `launcherless-downloads`, o el nuevo nombre/slug si se ha renombrado allí). Buscarlo por nombre/slug y reutilizarlo; no crear otro Site ni guardar su ID en este repositorio.
- Tomar el ejecutable de la versión solicitada desde `artifacts/installer/LaunchLess-Setup-<version>.exe` y subirlo directamente al almacenamiento R2 del Site mediante `PUT /api/releases/<filename>`. La página actualiza la lista automáticamente y conserva las versiones anteriores.
- Mantener fuera de este repositorio el código fuente del sitio, los instaladores y los archivos de empaquetado. El código del sitio pertenece al repositorio de origen separado que administra Sites; los EXE se alojan en R2 y no requieren cambios ni commits en `LaunchLess`.
- La carga usa `Authorization: Bearer <UPLOAD_TOKEN>`, con el valor guardado como secreto en Sites. Si no hay un token disponible en la sesión, generar uno nuevo, actualizar el secreto y desplegar la versión guardada para aplicar el cambio. Pasar el token al proceso de carga solo por entrada estándar; no imprimirlo ni guardarlo en archivos locales, argumentos, notas o Git.
- Tras subir una versión, comprobar que aparece en la página pública y que su enlace devuelve el archivo esperado. Informar al usuario de la URL de descargas y de la versión subida.

## Commits

- Pedir confirmación al usuario antes de ejecutar cualquier commit. Preparar los cambios y mostrar un resumen concreto antes de solicitarla.
- No interpretar una petición de investigar, planificar o implementar como autorización para hacer commits.
- Escribir asuntos concretos y específicos en inglés que identifiquen el comportamiento o recurso cambiado y la superficie donde aparece; incluir el proveedor o flujo cuando ayude a distinguir el cambio.
- Preferir la estructura `<verbo> <elemento concreto> <superficie>` y describir un resultado observable. Por ejemplo: `Show Steam screenshots and IGDB trailer previews in Console`.
- Evitar títulos amplios que puedan describir muchos cambios, como `Improve Console game media presentation`, además de `Update app`, `Fix issues` y `Changes`. No añadir detalles accesorios que no expliquen el propósito principal.
- No usar prefijos como `feat:` o `fix:` a no ser que se pida.

## Plan de mejoras de calidad de la aplicación

El plan de correcciones de la auditoría está en [PLAN_MEJORAS_APP.md](PLAN_MEJORAS_APP.md). Consultarlo cuando el usuario solicite ese trabajo y revalidar cada hallazgo contra el código vigente. Mantenerlo separado del alcance funcional reservado para 1.0.0. Guardarlo no autoriza implementaciones, cambios de versión, commits ni publicaciones.

## Plan reservado para la versión 1.0.0

El alcance completo, el orden de implementación y los criterios de cierre están en [PLAN_1.0.0.md](PLAN_1.0.0.md). Este archivo sustituye al plan detallado que figuraba aquí y conserva sus requisitos acordados.

- Consultarlo al preparar 1.0.0. Las plataformas nuevas, Conexiones en Console, RetroAchievements, las ampliaciones acordadas y las auroras siguen aplazadas a ese hito; no comenzar su implementación en versiones anteriores salvo petición expresa del usuario.
- Guardar o referenciar el plan no autoriza ejecutarlo, cambiar versiones, hacer commits, generar instaladores ni publicar.
- Revalidar el estado real del código y los servicios externos al retomarlo. Las referencias históricas no acreditan validación con cuentas reales.
- Las auroras deben retomarse desde cero con la referencia original del usuario y una vista previa dentro de Console. Si la imagen ya no está accesible, pedirla entonces; no recuperar el recurso retirado.
