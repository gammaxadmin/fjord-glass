@echo off
rem Builds dist\TelegramFjordGlass-Setup.exe with the C# compiler that ships with Windows.
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo C# compiler not found: %CSC%
  exit /b 1
)
if not exist dist mkdir dist
"%CSC%" /nologo /target:winexe /platform:x64 /optimize+ /out:dist\TelegramFjordGlass-Setup.exe /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll src\TelegramFjordGlass.cs
if errorlevel 1 exit /b 1
echo Built dist\TelegramFjordGlass-Setup.exe
