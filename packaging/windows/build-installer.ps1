[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]*$')]
    [string]$OutputDirectoryName = 'installer',
    [switch]$Portable
)

$ErrorActionPreference = 'Stop'

$repositoryRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$projectPath = Join-Path $repositoryRoot 'src\LaunchLess.Desktop.Wpf\LaunchLess.Desktop.Wpf.csproj'
$pluginHostProjectPath = Join-Path $repositoryRoot 'src\LaunchLess.PluginHost\LaunchLess.PluginHost.csproj'
$installerScript = Join-Path $repositoryRoot 'packaging\LaunchLess.iss'
$dotnetLocal = Join-Path $repositoryRoot '.tools\dotnet\dotnet.exe'
$artifactsRoot = [IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts'))
$stagingBase = [IO.Path]::GetFullPath((Join-Path $artifactsRoot 'staging'))
$runId = [Guid]::NewGuid().ToString('N')
$stagingRoot = [IO.Path]::GetFullPath((Join-Path $stagingBase "launchless-$runId"))
$publishDirectory = Join-Path $stagingRoot 'publish'
$stagedInstallerDirectory = Join-Path $stagingRoot 'installer'
$finalInstallerDirectory = Join-Path $artifactsRoot $OutputDirectoryName

function Assert-PlainDirectory([string]$PathToCheck) {
    $directory = Get-Item -LiteralPath $PathToCheck -Force -ErrorAction Stop
    if (-not $directory.PSIsContainer -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Se esperaba una carpeta normal, no un enlace: $PathToCheck"
    }
}

function Assert-PlainFileOrMissing([string]$PathToCheck) {
    if (-not (Test-Path -LiteralPath $PathToCheck)) { return }
    $file = Get-Item -LiteralPath $PathToCheck -Force -ErrorAction Stop
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Se esperaba un archivo normal, no un enlace o carpeta: $PathToCheck"
    }
}

function Assert-PublishPayload([string]$PublishPath) {
    $requiredFiles = @(
        'LaunchLess.exe',
        'LaunchLess.PluginHost.exe',
        'SDL3.dll',
        'SDL3-LICENSE.txt',
        'HtmlAgilityPack-LICENSE.txt',
        'engines/gogdl.exe',
        'engines/nile.exe',
        'engines/NILE-GPL-3.0.txt',
        'engines/sources/nile-1.2.0-source.zip',
        'engines/sources/nile-1.2.0-launchless-source.zip',
        'engines/legendary.exe',
        'engines/GOGDL-GPL-3.0.txt',
        'engines/LEGENDARY-GPL-3.0.txt',
        'engines/THIRD_PARTY.md'
    )
    foreach ($relativePath in $requiredFiles) {
        $candidate = Join-Path $PublishPath ($relativePath.Replace('/', [IO.Path]::DirectorySeparatorChar))
        if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            throw "Falta un archivo requerido en el payload publicado: $relativePath"
        }
        Assert-PlainFileOrMissing $candidate
        if ((Get-Item -LiteralPath $candidate).Length -le 0) {
            throw "El archivo requerido está vacío: $relativePath"
        }
    }

    $sourceDirectory = Join-Path $PublishPath 'engines/sources'
    $sourceArchives = @(Get-ChildItem -LiteralPath $sourceDirectory -Filter '*.zip' -File -ErrorAction SilentlyContinue)
    if ($sourceArchives.Count -lt 3) {
        throw "Se esperaban los archivos de fuentes de gogdl, Legendary y Nile en: $sourceDirectory"
    }
    foreach ($archive in $sourceArchives) {
        Assert-PlainFileOrMissing $archive.FullName
        if ($archive.Length -le 0) { throw "El archivo de fuentes está vacío: $($archive.Name)" }
    }

    $entries = @(Get-ChildItem -LiteralPath $PublishPath -Force -Recurse)
    $linkedEntry = $entries | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 } | Select-Object -First 1
    if ($linkedEntry) { throw "El payload no puede incluir enlaces: $($linkedEntry.FullName)" }

    $forbiddenPattern = '(?i)(^|[\\/])(logs?|secrets?)([\\/]|$)|\.(pdb|db|db-shm|db-wal|log|user|suo)$|(^|[\\/])(pending-session|refresh-token|access-token)(\.[^\\/]*)?$'
    $forbidden = $entries | Where-Object { -not $_.PSIsContainer -and $_.FullName -match $forbiddenPattern } | Select-Object -First 1
    if ($forbidden) { throw "El payload contiene un archivo excluido: $($forbidden.FullName)" }
}

[xml]$buildProperties = Get-Content -LiteralPath (Join-Path $repositoryRoot 'Directory.Build.props') -Raw
$version = [string]$buildProperties.Project.PropertyGroup.LaunchLessVersion
if ($version -notmatch '^(?<numeric>\d+\.\d+\.\d+)(?<revision>\.\d+)?(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$') {
    throw "La versión '$version' debe usar major.minor.patch o major.minor.patch.revision, con sufijo opcional."
}
$revision = if ($Matches.revision) { $Matches.revision } else { '.0' }
$numericVersion = "$($Matches.numeric)$revision"

$dotnet = if (Test-Path -LiteralPath $dotnetLocal) {
    $dotnetLocal
} else {
    $sdkHosts = @(Get-Command dotnet -All -ErrorAction SilentlyContinue | ForEach-Object { $_.Source })
    $sdkHosts += Join-Path ([Environment]::GetFolderPath('UserProfile')) '.dotnet\dotnet.exe'
    $sdkHosts | Select-Object -Unique | Where-Object {
        (Test-Path -LiteralPath $_ -PathType Leaf) -and ((& $_ --list-sdks) -match '^10\.')
    } | Select-Object -First 1
}
if (-not $dotnet) { throw 'No se encontró el SDK de .NET 10.' }

if (-not $Portable) {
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
}

$resolvedStageBase = [IO.Path]::GetFullPath($stagingBase).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
$resolvedStageRoot = [IO.Path]::GetFullPath($stagingRoot).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
if (-not $resolvedStageRoot.StartsWith($resolvedStageBase + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw "La ruta temporal queda fuera del staging autorizado: $resolvedStageRoot"
}

try {
    New-Item -ItemType Directory -Path $artifactsRoot -Force | Out-Null
    Assert-PlainDirectory $artifactsRoot
    New-Item -ItemType Directory -Path $stagingBase -Force | Out-Null
    Assert-PlainDirectory $stagingBase
    if (Test-Path -LiteralPath $stagingRoot) { throw "La ruta temporal ya existe y no se reutilizará: $stagingRoot" }
    New-Item -ItemType Directory -Path $stagingRoot | Out-Null
    Assert-PlainDirectory $stagingRoot
    New-Item -ItemType Directory -Path $publishDirectory | Out-Null
    Assert-PlainDirectory $publishDirectory
    New-Item -ItemType Directory -Path $stagedInstallerDirectory | Out-Null
    Assert-PlainDirectory $stagedInstallerDirectory
    if (Test-Path -LiteralPath $finalInstallerDirectory) {
        Assert-PlainDirectory $finalInstallerDirectory
    } else {
        New-Item -ItemType Directory -Path $finalInstallerDirectory | Out-Null
        Assert-PlainDirectory $finalInstallerDirectory
    }

    & $dotnet publish $projectPath --configuration Release --runtime win-x64 --self-contained true --output $publishDirectory `
        -p:DebugSymbols=false -p:DebugType=None "-p:Version=$version"
    if ($LASTEXITCODE -ne 0) {
        throw "La publicación de LaunchLess terminó con el código $LASTEXITCODE."
    }
    $pluginHostStage = Join-Path $stagingRoot 'plugin-host'
    New-Item -ItemType Directory -Path $pluginHostStage | Out-Null
    & $dotnet publish $pluginHostProjectPath --configuration Release --runtime win-x64 --self-contained true --output $pluginHostStage `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugSymbols=false -p:DebugType=None "-p:Version=$version"
    if ($LASTEXITCODE -ne 0) {
        throw "La publicación de LaunchLess.PluginHost terminó con el código $LASTEXITCODE."
    }
    Copy-Item -LiteralPath (Join-Path $pluginHostStage 'LaunchLess.PluginHost.exe') -Destination (Join-Path $publishDirectory 'LaunchLess.PluginHost.exe') -Force
    Get-ChildItem -LiteralPath $publishDirectory -Filter '*.pdb' -Recurse -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    if ($Portable) {
        Set-Content -LiteralPath (Join-Path $publishDirectory 'portable.marker') -Value 'LaunchLess Portable' -Encoding ASCII
    }
    Assert-PublishPayload $publishDirectory

    $packageBaseName = if ($Portable) { "LaunchLess-Portable-$version" } else { "LaunchLess-Setup-$version" }
    if ($Portable) {
        $stagedInstaller = Join-Path $stagedInstallerDirectory "$packageBaseName.zip"
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::CreateFromDirectory($publishDirectory, $stagedInstaller, [IO.Compression.CompressionLevel]::Optimal, $false)
    } else {
        $stagedInstaller = Join-Path $stagedInstallerDirectory "$packageBaseName.exe"
        & $iscc "/DAppVersion=$version" "/DAppVersionNumeric=$numericVersion" "/DPublishDir=$publishDirectory" "/DInstallerDir=$stagedInstallerDirectory" $installerScript
        if ($LASTEXITCODE -ne 0) {
            throw "La creación del instalador terminó con el código $LASTEXITCODE."
        }
    }

    if (-not (Test-Path -LiteralPath $stagedInstaller -PathType Leaf)) {
        throw "No se encontró el paquete esperado en el staging: $stagedInstaller"
    }
    $installerPath = Join-Path $finalInstallerDirectory ([IO.Path]::GetFileName($stagedInstaller))
    Assert-PlainFileOrMissing $installerPath
    Copy-Item -LiteralPath $stagedInstaller -Destination $installerPath -Force
    Assert-PlainFileOrMissing $installerPath

    $payloadFiles = @(Get-ChildItem -LiteralPath $publishDirectory -File -Recurse | Sort-Object FullName | ForEach-Object {
        [pscustomobject]@{
            Path = $_.FullName.Substring(([IO.Path]::GetFullPath($publishDirectory).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar).Length).Replace('\', '/')
            Bytes = $_.Length
            SHA256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
        }
    })
    $installer = Get-Item -LiteralPath $installerPath
    $installerHash = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash
    $manifest = [ordered]@{
        Version = $version
        CreatedAtUtc = [DateTime]::UtcNow.ToString('O')
    }
    $manifestKey = if ($Portable) { 'Portable' } else { 'Installer' }
    $manifest[$manifestKey] = [pscustomobject]@{ Path = $installer.Name; Bytes = $installer.Length; SHA256 = $installerHash }
    $manifest['PublishedFiles'] = $payloadFiles
    $manifestPath = Join-Path $finalInstallerDirectory "$packageBaseName.manifest.json"
    Assert-PlainFileOrMissing $manifestPath
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding UTF8

    Write-Host "Paquete: $($installer.FullName)"
    Write-Host "Tamaño: $([Math]::Round($installer.Length / 1MB, 2)) MB"
    Write-Host "SHA-256: $installerHash"
    Write-Host "Manifiesto: $manifestPath"
}
finally {
    if (Test-Path -LiteralPath $stagingRoot -PathType Container) {
        $cleanupPath = [IO.Path]::GetFullPath($stagingRoot).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
        if ($cleanupPath.StartsWith($resolvedStageBase + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            Assert-PlainDirectory $resolvedStageBase
            Assert-PlainDirectory $cleanupPath
            Remove-Item -LiteralPath $cleanupPath -Recurse -Force
        } else {
            throw "No se limpiará la ruta temporal porque sale del staging autorizado: $cleanupPath"
        }
    }
}
