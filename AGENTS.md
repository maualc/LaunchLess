# Instrucciones del repositorio

## Preparación para un repositorio público

- Tratar todo cambio incluido en Git como contenido que podrá ser público.
- Añadir únicamente archivos necesarios para compilar, ejecutar, mantener o documentar el producto publicado.
- Mantener `docs/` solo con archivos `RELEASE_NOTES_*.md`. No añadir planes internos, investigación, auditorías, handoffs, notas de trabajo ni prompts.
- No añadir credenciales, claves API, tokens, cookies, sesiones, certificados o claves privadas, datos personales, identificadores de cuentas reales, bases de datos, copias de seguridad ni logs locales.
- Excluir capturas, grabaciones, archivos temporales, vistas previas, datos de pruebas personales, salidas de compilación, cachés y binarios generados. Los instaladores solo se versionan si el usuario lo solicita expresamente como artefacto de distribución.
- Antes de preparar cambios, revisar `git status --short` y los diffs, incluidos los archivos nuevos. Añadir rutas explícitas y revisadas; no usar `git add .`, `git add -A` ni `git add --all`.
- Si no está claro si un archivo es necesario o apropiado para publicar, dejarlo fuera y consultarlo antes de incluirlo.

## Commits

- Pedir confirmación al usuario antes de ejecutar cualquier commit. Preparar los cambios y mostrar un resumen concreto antes de solicitarla.
- No interpretar una petición de investigar, planificar o implementar como autorización para hacer commits.
- Usar mensajes descriptivos en inglés, sin prefijos como `feat:` o `fix:` a no ser que se pida.
