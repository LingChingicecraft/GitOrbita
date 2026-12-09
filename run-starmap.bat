@echo off
setlocal
set "ROOT=%~dp0"
set "EXE=%ROOT%Desktop\bin\Release\net10.0\GitOrbita.Desktop.exe"
set "PARAMS=%ROOT%starmap.json"

if not exist "%EXE%" (
  echo [!] Desktop has not been built yet.
  echo     Run: dotnet build "%ROOT%Desktop\Desktop.csproj" -c Release
  pause
  exit /b 1
)

rem Close a running instance so parameters are reloaded and DLLs are unlocked.
taskkill /IM GitOrbita.Desktop.exe /F >nul 2>nul

rem Extra arguments are passed through, e.g.:
rem   run-starmap.bat --repo C:\path\to\repo
start "" "%EXE%" --starmap "%PARAMS%" %*

endlocal
