@echo off
cd /d "%~dp0"
setlocal

REM --- Windows MIDI Services (Midi2) package ---
REM The Windows.Devices.Midi2 NuGet package is NOT on nuget.org. It is
REM distributed with the microsoft/MIDI GitHub releases. Download it once
REM into packages\ so restore can find it (see nuget.config). The package
REM is about 101 MB. The project multi-targets: the Windows target
REM (net10.0-windows10.0.26100.0) includes the Midi2 transport, the
REM portable target (net10.0) does not. If the package cannot be
REM downloaded, build the portable target instead so the app still works.
set "MIDI2_PKG=Windows.Devices.Midi2.0.99.107-preview.15.nupkg"
set "MIDI2_URL=https://github.com/microsoft/MIDI/releases/download/inbox-preview-15/%MIDI2_PKG%"
set "TFM=net10.0-windows10.0.26100.0"
set "MIDI2_ARGS=-p:KordTabEnableMidi2=true"
if not exist packages mkdir packages
if not exist "packages\%MIDI2_PKG%" call :download_midi2
if not exist "packages\%MIDI2_PKG%" (
  set "TFM=net10.0"
  set "MIDI2_ARGS="
)

echo.
echo Building KordTab (%TFM%)... This can take a few minutes.
echo Full build output is being written to build.log
dotnet publish -c Release -r win-x64 --self-contained -f %TFM% -o bin\win-x64 %MIDI2_ARGS% > build.log 2>&1
if errorlevel 1 (
  echo.
  echo Build failed. Last lines of build.log:
  echo.
  powershell -NoProfile -Command "Get-Content build.log -Tail 25"
  echo.
  echo Full output is in build.log
  echo The terminal will stay open.
  cmd /k
)
REM --- Bundled FluidSynth runtime (built-in synth) ---
REM The built-in synth loads fluidsynth.dll from beside the exe.
REM Bundled from the official FluidSynth 2.6.3 Windows x64 build,
REM where the library is named libfluidsynth-3.dll; it is stored
REM under the name the loader probes for, with its one non-system
REM dependency, sndfile.dll.
copy /y "Native\win-x64\fluidsynth.dll" "bin\win-x64\" >nul
copy /y "Native\win-x64\sndfile.dll" "bin\win-x64\" >nul
copy /y "Native\win-x64\NOTICES.txt" "bin\win-x64\" >nul
echo.
echo Done. Run bin\win-x64\KordTab.exe
if "%TFM%"=="net10.0-windows10.0.26100.0" (
  echo Windows MIDI 2.0 support is ENABLED in this build.
) else (
  echo Windows MIDI 2.0 support is NOT in this build (Midi2 package missing).
)
echo.
echo The terminal will stay open. Type bin\win-x64\KordTab.exe to run the app.
cmd /k

:download_midi2
echo Downloading Windows.Devices.Midi2 package (about 101 MB) ...
curl.exe -L -o "packages\%MIDI2_PKG%" "%MIDI2_URL%"
if errorlevel 1 (
  echo.
  echo WARNING: Could not download the Midi2 package. Building WITHOUT
  echo Windows MIDI 2.0 support. MIDI 1.0 output and MIDI file export
  echo still work. To enable MIDI 2.0 later, download
  echo   %MIDI2_URL%
  echo into the packages\ folder and run build.bat again.
  echo.
  del "packages\%MIDI2_PKG%" 2>nul
)
exit /b 0
