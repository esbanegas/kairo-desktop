@echo off
setlocal EnableDelayedExpansion
REM ============================================================================
REM F1 - Web servida por el backend (docs/acceso-web-y-servicio/fases/F1-web-en-backend.md)
REM
REM Compila la web de red local (acg-web: pnpm run build:lan -> dist-lan) y la copia a
REM <publish>\wwwroot del backend. Asi la llevan el instalador ([Files] copia publish\*
REM a {app}\api) y backend.zip, sin claves nuevas en el manifiesto (D-02).
REM
REM Uso: call web-into-backend.bat "<carpeta acg-web>" "<carpeta publish del backend>"
REM Exit 1 si algo falla; quien llama aborta el build.
REM
REM No se copian:
REM   api\                      datos de ejemplo de public/ (en el backend quedarian bajo /api)
REM   staticwebapp.config.json  configuracion de Azure Static Web Apps
REM Se conserva wwwroot\SwaggerUI del backend (robocopy sin /MIR no borra nada).
REM ============================================================================
set "WEB_SRC=%~1"
set "WEB_PUBLISH=%~2"
if "%WEB_SRC%"=="" goto :usage
if "%WEB_PUBLISH%"=="" goto :usage

echo [INFO] F1: compilando la web de red local ^(build:lan^)...
pushd "%WEB_SRC%"
call pnpm run build:lan
set "WEB_RC=!ERRORLEVEL!"
popd
if not "!WEB_RC!"=="0" (
    echo [ERROR] Fallo la build de la web ^(pnpm run build:lan^).
    exit /b 1
)
if not exist "%WEB_SRC%\dist-lan\index.html" (
    echo [ERROR] La build de la web no genero dist-lan\index.html.
    exit /b 1
)

robocopy "%WEB_SRC%\dist-lan" "%WEB_PUBLISH%\wwwroot" /E /NFL /NDL /NJH /NJS /NP /NS /NC /XD api /XF staticwebapp.config.json >nul
if !ERRORLEVEL! GEQ 8 (
    echo [ERROR] No se pudo copiar la web a "%WEB_PUBLISH%\wwwroot" ^(robocopy !ERRORLEVEL!^).
    exit /b 1
)
if not exist "%WEB_PUBLISH%\wwwroot\index.html" (
    echo [ERROR] wwwroot\index.html no quedo en la publicacion del backend.
    exit /b 1
)
echo [OK] Web de red local copiada a wwwroot del backend.
exit /b 0

:usage
echo Uso: web-into-backend.bat "^<carpeta acg-web^>" "^<carpeta publish del backend^>"
exit /b 1
