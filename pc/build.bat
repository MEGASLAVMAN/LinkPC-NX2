@echo off
rem Builds DropLink.exe with the C# compiler that ships with Windows.
cd /d "%~dp0"
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /out:DropLink.exe /win32icon:DropLink.ico /resource:DropLink.ico,DropLink.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll DropLink.cs
