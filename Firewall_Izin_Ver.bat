@echo off
chcp 65001 >nul
title SyncCast - Windows Guvenlik Duvari Port Izni
echo ============================================================
echo   SyncCast - Windows Guvenlik Duvari (Port 5858 TCP) Izni
echo ============================================================
echo.
echo Bu islem, ayni Wi-Fi veya Hotspot agindaki arkadaslarinin
echo telefonlarinin SyncCast sunucusuna baglanabilmesi icin
echo TCP 5858 portuna gelen baglanti kurali ekler.
echo.

net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Yonetici izni isteniyor...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

netsh advfirewall firewall delete rule name="SyncCast Audio Broadcast (TCP 5858)" >nul 2>&1
netsh advfirewall firewall add rule name="SyncCast Audio Broadcast (TCP 5858)" dir=in action=allow protocol=TCP localport=5858 profile=any

if %errorlevel% equ 0 (
    echo.
    echo [BASARILI] Port 5858 TCP icin guvenlik duvari kurali eklendi!
    echo Artik "Baslat.bat" ile SyncCast'i baslatip QR kodu okutabilirsiniz.
) else (
    echo.
    echo [HATA] Guvenlik duvari kurali eklenemedi.
)
echo.
pause
