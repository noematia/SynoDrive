# Cómo solicitar la firma gratuita a SignPath Foundation

SignPath Foundation da certificados de firma de código **gratis a proyectos open source**. Con el programa firmado, Windows muestra un editor verificado (SignPath Foundation) en vez de "Editor desconocido", y el aviso de SmartScreen desaparece a medida que el certificado gana reputación.

El repositorio ya está preparado:
- Licencia MIT, aprobada por la OSI.
- Política de firma publicada: [`CODE_SIGNING.md`](../CODE_SIGNING.md).
- Compilación automática y pública con GitHub Actions, con los pasos de firma ya escritos. Se activan solos al configurar las credenciales.
- Configuraciones de artefactos para SignPath en [`.signpath/artifact-configurations/`](../.signpath/artifact-configurations/).
- Al menos una release publicada.

## 1. Antes de solicitar

- [ ] Activa la **verificación en dos pasos** en tu cuenta de GitHub (Settings → Password and authentication). SignPath la exige a todo el equipo.
- [ ] Comprueba que la última release se compiló bien en GitHub Actions.
- [ ] Opcional, pero ayuda: añade al repositorio una descripción y *topics* (`webdav`, `synology`, `windows`, `winfsp`, `network-drive`).

## 2. Enviar la solicitud

Entra en **https://signpath.org/apply** y rellena el formulario. Estas son las respuestas sugeridas; el formulario está en inglés:

| Campo | Respuesta |
|---|---|
| Project name | SynoDrive |
| Repository URL | https://github.com/noematia/SynoDrive |
| Homepage | https://github.com/noematia/SynoDrive |
| License | MIT |
| Code signing policy URL | https://github.com/noematia/SynoDrive/blob/main/CODE_SIGNING.md |
| Build system | GitHub Actions (`.github/workflows/build.yml`) |
| Artifacts to sign | `SynoDrive.exe` (Windows application, .NET Framework) and `SynoDrive-Setup-<version>.exe` (Inno Setup installer) |

**Project description:**

> SynoDrive is a free, open-source Windows application that mounts a WebDAV share (for example a Synology NAS) as a regular drive letter in File Explorer. It implements its own file system on top of the WinFsp driver with synchronous uploads, so copies only complete once the data is on the server. It is an ad-free alternative to commercial tools. Licensed under MIT, built exclusively with GitHub Actions from the public repository.

**Why do you need code signing?**

> SynoDrive is distributed as a Windows executable and installer. Without a signature, Windows SmartScreen warns every user and shows "Unknown publisher", which is a barrier for non-technical users and makes it harder for them to trust that the binary matches the public source code.

Datos de contacto: tu nombre y tu correo. Los pones tú en el formulario; no van en el repositorio.

## 3. Cuando te acepten

SignPath te dará acceso a su web con una organización y un proyecto. Allí:

1. **Proyecto:** comprueba que su *slug* es `SynoDrive`. Si es otro, crea en GitHub la variable `SIGNPATH_PROJECT_SLUG` con ese valor.
2. **Configuraciones de artefactos:** crea dos, con los *slugs* `exe` e `installer`, y pega en cada una el contenido de [`exe.xml`](../.signpath/artifact-configurations/exe.xml) e [`installer.xml`](../.signpath/artifact-configurations/installer.xml).
3. **Políticas de firma:** deben llamarse `release-signing` (releases, con aprobación manual) y `test-signing` (el resto de compilaciones).
4. **Conecta GitHub:** instala la integración *SignPath GitHub App* en el repositorio, como indica SignPath, y añade GitHub Actions como origen de confianza.
5. **Credenciales:** crea un usuario de CI en SignPath, copia su API token y, en GitHub, en el repositorio → *Settings → Secrets and variables → Actions*:
   - **Secrets** → `SIGNPATH_API_TOKEN` = el token.
   - **Variables** → `SIGNPATH_ORGANIZATION_ID` = el ID de tu organización en SignPath.

A partir de ahí, cada etiqueta `vX.Y.Z` compila, envía a firmar el programa y el instalador, espera tu aprobación en SignPath y publica la release ya firmada.

## 4. Comprobar la firma

Tras la primera release firmada, en Windows: clic derecho en el `.exe` → *Propiedades* → pestaña **Firmas digitales**. Debe aparecer *SignPath Foundation*.
