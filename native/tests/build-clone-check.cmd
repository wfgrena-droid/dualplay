@echo off
setlocal
cd /d "%~dp0..\.."
if not defined VCToolsInstallDir (
  for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do call "%%i\VC\Auxiliary\Build\vcvars64.bat"
)
if not defined VCToolsInstallDir exit /b 1
if not exist out\v0.6.0\diagnostics mkdir out\v0.6.0\diagnostics
cl /nologo /std:c++20 /utf-8 /EHsc /O2 /MT /DUNICODE /D_UNICODE /DWIN32_LEAN_AND_MEAN /DNOMINMAX /Fo:out\v0.6.0\diagnostics\ /Fe:out\v0.6.0\diagnostics\clone-check.exe native\tests\clone-check.cpp /link user32.lib
exit /b %errorlevel%
