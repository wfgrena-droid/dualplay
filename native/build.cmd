@echo off
setlocal
cd /d "%~dp0.."
if not defined VCToolsInstallDir (
  for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do call "%%i\VC\Auxiliary\Build\vcvars64.bat"
)
if not defined VCToolsInstallDir exit /b 1
if not exist native-build mkdir native-build
cl /nologo /std:c++20 /utf-8 /EHsc /O2 /MT /LD /W4 /DUNICODE /D_UNICODE /DWIN32_LEAN_AND_MEAN /DNOMINMAX /I "%WindowsSdkDir%Include\%WindowsSDKVersion%cppwinrt" /Fo:native-build\ native\display.cpp native\projection.cpp native\viewer_probe.cpp native\audio.cpp native\audio_mirror.cpp native\desktop.cpp native\audio_policy.cpp /link /OUT:native-build\DualPlay.Native.dll /IMPLIB:native-build\DualPlay.Native.lib user32.lib gdi32.lib dwmapi.lib d3d11.lib dxgi.lib d3dcompiler.lib windowsapp.lib ole32.lib mmdevapi.lib propsys.lib gdiplus.lib
exit /b %errorlevel%