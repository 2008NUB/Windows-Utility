@echo off
rem Builds the release CloudFileRefresher.exe and puts it in this folder.
rem Double-click it, or run "build.cmd --skip-tests --no-pause" from a script.
rem Needs the .NET 10 SDK: https://dotnet.microsoft.com/download/dotnet/10.0
setlocal EnableExtensions

set "SKIP_TESTS="
set "NO_PAUSE="
:args
if "%~1"=="" goto args_done
if /i "%~1"=="--skip-tests" set "SKIP_TESTS=1"
if /i "%~1"=="--no-pause" set "NO_PAUSE=1"
shift
goto args
:args_done

rem pushd also works when this folder is on a network share (\\server\...).
pushd "%~dp0" || (echo Could not open the folder "%~dp0". & set "RC=1" & goto end)

where dotnet >nul 2>nul
if errorlevel 1 (
  echo The .NET SDK was not found. Install the .NET 10 SDK from
  echo https://dotnet.microsoft.com/download/dotnet/10.0 and run this again.
  set "RC=1" & goto done
)

if not defined SKIP_TESTS (
  echo Running tests...
  dotnet test tests\CloudFileRefresher.Tests -c Release --nologo
  if errorlevel 1 (echo Tests failed, so the exe was not updated. & set "RC=1" & goto done)
)

echo Building the release exe...
if exist publish rmdir /s /q publish
dotnet publish src\CloudFileRefresher\CloudFileRefresher.csproj -c Release -r win-x64 --nologo ^
  --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=true -o publish
if errorlevel 1 (echo The build failed, so the exe was not updated. & set "RC=1" & goto done)

copy /y publish\CloudFileRefresher.exe CloudFileRefresher.exe >nul
if errorlevel 1 (
  echo Could not replace CloudFileRefresher.exe. Close the app if it is open, then run this again.
  set "RC=1" & goto done
)

echo.
echo Done: %CD%\CloudFileRefresher.exe
set "RC=0"

:done
popd
:end
if not defined NO_PAUSE pause
exit /b %RC%
