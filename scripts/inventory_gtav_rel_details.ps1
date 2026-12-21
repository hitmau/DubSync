param(
    [string]$GamePath = 'C:\Program Files (x86)\Steam\steamapps\common\Grand Theft Auto V Enhanced',
    [string]$DatabasePath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\.data\dubsync.sqlite3'))
)

$ErrorActionPreference = 'Stop'
$dubsyncRoot = Split-Path -Parent $PSScriptRoot
$repoRoot = Split-Path -Parent $dubsyncRoot
$python = Join-Path $dubsyncRoot '.venv\Scripts\python.exe'
$inventory = Join-Path $PSScriptRoot 'inventory_gtav_audio.py'
$importer = Join-Path $PSScriptRoot 'import_gtav_rel_records.py'
$reader = Join-Path $repoRoot 'work\gta-v-subtitles\inspect.ps1'

foreach ($required in @($python, $inventory, $importer, $reader, $GamePath, $DatabasePath)) {
    if (-not (Test-Path -LiteralPath $required)) { throw "Caminho necessário não encontrado: $required" }
}

$stageName = 'dubsync-gtav-rel-stage-' + [Guid]::NewGuid().ToString('N')
$stage = Join-Path ([IO.Path]::GetTempPath()) $stageName
New-Item -ItemType Directory -Path $stage | Out-Null

$summaryOutput = & $python $inventory summary --database $DatabasePath
if ($LASTEXITCODE -ne 0) { throw 'Não foi possível localizar a varredura de áudio existente.' }
$summary = ($summaryOutput -join [Environment]::NewLine) | ConvertFrom-Json
if (-not $summary.scan_id) { throw 'O inventário não contém uma execução para importar os metadados REL.' }

& $reader -GamePath $GamePath -OutputPath $stage -All -AudioOnly -RelOnly
if ($LASTEXITCODE -ne 0) { throw "O leitor REL falhou. Os resultados parciais estão preservados em: $stage" }

& $python $importer (Join-Path $stage 'audio-rel-records.csv') --database $DatabasePath --scan-id $summary.scan_id `
    --metadata (Join-Path $stage 'audio-metadata.csv') --errors (Join-Path $stage 'errors.txt')
if ($LASTEXITCODE -ne 0) { throw "A gravação dos registros REL falhou. Os CSVs estão preservados em: $stage" }
Write-Host "Arquivos CSV preservados para auditoria em: $stage"
