@echo off
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize /out:AutoClicker.exe AutoClicker.cs
if errorlevel 1 (echo Build failed.) else (echo Built AutoClicker.exe)
if not "%1"=="nopause" pause