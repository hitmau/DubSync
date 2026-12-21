param(
    [string]$DotnetPath
)

# Publica o gerenciador de dublagens (DubSync Plugins) como um unico .exe, que
# funciona em computadores sem .NET e sem o DubSync. O DubSync oferece esse
# arquivo no botao "Baixar gerenciador de plugins".
$ErrorActionPreference = 'Stop'
$projectPath = Join-Path $PSScriptRoot 'DubSync.PluginManager\DubSync.PluginManager.csproj'
$outputPath = Join-Path $PSScriptRoot 'artifacts\plugin-manager'

if (-not $DotnetPath) {
    $candidates = @((Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'), (Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'))
    $DotnetPath = $candidates | Where-Object {
        (Test-Path -LiteralPath $_ -PathType Leaf) -and ((& $_ --list-sdks 2>$null) -match '^10\.')
    } | Select-Object -First 1
    if (-not $DotnetPath) { throw 'Instale o SDK .NET 10 ou informe o executavel com -DotnetPath.' }
}

& $DotnetPath publish $projectPath --configuration Release --runtime win-x64 --self-contained true --output $outputPath `
    '-p:PublishSingleFile=true' '-p:IncludeNativeLibrariesForSelfExtract=true' '-p:EnableCompressionInSingleFile=true' `
    '-p:DebugType=None' '-p:DebugSymbols=false'
if ($LASTEXITCODE -ne 0) { throw "dotnet publish terminou com codigo $LASTEXITCODE." }

$published = Get-Item -LiteralPath (Join-Path $outputPath 'DubSync.Plugins.exe')
Write-Output "Gerenciador publicado: $($published.FullName) ($([math]::Round($published.Length / 1MB)) MB)"
