param(
    [string]$GamePath = 'C:\Program Files (x86)\Steam\steamapps\common\Grand Theft Auto V Enhanced',
    [string]$DatabasePath = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\.data\dubsync.sqlite3'))
)

$ErrorActionPreference = 'Stop'
$dubsyncRoot = Split-Path -Parent $PSScriptRoot
$repoRoot = Split-Path -Parent $dubsyncRoot
$python = Join-Path $dubsyncRoot '.venv\Scripts\python.exe'
$inventory = Join-Path $PSScriptRoot 'inventory_gtav_audio.py'
$importer = Join-Path $PSScriptRoot 'import_gtav_audio_probe.py'
$relImporter = Join-Path $PSScriptRoot 'import_gtav_rel_records.py'
$reader = Join-Path $repoRoot 'work\gta-v-subtitles\inspect.ps1'

foreach ($required in @($python, $inventory, $importer, $relImporter, $reader, $GamePath, $DatabasePath)) {
    if (-not (Test-Path -LiteralPath $required)) {
        throw "Caminho necessário não encontrado: $required"
    }
}

$stageName = 'dubsync-gtav-audio-stage-' + [Guid]::NewGuid().ToString('N')
$stage = Join-Path ([IO.Path]::GetTempPath()) $stageName
New-Item -ItemType Directory -Path $stage | Out-Null
$success = $false

try {
    & $python $inventory scan --root $GamePath --database $DatabasePath
    if ($LASTEXITCODE -ne 0) { throw 'A varredura dos arquivos físicos falhou.' }

    $summaryOutput = & $python $inventory summary --database $DatabasePath
    if ($LASTEXITCODE -ne 0) { throw 'Não foi possível localizar a execução recém-criada.' }
    $summary = ($summaryOutput -join [Environment]::NewLine) | ConvertFrom-Json

    & $reader -GamePath $GamePath -OutputPath $stage -All -AudioOnly
    if ($LASTEXITCODE -ne 0) { throw "O leitor recursivo falhou. Metadados temporários preservados em: $stage" }

    & $python $importer $stage --database $DatabasePath --scan-id $summary.scan_id
    if ($LASTEXITCODE -ne 0) { throw "A gravação no SQLite falhou. Metadados temporários preservados em: $stage" }
    & $python $relImporter (Join-Path $stage 'audio-rel-records.csv') --database $DatabasePath --scan-id $summary.scan_id `
        --metadata (Join-Path $stage 'audio-metadata.csv') --errors (Join-Path $stage 'errors.txt')
    if ($LASTEXITCODE -ne 0) { throw "A importação dos registros REL falhou. Metadados preservados em: $stage" }
    $success = $true
}
finally {
    if ($success -and (Test-Path -LiteralPath $stage)) {
        $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
        $resolvedStage = [IO.Path]::GetFullPath($stage)
        if (-not $resolvedStage.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -or
            -not (Split-Path -Leaf $resolvedStage).StartsWith('dubsync-gtav-audio-stage-', [StringComparison]::OrdinalIgnoreCase)) {
            throw "Recusa de limpeza: a pasta não corresponde ao staging temporário criado: $resolvedStage"
        }
        Remove-Item -LiteralPath $resolvedStage -Recurse -Force
    }
}
