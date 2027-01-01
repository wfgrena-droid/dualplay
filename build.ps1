param(
    [string]$Dotnet = 'dotnet',
    [string]$Output = (Join-Path $PSScriptRoot 'out/win-x64')
)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    & (Join-Path $PSScriptRoot 'native/build.cmd')
    if ($LASTEXITCODE -ne 0) { throw 'Native build failed.' }
    & $Dotnet publish DualPlay.csproj -c Release -r win-x64 --self-contained true -p:DebugType=none -o $Output
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }

    Copy-Item LICENSE, THIRD_PARTY_NOTICES.md -Destination $Output
    $noticeDir = Join-Path $Output 'licenses'
    New-Item -ItemType Directory -Force $noticeDir | Out-Null
    Copy-Item licenses/* -Destination $noticeDir

    $assets = Get-Content obj/project.assets.json -Raw | ConvertFrom-Json
    $packageFolders = $assets.packageFolders.PSObject.Properties.Name
    $runtimeConfig = Get-Content (Join-Path $Output 'DualPlay.runtimeconfig.json') -Raw | ConvertFrom-Json
    foreach ($framework in $runtimeConfig.runtimeOptions.includedFrameworks) {
        $package = $framework.name.ToLowerInvariant() + '.runtime.win-x64/' + $framework.version
        $pack = $packageFolders | ForEach-Object { Join-Path $_ $package } |
            Where-Object { Test-Path $_ -PathType Container } | Select-Object -First 1
        if (!$pack) { throw "Runtime package for $($framework.name) was not found." }

        $license = Get-ChildItem $pack -File | Where-Object BaseName -EQ 'LICENSE' | Select-Object -First 1
        if (!$license) { throw "License for $($framework.name) was not found." }
        Copy-Item $license.FullName (Join-Path $noticeDir "$($framework.name)-LICENSE.txt")

        $notices = Join-Path $pack 'THIRD-PARTY-NOTICES.TXT'
        if (Test-Path $notices -PathType Leaf) {
            Copy-Item $notices (Join-Path $noticeDir "$($framework.name)-THIRD-PARTY-NOTICES.txt")
        }
    }
} finally {
    Pop-Location
}
