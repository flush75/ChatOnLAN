@echo off
setlocal
cd /d "%~dp0"
set "DOTNET_ANDROID=dotnet"
if exist ".dotnet-android\metadata\workloads\10.0.200\InstalledWorkloads\android" set "DOTNET_ANDROID=%CD%\.dotnet-android\dotnet.exe"
echo === Tests Windows V0.1 ===
dotnet restore tests\Integration.csproj --configfile NuGet.Config --packages .packages
if errorlevel 1 exit /b 1
dotnet run --project tests\Integration.csproj --no-restore
if errorlevel 1 exit /b 1
echo === Interoperabilite du protocole commun .NET 8 / .NET 10 ===
dotnet restore validation\Interop\Interop.csproj --configfile NuGet.Config --packages .packages
if errorlevel 1 exit /b 1
dotnet run --project validation\Interop\Interop.csproj --no-restore
if errorlevel 1 exit /b 1
echo === Compilation de controle Android, sans generation APK ===
"%DOTNET_ANDROID%" restore android\ChatOnLAN.Android.csproj --configfile NuGet.Config --packages .packages
if errorlevel 1 exit /b 1
"%DOTNET_ANDROID%" build android\ChatOnLAN.Android.csproj --no-restore "-t:_ValidateLinkMode;_CheckNonIdealConfigurations;AndroidPrepareForBuild;Compile;_DefineBuildTargetAbis;_GenerateJavaStubs;_ManifestMerger" -p:DesignTimeBuild=false -c Release
if errorlevel 1 exit /b 1
echo Validation terminee.
exit /b 0
