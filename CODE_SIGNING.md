# Code signing policy

Free code signing provided by [SignPath.io](https://signpath.io), certificate by [SignPath Foundation](https://signpath.org).

*(Firma de código gratuita proporcionada por SignPath.io, certificado de SignPath Foundation. Versión en español más abajo.)*

## What is signed

- `SynoDrive.exe`: the application, built from the source code in this repository.
- `SynoDrive-Setup-<version>.exe`: the installer, built with [Inno Setup](https://jrsoftware.org/isinfo.php) from [`installer/SynoDrive.iss`](installer/SynoDrive.iss).

Both are built **only** by the public GitHub Actions workflow [`.github/workflows/build.yml`](.github/workflows/build.yml) from a tagged commit, and submitted for signing from there. Nothing built on a developer machine is ever signed.

The installer bundles the official, unmodified [WinFsp](https://winfsp.dev) installer (`winfsp-*.msi`), downloaded during the build from the [official WinFsp releases](https://github.com/winfsp/winfsp/releases) and verified to carry its publisher's own valid signature (Navimatics LLC). It is not re-signed by this project.

## Team roles

| Role | Members |
|---|---|
| Committers and reviewers | [@noematia](https://github.com/noematia) |
| Approvers | [@noematia](https://github.com/noematia) |

All team members use multi-factor authentication on GitHub and SignPath.

Every release signing request must be approved manually by an approver. Test-signing (non-release builds) uses a separate policy.

## Privacy policy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

Specifically, SynoDrive only connects to:

- **The WebDAV server configured by the user** (for example, their own Synology NAS), to list, read and write the user's files.
- **GitHub (`api.github.com`, `github.com`)**, only when the user clicks *Install* in the "WinFsp is required" dialog, to download the official WinFsp installer.

SynoDrive contains no telemetry, analytics, advertising or update checks. Settings are stored locally in `%LOCALAPPDATA%\SynoDrive`; the password, if the user chooses to save it, is encrypted with Windows DPAPI for the current user.

---

## Política de firma de código (español)

Firma de código gratuita proporcionada por [SignPath.io](https://signpath.io), certificado de [SignPath Foundation](https://signpath.org).

- **Qué se firma:** `SynoDrive.exe` y el instalador `SynoDrive-Setup-<versión>.exe`. Ambos los compila únicamente GitHub Actions a partir del código público de este repositorio. Nunca se firma nada compilado en un PC personal.
- **WinFsp:** el instalador incluye el instalador oficial de WinFsp sin modificar, firmado por su propio autor (Navimatics LLC). Este proyecto no lo vuelve a firmar.
- **Equipo:** [@noematia](https://github.com/noematia) es responsable del código, de las revisiones y de aprobar cada firma de release. Todos los miembros usan verificación en dos pasos.
- **Privacidad:** el programa no envía información a otros sistemas salvo que lo pida expresamente el usuario. Solo se conecta al servidor WebDAV que configura el usuario y, si este pulsa *Instalar* en el aviso de WinFsp, a GitHub para descargarlo. Sin telemetría, sin anuncios y sin comprobación de actualizaciones.
