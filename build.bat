@echo off
rem Compila SynoDrive.exe con el compilador de C# que trae Windows (.NET Framework 4.x).
rem Requisito: WinFsp instalado (https://winfsp.dev), se usa su libreria winfsp-msil.dll.
setlocal
cd /d "%~dp0"

set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"

set "WINFSP="
for /f "tokens=2,*" %%a in ('reg query "HKLM\SOFTWARE\WOW6432Node\WinFsp" /v InstallDir 2^>nul ^| find "InstallDir"') do set "WINFSP=%%b"
if not defined WINFSP for /f "tokens=2,*" %%a in ('reg query "HKLM\SOFTWARE\WinFsp" /v InstallDir 2^>nul ^| find "InstallDir"') do set "WINFSP=%%b"
if not defined WINFSP (
  echo No se encuentra WinFsp. Instalalo desde https://winfsp.dev/rel/ y vuelve a compilar.
  exit /b 1
)

if not exist assets\icon.ico powershell -NoProfile -ExecutionPolicy Bypass -File tools\make-icon.ps1
if not exist bin mkdir bin

"%CSC%" /nologo /codepage:65001 /target:winexe /optimize+ /platform:anycpu ^
  /win32icon:assets\icon.ico /win32manifest:assets\app.manifest /resource:assets\icon.ico,SynoDrive.icon.ico ^
  /out:bin\SynoDrive.exe ^
  /r:"%WINFSP%bin\winfsp-msil.dll" ^
  /r:System.Security.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Xml.dll ^
  src\*.cs
if errorlevel 1 exit /b 1
echo Listo: bin\SynoDrive.exe
