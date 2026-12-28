@echo off
setlocal
cd /d "%~dp0"
set "DOTNET_ANDROID=dotnet"
if exist ".dotnet-android\metadata\workloads\10.0.200\InstalledWorkloads\android" set "DOTNET_ANDROID=%CD%\.dotnet-android\dotnet.exe"
echo === Compilation APK ChatOnLAN V0.2 ===
"%DOTNET_ANDROID%" restore android\ChatOnLAN.Android.csproj --configfile NuGet.Config --packages .packages
if errorlevel 1 exit /b 1
"%DOTNET_ANDROID%" publish android\ChatOnLAN.Android.csproj --no-restore -c Release -p:AndroidPackageFormats=apk -o dist\android
if errorlevel 1 exit /b 1
if not exist "dist\android\com.chatonlan.app-Signed.apk" (
    echo ERREUR : APK signe introuvable.
    exit /b 1
)
copy /y "dist\android\com.chatonlan.app-Signed.apk" "ChatOnLAN-V0.2.apk" >nul
if errorlevel 1 exit /b 1
echo APK genere : %CD%\ChatOnLAN-V0.2.apk
exit /b 0
