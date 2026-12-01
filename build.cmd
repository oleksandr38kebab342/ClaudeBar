@echo off
rem Builds ClaudeBar.exe with the C# compiler that ships with Windows (.NET Framework 4).
setlocal
cd /d "%~dp0"
taskkill /im ClaudeBar.exe /f >nul 2>&1
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:winexe /optimize+ /platform:anycpu ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll ^
  /win32icon:ClaudeBar.ico /out:ClaudeBar.exe ClaudeBar.cs
if errorlevel 1 exit /b 1
echo OK: ClaudeBar.exe
