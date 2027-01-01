# Build and verify

Use Windows 11 x64, the .NET 10 SDK, PowerShell, and the Visual Studio **Desktop development with C++** workload with Windows SDK 10.0.26100.0 or later. The build looks up the installed x64 Visual C++ toolchain via vswhere and invokes C++ compilation before publishing the self-contained WPF application. No private config files, signing keys, or fireplace recordings are needed.

~~~powershell
.\build.ps1 -Output (Join-Path $PWD 'out\release')
ISCC.exe "/DBuildDirectory=$PWD\out\release" installer\DualPlay.iss
~~~

Install Inno Setup 6 separately if you need the setup executable. It writes to **out\packages**. MSIX packaging is optional and uses **packaging\build-msix.ps1**. Supply the certificate subject via **-Publisher** if building with a different package identity. Sign with your authorized certificate as a separate step. The installer and portable build work without the optional video playback dependency.

For local verification in an interactive session, run **DualPlay.exe --self-test out/self-test.json**. Run **DualPlay.exe --visual-test out/visual-en --language=en** and repeat with **ru** for Russian. Run **--test-display-modes** with an output JSON filename only when it is safe to temporarily change the active display layout. The audio and display tests need suitable Windows hardware. The test tools do not replace testing on other Windows versions or GPUs.

GitHub Actions checks language resource parity and builds the app and unsigned EXE installer. It uploads those outputs as workflow artifacts. Signing, publishing releases, graphics, and audio are outside the hosted build job.
