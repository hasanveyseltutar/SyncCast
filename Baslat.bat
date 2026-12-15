@echo off
chcp 65001 >nul
title SyncCast - Coklu Cihaz Senkron Ses Yayin Sistemi
cd /d "%~dp0"

set "EXE=bin\Release\net10.0\SyncCast.exe"
set "PORT=5858"

if not exist "%EXE%" (
    echo [SyncCast] Ilk calistirma icin proje derleniyor...
    dotnet build SyncCast.csproj -c Release
    if errorlevel 1 (
        echo [HATA] Derleme basarisiz oldu. .NET 10 SDK kurulu oldugundan emin olun.
        pause
        exit /b 1
    )
)

echo.
echo [SyncCast] Sunucu port %PORT% uzerinde baslatiliyor...
echo [SyncCast] Kontrol paneli tarayicida acilacak: http://localhost:%PORT%
echo [IPUCU] Telefonlar baglanamazsa "Firewall_Izin_Ver.bat" dosyasini bir kez calistirin.
echo.

start "" cmd /c "timeout /t 2 /nobreak >nul && start http://localhost:%PORT%"
"%EXE%" --port %PORT%
if errorlevel 1 (
    echo.
    echo [SyncCast] Beklenmedik bir hata ile kapandi.
    pause
)
