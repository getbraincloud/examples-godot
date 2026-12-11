@echo off
setlocal

rem Stop Godot's C# build from leaving MSBuild/compiler servers that keep the export from exiting.
set "MSBUILDDISABLENODEREUSE=1"
set "DOTNET_CLI_USE_MSBUILD_SERVER=0"
set "UseSharedCompilation=false"

rem Builds the CursorParty room server (headless Linux export) into a Docker image per brainCloud
rem environment and pushes it.
rem
rem   build_and_push.bat <env> [image]
rem     env    brainCloud environment the server talks to: prod, internal, internala, internalg,
rem            or all (those four). Any other name maps to api.<env>.braincloudservers.com.
rem     image  default: %ROOMSERVER_IMAGE%, else braincloudclientteam/godot.cursorparty.roomserver
rem
rem Each env is pushed as image:<env> with its S2S URL baked in. The server name and secret are not
rem in the image: brainCloud passes them to the container from that env's room server settings.
rem
rem Needs:
rem   GODOT   path to the Godot 4.7 .NET editor exe (falls back to godot on PATH), with the
rem           4.7 .NET Linux export templates installed
rem   Docker  running, and logged in to Docker Hub (or set DOCKERHUB_USERNAME + DOCKERHUB_TOKEN)

set "SERVER_DIR=%~dp0"
for %%I in ("%SERVER_DIR%..") do set "PROJECT_DIR=%%~fI"
set "OUT_DIR=%PROJECT_DIR%\build\roomserver"
set "PRESET=CursorParty_RoomServer"
set "BINARY=CursorPartyServer.x86_64"

set "ENVS=%~1"
if "%ENVS%"=="" (
    echo Usage: build_and_push.bat ^<prod^|internal^|internala^|internalg^|all^> [image]
    exit /b 1
)
if /i "%ENVS%"=="all" set "ENVS=internal internala internalg prod"

set "IMAGE=%~2"
if "%IMAGE%"=="" set "IMAGE=%ROOMSERVER_IMAGE%"
if "%IMAGE%"=="" set "IMAGE=braincloudclientteam/godot.cursorparty.roomserver"

if "%GODOT%"=="" (
    where godot >nul 2>nul || (
        echo GODOT is not set and godot is not on PATH. Set GODOT to the Godot 4.7 .NET editor exe.
        exit /b 1
    )
    set "GODOT=godot"
)

docker info >nul 2>nul || (
    echo Docker is not responding. Start or restart Docker Desktop, wait until it shows "Engine running", then try again.
    exit /b 1
)

echo === Exporting %PRESET% to %OUT_DIR%
if exist "%OUT_DIR%" rmdir /s /q "%OUT_DIR%"
mkdir "%OUT_DIR%"

rem Import first so a fresh checkout (no .godot folder) exports with its resources.
"%GODOT%" --headless --path "%PROJECT_DIR%" --import
"%GODOT%" --headless --path "%PROJECT_DIR%" --export-release "%PRESET%" "%OUT_DIR%\%BINARY%"
if not exist "%OUT_DIR%\%BINARY%" (
    echo Export failed: %OUT_DIR%\%BINARY% not found. Are the Godot .NET Linux export templates installed?
    exit /b 1
)

copy /y "%SERVER_DIR%Dockerfile" "%OUT_DIR%\Dockerfile" >nul || exit /b 1

if defined DOCKERHUB_TOKEN (
    echo === Logging in to Docker Hub as %DOCKERHUB_USERNAME%
    echo %DOCKERHUB_TOKEN%| docker login -u "%DOCKERHUB_USERNAME%" --password-stdin || exit /b 1
)

set "PUSHED="
for %%E in (%ENVS%) do (
    call :image %%E || exit /b 1
)

echo.
echo Pushed:%PUSHED%
echo In each environment's portal, point the room server at its image, container port 9000/tcp.
endlocal
exit /b 0

rem :image <env>
:image
set "BC_ENV=%~1"
if /i "%BC_ENV%"=="prod" (
    set "S2S_URL=https://api.braincloudservers.com/s2sdispatcher"
) else (
    set "S2S_URL=https://api.%BC_ENV%.braincloudservers.com/s2sdispatcher"
)

echo.
echo === Building %IMAGE%:%BC_ENV% (%S2S_URL%)
docker build --platform linux/amd64 --build-arg "BC_ENV=%BC_ENV%" --build-arg "S2S_URL=%S2S_URL%" -t "%IMAGE%:%BC_ENV%" "%OUT_DIR%" || exit /b 1

echo === Pushing %IMAGE%:%BC_ENV%
docker push "%IMAGE%:%BC_ENV%" || exit /b 1
set "PUSHED=%PUSHED% %IMAGE%:%BC_ENV%"
exit /b 0
