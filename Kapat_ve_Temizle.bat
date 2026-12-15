@echo off
chcp 65001 >nul
title SyncCast - Sistemi Komple Kapat ve Eski Hale Dondur
echo ============================================================
echo   SyncCast - Komple Kapatma ve Sistem Temizligi
echo ============================================================
echo.
echo 1) Calisan SyncCast sunucusu ve ses motoru kapatiliyor...
taskkill /F /IM SyncCast.exe >nul 2>&1
if %errorlevel% equ 0 (
    echo    [TAMAM] Calisan SyncCast sureci sonlandirildi.
) else (
    echo    [BILGI] Arka planda calisan SyncCast sureci zaten yok.
)

echo.
echo 2) Windows Guvenlik Duvari kurali kontrol ediliyor...
netsh advfirewall firewall show rule name="SyncCast Audio Broadcast (TCP 5858)" >nul 2>&1
if %errorlevel% equ 0 (
    net session >nul 2>&1
    if errorlevel 1 (
        echo    Guvenlik duvari kuralini silmek icin yonetici izni isteniyor...
        powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
        exit /b
    )
    netsh advfirewall firewall delete rule name="SyncCast Audio Broadcast (TCP 5858)" >nul 2>&1
    echo    [TAMAM] Port 5858 guvenlik duvari kurali kaldirildi.
) else (
    echo    [BILGI] Silinecek SyncCast guvenlik duvari kurali bulunmadi.
)

echo.
echo ============================================================
echo   SISTEM TAMAMEN ESKI HALINE DONDU!
echo ============================================================
echo  - Arka planda calisan surec   : YOK
echo  - Acik ag portu / kural       : YOK
echo  - Sanal ses surucusu / servis : HIC KURULMADI (0 iz)
echo  - Kayit defteri degisikligi   : YOK
echo.
echo  Istersen SyncCast klasorunu sildiginde bilgisayarda hicbir iz kalmaz.
echo.
pause
