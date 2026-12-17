@echo off
chcp 65001 >nul
setlocal

echo ==================================================
echo   Compilando BenchDiag (Windows)
echo ==================================================

set "PROJECT_PATH=%~dp0src\BenchDiag.Windows\BenchDiagWindows.csproj"

if not exist "%PROJECT_PATH%" (
    echo [ERRO] Ficheiro do projeto nao encontrado em:
    echo %PROJECT_PATH%
    pause
    exit /b 1
)

echo.
echo [1/2] A restaurar pacotes NuGet...
dotnet restore "%PROJECT_PATH%"
if errorlevel 1 (
    echo.
    echo [ERRO] Falha ao restaurar pacotes.
    pause
    exit /b 1
)

echo.
echo [2/2] A compilar o projeto (Debug)...
dotnet build "%PROJECT_PATH%" --no-restore -c Debug
if errorlevel 1 (
    echo.
    echo [ERRO] Falha na compilacao. Verifica as mensagens acima.
    pause
    exit /b 1
)

echo.
echo ==================================================
echo   Compilacao concluida com sucesso!
echo ==================================================
pause