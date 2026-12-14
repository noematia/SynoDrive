<p align="center"><img src="assets/icon.ico" width="96" alt="SynoDrive"></p>

<h1 align="center">SynoDrive</h1>

<p align="center"><b>Tu NAS (WebDAV) como una unidad más de Windows. Gratis, libre y sin anuncios.</b></p>

---

SynoDrive monta una carpeta WebDAV —por ejemplo la de un Synology— como una letra de unidad (`Z:`) en el Explorador de Windows. Se usa igual que un disco USB: copias, arrastras, abres y guardas archivos directamente.

## Características

- **Escritura directa, como un disco**: cuando el Explorador termina de copiar, el archivo **ya está en el NAS**. No hay caché de subida ni colas en segundo plano.
- **Progreso real**: la ventana de copia de Windows avanza a la velocidad real de la red.
- **Sin límites de WebDAV de Windows**: no tiene el tope de 50 MB del cliente WebDAV integrado ni sus problemas de autenticación.
- **Funciona con cualquier programa**: Office, editores de imagen o de vídeo… Si un programa escribe en desorden, SynoDrive guarda el archivo completo en el NAS al guardar o al cerrar.
- **Icono en la bandeja**: abrir, reconectar, desconectar y configurar con un clic.
- **Arranque con Windows** opcional, con reintentos si la red tarda en estar lista.
- **Contraseña cifrada** con DPAPI de Windows, o sin guardar: tú eliges.
- **Privada**: la unidad solo es accesible para tu usuario de Windows, no para otros usuarios del mismo PC.
- **Ligero**: un único `.exe` de unos 100 KB que se instala solo, sin dependencias aparte de WinFsp.

## Requisitos

- Windows 10 u 11 x64, con .NET Framework 4.x (ya viene con Windows). En ARM64 debería funcionar, pero no se ha probado.
- [WinFsp](https://winfsp.dev), el driver de sistemas de archivos. **SynoDrive lo instala por ti** la primera vez si no lo tienes.
- Un servidor WebDAV. En Synology: *Centro de paquetes → WebDAV Server*, y activa HTTPS (puerto 5006) o HTTP (puerto 5005).

## Instalación y uso

1. Descarga de [Releases](../../releases) una de estas dos opciones:
   - **`SynoDrive-Setup-<versión>.exe` (recomendado):** instalador con asistente. Permite instalar para todos los usuarios (en `Program Files`) o solo para ti, e incluye el driver WinFsp.
   - **`SynoDrive.exe`:** sin asistente. Al abrirlo se instala solo para tu usuario, sin pedir permisos de administrador: se copia a `%LOCALAPPDATA%\Programs\SynoDrive` y crea su acceso en el menú Inicio.

   Para actualizar, abre la versión nueva: conserva tu configuración.
2. Rellena el servidor (`https://tunas.synology.me:5006`), el usuario y la contraseña, y elige una letra de unidad. La carpeta por defecto es `/home`, tu carpeta personal en el Synology; déjala vacía para ver todas las carpetas compartidas.
3. Elige si quieres **recordar la contraseña**. Si la recuerdas, se guarda cifrada; si no, SynoDrive te la pedirá cada vez que conecte.
4. Pulsa **Probar conexión** y luego **Guardar y conectar**.

La configuración se guarda en `%LOCALAPPDATA%\SynoDrive\config.xml` y el registro de actividad en `%LOCALAPPDATA%\SynoDrive\synodrive.log`.

### Desinstalar

*Configuración → Aplicaciones → Aplicaciones instaladas → SynoDrive → Desinstalar* (o *Panel de control → Programas*). Si SynoDrive está abierto, pide cerrarlo primero, y pregunta si quieres borrar también tu configuración guardada.

El driver WinFsp no se quita, porque pueden usarlo otros programas. Si no lo quieres, desinstálalo aparte desde la misma lista.

### Modo portable

`SynoDrive.exe --portable` no se instala y guarda su configuración en una carpeta `data` junto al `.exe`. Sirve, por ejemplo, para llevarlo en un USB.

## Cómo funciona

```
Explorador / programas
        │  (llamadas normales de archivos)
        ▼
   WinFsp (driver)  ──►  SynoFs (src/SynoFs.cs)  ──►  WebDAV (HTTP/HTTPS)  ──►  NAS
```

- **Copias**: el Explorador indica primero el tamaño final del archivo. SynoFs abre una subida `PUT` con ese tamaño y envía los datos al NAS a medida que llegan; las escrituras que llegan en desorden se reordenan. La última escritura no termina hasta que el NAS confirma el archivo, y si falla, el Explorador muestra el error.
- **Edición** (escrituras en desorden): se trabaja sobre un temporal y el archivo completo se sube de forma síncrona al guardar (`Flush`) o al cerrar.
- **Lectura**: en streaming con descarga anticipada. Se mantiene una petición abierta que va por delante de lo que el programa lee; la ventana de adelanto crece mientras la lectura es secuencial (copiar, reproducir) y se queda pequeña si el programa solo da saltos.
- **Archivos pequeños**: al leer varios seguidos de una carpeta (fotos, miniaturas), los siguientes se descargan por adelantado a memoria, en el orden por nombre del Explorador.
- **Listados**: `PROPFIND`, guardados en memoria unos segundos (3 s al mostrar una carpeta, 15 s al abrir archivos por su ruta). Lo que cambias desde SynoDrive se refleja al instante.

## Compilar

No hace falta Visual Studio: se usa el compilador de C# que trae Windows.

```bat
build.bat
```

El resultado queda en `bin\SynoDrive.exe`. Necesitas WinFsp instalado, porque se enlaza con su `winfsp-msil.dll`.

### Pruebas

`tests\run-tests.ps1` monta un servidor WebDAV local con la velocidad limitada (usa [rclone](https://rclone.org) `serve webdav`) y comprueba copias síncronas, integridad, carpetas, renombrados, borrados y escrituras aleatorias:

```powershell
powershell -File tests\run-tests.ps1 -Rclone C:\ruta\rclone.exe -Work C:\temp\synodrive-test
```

Antes, compila el programa de prueba:

```bat
%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /codepage:65001 /out:tests\MountTest.exe /r:"C:\Program Files (x86)\WinFsp\bin\winfsp-msil.dll" /r:System.Security.dll /r:System.Core.dll /r:System.Xml.dll tests\MountTest.cs src\SynoFs.cs
```

Hay dos baterías más, con los mismos parámetros:

- `tests\stress.ps1`: nombres con caracteres especiales (`#`, `%`, `&`, emoji…), árboles completos con `robocopy` en ambos sentidos, sobrescrituras, renombrados (también solo de mayúsculas) y escrituras simultáneas.
- `tests\outage.ps1`: cortes de conexión a mitad de una copia y de una lectura. Comprueba que el programa recibe un error pronto, que no se queda colgado y que la unidad se recupera sola cuando vuelve el servidor.

### Medir el rendimiento

`tests\bench.ps1` mide lectura y listados. Con `-LatencyMs 15` añade un "ping" de 30 ms mediante `tests\LagProxy.cs`, para simular un NAS al que se accede por Internet o VPN:

```powershell
powershell -File tests\bench.ps1 -Rclone C:\ruta\rclone.exe -Work C:\temp\synodrive-bench -LatencyMs 15
```

### Publicar una versión

GitHub Actions (`.github/workflows/build.yml`) compila el programa en cada cambio y deja el `.exe` como artefacto. Para publicar una *release*:

1. Sube la versión en `src/SynoDrive.cs` (`AssemblyVersion` y `AssemblyFileVersion`) y en `assets/app.manifest`.
2. Crea y sube la etiqueta: `git tag v3.2.0` y luego `git push origin v3.2.0`.

El flujo comprueba que la etiqueta coincide con la versión del programa, genera el instalador con [Inno Setup](https://jrsoftware.org/isinfo.php) (`installer/SynoDrive.iss`), **lo prueba instalando y desinstalando en silencio**, y crea la release con el instalador, `SynoDrive.exe` y sus hashes SHA-256.

### Firma de código

El proyecto está preparado para la firma gratuita de [SignPath Foundation](https://signpath.org): consulta la [política de firma](CODE_SIGNING.md) y [cómo solicitarla](docs/solicitud-signpath.md). Los pasos de firma de GitHub Actions se activan solos al configurar las credenciales de SignPath.

## Estructura

| Ruta | Contenido |
|---|---|
| `src/SynoDrive.cs` | Interfaz: bandeja, configuración, instalación de WinFsp |
| `src/SynoFs.cs` | Cliente WebDAV y sistema de archivos sobre WinFsp |
| `assets/icon.ico` | Icono (generado con `tools/make-icon.ps1`) |
| `assets/app.manifest` | Manifiesto: nitidez con escalado de pantalla (DPI) |
| `installer/SynoDrive.iss` | Instalador con asistente (Inno Setup) |
| `.github/workflows/build.yml` | Compilación, instalador, pruebas, firma y releases |
| `.signpath/` | Configuración de la firma de código con SignPath |
| `tests/` | Herramienta de montaje sin interfaz y pruebas de extremo a extremo |

## Limitaciones conocidas

- Las fechas de modificación las pone el servidor al subir: WebDAV no permite fijarlas.
- Los permisos de Windows (ACL) no se trasladan al NAS: valen los permisos de tu usuario en el NAS.
- Sin conexión, la unidad no está disponible: no hay modo offline, por diseño.
- Los cambios hechos en el NAS desde otro equipo pueden tardar unos segundos en verse (hasta 15 s).

## Seguridad

La unidad solo es accesible para tu usuario, la contraseña se guarda cifrada (o no se guarda), las conexiones usan TLS 1.2/1.3 con validación de certificado y los certificados autofirmados se fijan por su huella. El detalle, los límites conocidos y cómo avisar de un fallo están en [SECURITY.md](SECURITY.md).

## Privacidad

SynoDrive no tiene telemetría, anuncios ni comprobación de actualizaciones. Solo se conecta al servidor WebDAV que configuras y, si pulsas *Instalar* en el aviso de WinFsp, a GitHub para descargarlo. Más detalle en la [política de firma](CODE_SIGNING.md#privacy-policy).

## Licencia

[MIT](LICENSE). WinFsp es © Bill Zissimopoulos y se distribuye bajo GPLv3 con excepción FLOSS, que permite usarlo desde programas de código abierto como este.

Proyecto independiente, sin relación con Synology Inc. "Synology" es una marca registrada de su titular.
