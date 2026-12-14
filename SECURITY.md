# Seguridad

## Avisar de un fallo de seguridad

Si encuentras una vulnerabilidad, **no abras una incidencia pública**. Usa el aviso privado de GitHub:
[Security → Report a vulnerability](https://github.com/noematia/SynoDrive/security/advisories/new).

Indica la versión, cómo reproducirlo y el impacto. Solo se da soporte de seguridad a la última versión publicada.

## Qué protege SynoDrive

| Riesgo | Medida |
|---|---|
| Robo de la contraseña guardada | Se cifra con DPAPI de Windows para tu usuario. Puedes elegir no guardarla: entonces solo está en memoria mientras la app está abierta. |
| Espionaje o suplantación en la red | HTTPS con validación de certificado, solo TLS 1.2 y 1.3. Las redirecciones del servidor no se siguen, así que la contraseña no se envía a otro sitio. |
| Certificado autofirmado | Si activas "Aceptar certificados autofirmados", SynoDrive **fija la huella SHA-256** del certificado en la primera conexión y rechaza cualquier otro. Si alguien suplanta el NAS más adelante, la conexión falla con un aviso. |
| Conexión sin cifrar | Si configuras `http://` hacia un servidor que no es de tu red local, la app avisa y pide confirmación. |
| Otros usuarios del mismo PC | La unidad montada solo es accesible para el usuario que la monta (más SYSTEM y administradores). |
| Descarga de WinFsp manipulada | Antes de instalarlo, se comprueba que el instalador lleva la firma digital válida de su autor (Navimatics LLC). Es Windows Installer quien pide el permiso de administrador, mostrando el editor verificado. |
| Servidor malicioso o comprometido | El XML del servidor se lee sin DTD ni entidades externas. Se descartan nombres peligrosos en Windows (`..`, separadores de ruta, `:`, caracteres de control). |
| Cadena de suministro | Las releases las compila únicamente GitHub Actions desde el código público. Las acciones de terceros van fijadas a un commit concreto, el trabajo de compilación solo tiene permiso de lectura y cada archivo se publica con su hash SHA-256. |

## Límites que conviene conocer

- **Autenticación básica**: WebDAV envía la contraseña en cada petición. Por `http://` viaja sin cifrar: usa siempre `https://` fuera de tu red local.
- **Programas de tu propio usuario**: cualquier programa que ejecutes con tu usuario de Windows puede leer la unidad montada y descifrar la contraseña guardada. Es el mismo límite que tiene cualquier unidad de red de Windows.
- **Administradores del PC**: pueden acceder a la unidad montada.
- **Archivos temporales**: al editar un archivo (escrituras en desorden) o mientras se copia, su contenido pasa por `%LOCALAPPDATA%\SynoDrive\tmp`, sin cifrar. Se borra al cerrar el archivo y al arrancar la app.
- **Registro**: `synodrive.log` guarda nombres y rutas de los archivos que subes, mueves o borras, nunca su contenido ni contraseñas.
- **Sin firma de código por ahora**: hasta que se active la firma (ver [CODE_SIGNING.md](CODE_SIGNING.md)), comprueba el hash SHA-256 de lo que descargues.
