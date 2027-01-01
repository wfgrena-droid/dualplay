@echo off
setlocal
cd /d "%~dp0..\.."
if not defined VCToolsInstallDir (
  for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do call "%%i\VC\Auxiliary\Build\vcvars64.bat"
)
if not defined VCToolsInstallDir exit /b 1
if not exist out\v0.6.0\experiment mkdir out\v0.6.0\experiment
set "DP_QA=out\v0.6.0\experiment"
cl /nologo /std:c++20 /utf-8 /EHsc /O2 /MT /LD /DDP_EXPERIMENT /DUNICODE /D_UNICODE /DWIN32_LEAN_AND_MEAN /DNOMINMAX /I "%WindowsSdkDir%Include\%WindowsSDKVersion%cppwinrt" /Fo:"%DP_QA%\\" native\projection.cpp native\display.cpp /link /OUT:"%DP_QA%\dualplay-experiment.dll" /IMPLIB:"%DP_QA%\dualplay-experiment.lib" user32.lib gdi32.lib d3d11.lib dxgi.lib d3dcompiler.lib windowsapp.lib ole32.lib gdiplus.lib
if errorlevel 1 exit /b 1
cl /nologo /std:c++20 /utf-8 /EHsc /O2 /MT /DUNICODE /D_UNICODE /DWIN32_LEAN_AND_MEAN /DNOMINMAX /Fo:"%DP_QA%\\" /Fe:"%DP_QA%\compare.exe" native\tests\high-rate.cpp /link user32.lib d3d11.lib dxgi.lib d3dcompiler.lib runtimeobject.lib
exit /b %errorlevel%
