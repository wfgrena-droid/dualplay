$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$english = Get-Content -Raw (Join-Path $root 'Localization/en.json') | ConvertFrom-Json -AsHashtable
$russian = Get-Content -Raw (Join-Path $root 'Localization/ru.json') | ConvertFrom-Json -AsHashtable
if (Compare-Object @($english.Keys | Sort-Object) @($russian.Keys | Sort-Object)) {
    throw 'English and Russian XAML resource keys differ.'
}
$xaml = Get-Content -Raw (Join-Path $root 'MainWindow.xaml')
foreach ($match in [regex]::Matches($xaml, '\{local:Loc (?<key>[A-Za-z0-9]+)\}')) {
    $key = $match.Groups['key'].Value
    if ([string]::IsNullOrWhiteSpace($english[$key]) -or [string]::IsNullOrWhiteSpace($russian[$key])) {
        throw "Missing or empty localization: $key"
    }
}
Write-Output 'English and Russian XAML labels match and all references resolve.'
