param(
    [string]$DotnetPath
)

$ErrorActionPreference = 'Stop'
$desktopRoot = $PSScriptRoot
$repoRoot = Split-Path -Parent $desktopRoot
$projectPath = Join-Path $desktopRoot 'DubSync.Desktop\DubSync.Desktop.csproj'
$artifactRoot = Join-Path $desktopRoot 'artifacts'
$outputPath = Join-Path $artifactRoot 'release'
$existingReleaseExe = Join-Path $outputPath 'DubSync.Desktop.exe'
$shortcutScript = Join-Path $desktopRoot 'update_desktop_shortcut.ps1'

function Test-DotnetSdk([string]$Candidate) {
    if (-not $Candidate -or -not (Test-Path -LiteralPath $Candidate -PathType Leaf)) { return $false }
    $sdks = & $Candidate --list-sdks 2>$null
    return [bool]($sdks | Where-Object { $_ -match '^10\.' })
}

if ([string]::IsNullOrWhiteSpace($DotnetPath)) {
    # O dotnet do PATH pode ter apenas runtimes (sem SDK). Nesse caso, usa o
    # SDK instalado por usuario em %USERPROFILE%\.dotnet, se existir.
    $candidates = @()
    $dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($dotnetCommand) { $candidates += $dotnetCommand.Source }
    $candidates += (Join-Path $env:USERPROFILE '.dotnet\dotnet.exe')
    $candidates += (Join-Path $env:ProgramFiles 'dotnet\dotnet.exe')
    $DotnetPath = $candidates | Where-Object { Test-DotnetSdk $_ } | Select-Object -First 1
    if (-not $DotnetPath) {
        throw 'Instale o SDK .NET 10 ou informe o executável com -DotnetPath.'
    }
    Write-Output "Usando SDK .NET: $DotnetPath"
}
if (-not (Test-Path -LiteralPath $DotnetPath -PathType Leaf)) {
    throw "dotnet.exe não encontrado: $DotnetPath"
}

$releaseProcessIsRunning = Get-Process -Name 'DubSync.Desktop' -ErrorAction SilentlyContinue | Where-Object {
    try { $_.Path -and [IO.Path]::GetFullPath($_.Path) -eq [IO.Path]::GetFullPath($existingReleaseExe) }
    catch { $false }
} | Select-Object -First 1
if ($releaseProcessIsRunning) {
    $versionFolder = 'release-' + (Get-Date -Format 'yyyyMMdd-HHmmss')
    $outputPath = Join-Path $artifactRoot $versionFolder
    if (Test-Path -LiteralPath $outputPath) {
        $outputPath = Join-Path $artifactRoot ($versionFolder + '-' + [guid]::NewGuid().ToString('N').Substring(0, 6))
    }
    Write-Output "A versão anterior continua aberta; publicando ao lado em '$outputPath'."
}

Push-Location $repoRoot
try {
    & $DotnetPath publish $projectPath `
        --configuration Release `
        --runtime win-x64 `
        --self-contained true `
        --output $outputPath `
        '-p:PublishSingleFile=true' `
        '-p:IncludeAllContentForSelfExtract=true' `
        '-p:IncludeNativeLibrariesForSelfExtract=true' `
        '-p:EnableCompressionInSingleFile=true' `
        '-p:DebugType=None' `
        '-p:DebugSymbols=false'

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish terminou com código $LASTEXITCODE. O atalho não foi alterado."
    }
} finally {
    Pop-Location
}

$publishedExe = Join-Path $outputPath 'DubSync.Desktop.exe'
if (-not (Test-Path -LiteralPath $publishedExe -PathType Leaf)) {
    throw "A publicação terminou sem gerar o executável esperado: $publishedExe"
}

& $shortcutScript -TargetPath $publishedExe
if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) {
    throw "A atualização do atalho falhou com código $LASTEXITCODE."
}

$publishedFile = Get-Item -LiteralPath $publishedExe
Write-Output "Versão publicada: $($publishedFile.FullName)"
Write-Output "Tamanho: $($publishedFile.Length) bytes"
