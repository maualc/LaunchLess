# Instrucciones del repositorio

## Preparación para un repositorio público

- Tratar todo cambio incluido en Git como contenido que podrá ser público.
- Añadir únicamente archivos necesarios para compilar, ejecutar, mantener o documentar el producto publicado.
- Mantener `docs/` solo con archivos `RELEASE_NOTES_*.md`. No añadir planes internos, investigación, auditorías, handoffs, notas de trabajo ni prompts.
- No añadir credenciales, claves API, tokens, cookies, sesiones, certificados o claves privadas, datos personales, identificadores de cuentas reales, bases de datos, copias de seguridad ni logs locales.
- Excluir capturas, grabaciones, archivos temporales, vistas previas, datos de pruebas personales, salidas de compilación, cachés y binarios generados. Los instaladores solo se versionan si el usuario lo solicita expresamente como artefacto de distribución.
- Antes de preparar cambios, revisar `git status --short` y los diffs, incluidos los archivos nuevos. Añadir rutas explícitas y revisadas; no usar `git add .`, `git add -A` ni `git add --all`.
- Si no está claro si un archivo es necesario o apropiado para publicar, dejarlo fuera y consultarlo antes de incluirlo.

## Publicación de instaladores en la web

- Cuando el usuario pida subir un installer/EXE de LauncherLess a la web, usar el Site público existente `LauncherLess | Descargas`, slug `launcherless-downloads`, en ChatGPT Sites. Buscarlo por nombre/slug y reutilizarlo; no crear otro Site ni guardar su ID en este repositorio.
- Tomar el ejecutable de la versión solicitada desde `artifacts/installer/LauncherLess-Setup-<version>.exe` y subirlo directamente al almacenamiento R2 del Site mediante `PUT /api/releases/<filename>`. La página actualiza la lista automáticamente y conserva las versiones anteriores.
- Mantener fuera de este repositorio el código fuente del sitio, los instaladores y los archivos de empaquetado. El código del sitio pertenece al repositorio de origen separado que administra Sites; los EXE se alojan en R2 y no requieren cambios ni commits en `LauncherLess`.
- La carga usa `Authorization: Bearer <UPLOAD_TOKEN>`, con el valor guardado como secreto en Sites. Si no hay un token disponible en la sesión, generar uno nuevo, actualizar el secreto y desplegar la versión guardada para aplicar el cambio. Pasar el token al proceso de carga solo por entrada estándar; no imprimirlo ni guardarlo en archivos locales, argumentos, notas o Git.
- Tras subir una versión, comprobar que aparece en la página pública y que su enlace devuelve el archivo esperado. Informar al usuario de la URL de descargas y de la versión subida.

## Commits

- Pedir confirmación al usuario antes de ejecutar cualquier commit. Preparar los cambios y mostrar un resumen concreto antes de solicitarla.
- No interpretar una petición de investigar, planificar o implementar como autorización para hacer commits.
- Usar mensajes descriptivos en inglés, sin prefijos como `feat:` o `fix:` a no ser que se pida.
