@echo off
REM Builds SimpleOpenVpnClient.exe with the C# compiler that ships with Windows (no Visual Studio needed).
REM If an official OpenVPN-*.msi is in deps\, it is embedded -> ONE self-contained exe, works offline.
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set RES=
for %%f in (deps\OpenVPN-*.msi) do set RES=/resource:"%%f,OpenVPN-core.msi"
if defined RES (echo Embedding OpenVPN core: %RES%) else (echo No MSI in deps\ - building without embedded core)
"%CSC%" /nologo /target:winexe /platform:x64 /optimize+ /out:SimpleOpenVpnClient.exe /win32icon:app.ico /resource:assets\icon-on.ico,icon-on.ico /resource:assets\icon-busy.ico,icon-busy.ico /resource:assets\icon-idle.ico,icon-idle.ico /win32manifest:app.manifest %RES% /reference:System.Windows.Forms.dll /reference:System.Drawing.dll src\SimpleOpenVpnClient.cs
if errorlevel 1 (echo Build FAILED & exit /b 1)
echo Built SimpleOpenVpnClient.exe
