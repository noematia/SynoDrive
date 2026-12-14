; Instalador clásico de SynoDrive (Inno Setup 6).
; Lo compila GitHub Actions en cada release:
;   ISCC /DAppVersion=3.2.0 /DWinFspMsi=C:\ruta\winfsp.msi installer\SynoDrive.iss
; Requiere bin\SynoDrive.exe ya compilado (build.bat).

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef WinFspMsi
  #define WinFspMsi ""
#endif

[Setup]
AppId={{8C5E2F3A-6B1D-4E7A-9C2F-5D3B1A7E4F90}
AppName=SynoDrive
AppVersion={#AppVersion}
AppVerName=SynoDrive {#AppVersion}
AppPublisher=SynoDrive (código abierto)
AppPublisherURL=https://github.com/noematia/SynoDrive
AppSupportURL=https://github.com/noematia/SynoDrive/issues
AppUpdatesURL=https://github.com/noematia/SynoDrive/releases
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\SynoDrive
DisableProgramGroupPage=yes
; Por defecto para todos los usuarios (Program Files); el asistente permite elegir "solo para mí".
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\bin
OutputBaseFilename=SynoDrive-Setup-{#AppVersion}
SetupIconFile=..\assets\icon.ico
UninstallDisplayIcon={app}\SynoDrive.exe
UninstallDisplayName=SynoDrive
LicenseFile=..\LICENSE
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
; Si SynoDrive está abierto, el asistente pide cerrarlo antes de instalar o desinstalar.
AppMutex=SynoDrive_SingleInstance
CloseApplications=yes

[Languages]
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\bin\SynoDrive.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
#if WinFspMsi != ""
Source: "{#WinFspMsi}"; DestDir: "{tmp}"; DestName: "winfsp.msi"; Flags: deleteafterinstall; Check: NeedsWinFsp
#endif

[Icons]
Name: "{autoprograms}\SynoDrive"; Filename: "{app}\SynoDrive.exe"; Comment: "Tu Synology como una unidad de Windows"
Name: "{autodesktop}\SynoDrive"; Filename: "{app}\SynoDrive.exe"; Tasks: desktopicon

[Run]
#if WinFspMsi != ""
; Driver WinFsp (gratuito, código abierto) solo si no está instalado.
Filename: "msiexec.exe"; Parameters: "/i ""{tmp}\winfsp.msi"" /passive /norestart"; StatusMsg: "Instalando el driver WinFsp..."; Verb: "runas"; Flags: shellexec waituntilterminated; Check: NeedsWinFsp
#endif
Filename: "{app}\SynoDrive.exe"; Description: "{cm:LaunchProgram,SynoDrive}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Registry]
; El arranque con Windows lo activa la propia app; aquí solo se limpia al desinstalar.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "SynoDrive"; ValueType: none; Flags: uninsdeletevalue

[Code]
function NeedsWinFsp: Boolean;
var
  Dir: String;
begin
  Result := not (RegQueryStringValue(HKLM32, 'SOFTWARE\WinFsp', 'InstallDir', Dir) and
                 FileExists(AddBackslash(Dir) + 'bin\winfsp-msil.dll'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    // SuppressibleMsgBox: en desinstalación silenciosa (/SUPPRESSMSGBOXES) responde "No" sin esperar
    if SuppressibleMsgBox('¿Borrar también tu configuración de SynoDrive (servidor, usuario y contraseña)?' + #13#10#13#10 +
              'Si vas a volver a instalarlo, elige No para conservarla.',
              mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
      DelTree(ExpandConstant('{localappdata}\SynoDrive'), True, True, True);
end;