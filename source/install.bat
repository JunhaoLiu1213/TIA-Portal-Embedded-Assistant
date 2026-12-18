@echo off
chcp 936 >nul
setlocal enabledelayedexpansion
cd /d "%~dp0"

set "ADDIN_DEST=%APPDATA%\Siemens\Automation\Portal V21\UserAddIns"
set "PET_DEST=%APPDATA%\TiaAssistant"

echo ==========================================
echo   博途 PLC 学习助手 · 安装
echo ==========================================
echo.

if not exist "dist\TiaAssistant.addin" (
    echo [ERROR] 缺少 dist\TiaAssistant.addin
    echo         请先运行 build.bat，或使用交付包里的 dist 目录。
    pause
    exit /b 1
)
if not exist "dist\TiaAssistant.PetHost.exe" (
    echo [ERROR] 缺少 dist\TiaAssistant.PetHost.exe
    pause
    exit /b 1
)
if not exist "dist\TiaAssistant.TiaBridge.exe" (
    echo [ERROR] 缺少 dist\TiaAssistant.TiaBridge.exe
    pause
    exit /b 1
)

rem -- 1. 环境检查（只提示，不阻断）----------------------------
set "REL="
for /f "tokens=3" %%A in ('reg query "HKLM\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full" /v Release 2^>nul ^| findstr /i "Release"') do set "REL=%%A"
if defined REL (
    if !REL! LSS 528040 (
        echo [WARN] 检测到 .NET Framework 版本偏低（Release=!REL!，需要 4.8 / 528040 以上）。
        echo        桌宠可能无法启动，请先安装 .NET Framework 4.8。
        echo.
    ) else (
        echo [OK]   .NET Framework 4.8 已就绪
    )
) else (
    echo [WARN] 未能检测 .NET Framework 4.8，若桌宠启动失败请先安装它。
    echo.
)

if not exist "%APPDATA%\Siemens\Automation\Portal V21" (
    echo [WARN] 没找到博途 V21 的用户配置目录：
    echo        %APPDATA%\Siemens\Automation\Portal V21
    echo        确认本机装的是 TIA Portal V21（其他版本请改脚本里的 Portal V21）。
    echo.
)

rem -- 2. 复制文件 --------------------------------------------
if not exist "%ADDIN_DEST%" mkdir "%ADDIN_DEST%" 2>nul
if not exist "%PET_DEST%" mkdir "%PET_DEST%" 2>nul

copy /Y "dist\TiaAssistant.addin" "%ADDIN_DEST%\TiaAssistant.addin" >nul || goto :fail
copy /Y "dist\TiaAssistant.PetHost.exe" "%PET_DEST%\TiaAssistant.PetHost.exe" >nul || goto :fail
copy /Y "dist\TiaAssistant.PetHost.exe.config" "%PET_DEST%\TiaAssistant.PetHost.exe.config" >nul || goto :fail
copy /Y "dist\TiaAssistant.TiaBridge.exe" "%PET_DEST%\TiaAssistant.TiaBridge.exe" >nul || goto :fail
if exist "dist\TiaAssistant.TiaBridge.exe.config" copy /Y "dist\TiaAssistant.TiaBridge.exe.config" "%PET_DEST%\TiaAssistant.TiaBridge.exe.config" >nul || goto :fail

echo [OK]   插头已复制：
echo        %ADDIN_DEST%\TiaAssistant.addin
echo        %PET_DEST%\TiaAssistant.PetHost.exe
echo        %PET_DEST%\TiaAssistant.TiaBridge.exe
echo.

rem -- 3. 信任签名证书（只影响当前用户，不需要管理员）----------
if exist "signing.cer" (
    copy /Y "signing.cer" "%PET_DEST%\signing.cer" >nul
    certutil -addstore -user Root "signing.cer" >nul 2>&1
    if errorlevel 1 (
        echo [WARN] 证书自动导入失败。若博途提示“加载项未受信任”，
        echo        请右键 signing.cer → 安装证书 → 当前用户 → 受信任的根证书颁发机构。
    ) else (
        echo [OK]   已将 signing.cer 导入“当前用户 / 受信任的根证书颁发机构”
    )
) else (
    echo [INFO] 目录里没有 signing.cer，跳过证书信任步骤。
)
echo.

rem -- 4. 使用前提提醒 ----------------------------------------
echo 接下来还需要：
echo   1^) 当前 Windows 账号加入用户组 “Siemens TIA Openness”（加完注销重登）
echo   2^) 重启 TIA Portal V21，打开一个工程
echo   3^) 左上项目树右键 → “博途学习助手” → “打开学习助手”
echo.
echo 详细步骤见交付包里的 01-安装与首次运行.md
echo.
pause
exit /b 0

:fail
echo.
echo [FAILED] 复制失败，请检查文件是否被占用（关闭博途和桌宠后重试）。
pause
exit /b 1
