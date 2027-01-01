param(
    [Parameter(Mandatory)][string]$ReleaseDirectory,
    [Parameter(Mandatory)][string]$Output,
    [string]$Publisher = 'CN=DualPlay Local',
    [string]$MakeAppx = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\MakeAppx.exe'
)
$ErrorActionPreference = 'Stop'
if (!(Test-Path -LiteralPath (Join-Path $ReleaseDirectory 'DualPlay.exe'))) {
    throw 'The supplied directory must be a self-contained Release build.'
}
$temp = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path.TrimEnd([char]92)
$stageName = 'DualPlay-msix-' + [Guid]::NewGuid().ToString('N')
$Stage = Join-Path $temp $stageName
[IO.Directory]::CreateDirectory($Stage) | Out-Null
try {
    Get-ChildItem -LiteralPath $ReleaseDirectory | Copy-Item -Destination $Stage -Recurse
    [xml]$Manifest = Get-Content -Raw -Encoding utf8 -LiteralPath (Join-Path $PSScriptRoot 'AppxManifest.template.xml')
    $Manifest.Package.Identity.Publisher = $Publisher
    $Manifest.Save((Join-Path $Stage 'AppxManifest.xml'))
    $Assets = [IO.Directory]::CreateDirectory((Join-Path $Stage 'PackageAssets')).FullName
    Add-Type -AssemblyName System.Drawing
    $Icon = [Drawing.Icon]::new((Join-Path $PSScriptRoot '../assets/DualPlay.ico'), 256, 256)
    try {
        $Bitmap = $Icon.ToBitmap()
        try {
            foreach ($Asset in @{ StoreLogo = 50; Square150 = 150; Square44 = 44 }.GetEnumerator()) {
                $Resized = [Drawing.Bitmap]::new($Bitmap, $Asset.Value, $Asset.Value)
                try { $Resized.Save((Join-Path $Assets ($Asset.Key + '.png')), [Drawing.Imaging.ImageFormat]::Png) }
                finally { $Resized.Dispose() }
            }
        } finally { $Bitmap.Dispose() }
    } finally { $Icon.Dispose() }
    & $MakeAppx pack /d $Stage /p $Output /o
    if ($LASTEXITCODE -ne 0) { throw 'MakeAppx could not build the package.' }
} finally {
    $directory = Get-Item -LiteralPath $Stage -Force -ErrorAction SilentlyContinue
    if ($directory -and $directory.FullName -eq $Stage -and $directory.Parent.FullName -eq $temp -and
        -not ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $directory.FullName -Recurse -Force
    }
}
Write-Output 'MSIX assembled. Sign with a trusted code-signing certificate whose Subject matches -Publisher before installation.'
