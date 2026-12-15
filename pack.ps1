param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [string]$Output = 'Releases',
    [switch]$SkipRestore
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$publish = "artifacts/publish-$Version"
if (!$SkipRestore) {
    dotnet tool restore
    if ($LASTEXITCODE) { throw "Tool restore failed" }
    dotnet restore Desktop -r win-x64
    if ($LASTEXITCODE) { throw "Runtime restore failed" }
}
dotnet publish Desktop -c Release -r win-x64 --self-contained true --no-restore -p:Version=$Version -p:DebugType=None -o $publish
if ($LASTEXITCODE) { throw "Publish failed" }
dotnet vpk pack --packId AlgoTrade --packTitle AlgoTrade --packAuthors ksen0v --packVersion $Version --runtime win-x64 --packDir $publish --mainExe AlgoTrade.exe --icon Desktop/AlgoTrade.ico --noPortable --outputDir $Output
if ($LASTEXITCODE) { throw "Velopack failed" }
$assets = Get-ChildItem -LiteralPath $Output -File | Where-Object { $_.Name -match '(Setup\.exe|\.nupkg|releases\.win\.json|^RELEASES)$' }
if (!($assets.Name -like '*Setup.exe') -or !($assets.Name -like '*full.nupkg') -or !($assets.Name -contains 'releases.win.json')) {
    throw 'Missing release assets'
}
$assets | ForEach-Object { "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash,$_.Name } |
    Set-Content -Encoding ascii -LiteralPath (Join-Path $Output SHA256SUMS.txt)
