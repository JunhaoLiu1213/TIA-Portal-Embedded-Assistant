@echo off
chcp 936 >nul
setlocal
set "ADDIN=%APPDATA%\Siemens\Automation\Portal V21\UserAddIns\TiaAssistant.addin"
set "PET=%APPDATA%\TiaAssistant"

echo 关闭桌宠与网关进程...
taskkill /IM TiaAssistant.PetHost.exe /F >nul 2>&1
taskkill /IM TiaAssistant.TiaBridge.exe /F >nul 2>&1

if exist "%ADDIN%" (
    del /Q "%ADDIN%" >nul 2>&1
    echo [OK] 已移除博途加载项
) else (
    echo [INFO] 博途加载项本来就没装
)

if exist "%PET%\TiaAssistant.PetHost.exe" del /Q "%PET%\TiaAssistant.PetHost.exe" >nul 2>&1
if exist "%PET%\TiaAssistant.PetHost.exe.config" del /Q "%PET%\TiaAssistant.PetHost.exe.config" >nul 2>&1
if exist "%PET%\TiaAssistant.TiaBridge.exe" del /Q "%PET%\TiaAssistant.TiaBridge.exe" >nul 2>&1
if exist "%PET%\TiaAssistant.TiaBridge.exe.config" del /Q "%PET%\TiaAssistant.TiaBridge.exe.config" >nul 2>&1
echo [OK] 已移除桌宠与网关可执行文件

choice /C YN /M "是否同时移除签名证书信任（不影响其他软件）"
if errorlevel 2 goto :keepdata
if errorlevel 1 (
    certutil -delstore -user Root "49faad1f4a6db017fdc92f4c7925c24b4466dfaa" >nul 2>&1
    echo [OK] 已移除证书信任
)

:keepdata
echo.
echo [INFO] %APPDATA%\TiaAssistant 里的配置（agents.json）和导出文件都保留。
echo        要彻底清理请手动删除该目录，或删除 %PET%\characters。
echo.
echo 重启 TIA Portal 后生效。
pause
exit /b 0
