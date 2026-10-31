$ErrorActionPreference = 'Stop'

$repositoryRoot = $PSScriptRoot
$projectPath = Join-Path $repositoryRoot 'src\LauncherLess.Desktop\LauncherLess.Desktop.csproj'
$installerScript = Join-Path $repositoryRoot 'packaging\LauncherLess.iss'
$publishDirectory = Join-Path $repositoryRoot 'artifacts\publish\win-x64'
$dotnetLocal = Join-Path $repositoryRoot '.tools\dotnet\dotnet.exe'

[xml]$project = Get-Content -LiteralPath $projectPath -Raw
$version = $project.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) {
    throw 'No se encontró la versión en el proyecto de escritorio.'
}
$installerVersion = $project.Project.PropertyGroup.InstallerVersion
if ([string]::IsNullOrWhiteSpace($installerVersion)) {
    $installerVersion = $version
}

$dotnet = if (Test-Path -LiteralPath $dotnetLocal) {
    $dotnetLocal
} else {
    (Get-Command dotnet -ErrorAction Stop).Source
}

$innoCandidates = @(
    (Join-Path ${env:LOCALAPPDATA} 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles} 'Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')
)
$iscc = $innoCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $iscc) {
    $iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
}
if (-not $iscc) {
    throw 'Falta Inno Setup 6. Instálalo con: winget install --id JRSoftware.InnoSetup -e --scope user'
}

New-Item -ItemType Directory -Path $publishDirectory -Force | Out-Null
& $dotnet publish $projectPath --configuration Release --runtime win-x64 --self-contained true --output $publishDirectory -p:DebugSymbols=false -p:DebugType=None
if ($LASTEXITCODE -ne 0) {
    throw "La publicación de LauncherLess terminó con el código $LASTEXITCODE."
}
Remove-Item -LiteralPath (Join-Path $publishDirectory 'LauncherLess.pdb') -Force -ErrorAction SilentlyContinue

& $iscc "/DAppVersion=$installerVersion" $installerScript
if ($LASTEXITCODE -ne 0) {
    throw "La creación del instalador terminó con el código $LASTEXITCODE."
}

$installerPath = Join-Path $repositoryRoot "artifacts\installer\LauncherLess-Setup-$installerVersion.exe"
if (-not (Test-Path -LiteralPath $installerPath)) {
    throw "No se encontró el instalador esperado: $installerPath"
}

$installer = Get-Item -LiteralPath $installerPath
$hash = Get-FileHash -LiteralPath $installerPath -Algorithm SHA256
Write-Host "Instalador: $($installer.FullName)"
Write-Host "Tamaño: $([Math]::Round($installer.Length / 1MB, 2)) MB"
Write-Host "SHA-256: $($hash.Hash)"
