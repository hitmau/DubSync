$ErrorActionPreference = 'Stop'

$installerDir = $PSScriptRoot
$repoRoot = (Resolve-Path (Join-Path $installerDir '..\..')).Path
$python = Join-Path $env:LOCALAPPDATA 'Programs\Python\Python310\python.exe'
$payload = Join-Path $repoRoot '.data\game_scanner\installer_payload.zip'
$source = Join-Path $installerDir 'teardown_ptbr_installer.py'
$dist = Join-Path $installerDir 'dist'
$work = Join-Path $repoRoot '.data\game_scanner\installer_build\work'
$spec = Join-Path $repoRoot '.data\game_scanner\installer_build\spec'

if (-not (Test-Path -LiteralPath $python)) {
    throw "Python 3.10 não encontrado em $python"
}
if (-not (Test-Path -LiteralPath $payload)) {
    throw "Pacote de tradução não encontrado em $payload"
}

New-Item -ItemType Directory -Force -Path $dist, $work, $spec | Out-Null
& $python -m PyInstaller `
    --noconfirm `
    --clean `
    --onefile `
    --windowed `
    --uac-admin `
    --name 'DubSync_Teardown_PTBR_Installer' `
    --distpath $dist `
    --workpath $work `
    --specpath $spec `
    --add-data "$payload;." `
    $source
if ($LASTEXITCODE -ne 0) {
    throw "PyInstaller terminou com código $LASTEXITCODE"
}

$artifact = Join-Path $dist 'DubSync_Teardown_PTBR_Installer.exe'
if (-not (Test-Path -LiteralPath $artifact)) {
    throw "O executável final não foi criado: $artifact"
}
Get-Item -LiteralPath $artifact | Select-Object FullName, Length, LastWriteTime
