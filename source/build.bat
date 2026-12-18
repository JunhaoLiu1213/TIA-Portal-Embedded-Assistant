@echo off
chcp 936 >nul
setlocal
cd /d "%~dp0"

rem 博途安装目录：本机不是装在 D 盘时，先 set TIA_ROOT=C:\Program Files\Siemens\Automation\Portal V21
if not defined TIA_ROOT set "TIA_ROOT=D:\TIA-V21\Portal V21"

if not exist "%TIA_ROOT%\PublicAPI\V21\net48\Siemens.Engineering.Base.dll" (
    echo [ERROR] 找不到博途 Openness 程序集：
    echo         %TIA_ROOT%\PublicAPI\V21\net48
    echo         请先 set TIA_ROOT=你的博途安装目录，再重新运行本脚本。
    pause
    exit /b 1
)

echo [1/5] build add-in  ^(TIA_ROOT=%TIA_ROOT%^)
dotnet build TiaAssistant.AddIn.csproj -c Debug --nologo -p:TiaPortalRoot="%TIA_ROOT%" || goto :fail

echo [2/5] build pet host
dotnet build PetHost\TiaAssistant.PetHost.csproj -c Debug --nologo || goto :fail

echo [3/5] build tia bridge
dotnet build TiaBridge\TiaAssistant.TiaBridge.csproj -c Debug --nologo -p:TiaPortalRoot="%TIA_ROOT%" || goto :fail

echo [4/5] pack add-in
"%TIA_ROOT%\PublicAPI\V21\Siemens.Engineering.AddIn.Publisher.exe" -f "addin.publish.xml" -o "TiaAssistant.addin" -p "tia-addin" -c || goto :fail

echo [5/5] stage dist
if not exist "dist" mkdir "dist"
copy /Y "TiaAssistant.addin" "dist\TiaAssistant.addin" >nul
copy /Y "PetHost\bin\Debug\net48\TiaAssistant.PetHost.exe" "dist\TiaAssistant.PetHost.exe" >nul
copy /Y "PetHost\bin\Debug\net48\TiaAssistant.PetHost.exe.config" "dist\TiaAssistant.PetHost.exe.config" >nul
copy /Y "TiaBridge\bin\Debug\net48\TiaAssistant.TiaBridge.exe" "dist\TiaAssistant.TiaBridge.exe" >nul
if exist "TiaBridge\bin\Debug\net48\TiaAssistant.TiaBridge.exe.config" copy /Y "TiaBridge\bin\Debug\net48\TiaAssistant.TiaBridge.exe.config" "dist\TiaAssistant.TiaBridge.exe.config" >nul

echo.
echo [OK] dist\TiaAssistant.addin
echo [OK] dist\TiaAssistant.PetHost.exe
echo [OK] dist\TiaAssistant.TiaBridge.exe
pause
exit /b 0

:fail
echo.
echo [FAILED]
pause
exit /b 1
