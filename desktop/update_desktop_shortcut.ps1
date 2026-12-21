param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$TargetPath,

    [string]$ShortcutName = 'DubSync.Desktop.exe - Atalho.lnk'
)

$ErrorActionPreference = 'Stop'

$resolvedTarget = (Resolve-Path -LiteralPath $TargetPath).Path
if (-not (Test-Path -LiteralPath $resolvedTarget -PathType Leaf)) {
    throw "Executável não encontrado: $resolvedTarget"
}
if ([IO.Path]::GetExtension($ShortcutName) -ne '.lnk') {
    throw "O nome do atalho deve terminar em .lnk: $ShortcutName"
}

$desktopPath = [Environment]::GetFolderPath([Environment+SpecialFolder]::Desktop)
$shortcutPath = Join-Path $desktopPath $ShortcutName
$temporaryShortcutPath = Join-Path $desktopPath ($ShortcutName -replace '\.lnk$', '.new.lnk')

$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($temporaryShortcutPath)
$shortcut.TargetPath = $resolvedTarget
$shortcut.WorkingDirectory = Split-Path -Parent $resolvedTarget
$shortcut.IconLocation = "$resolvedTarget,0"
$shortcut.Description = 'DubSync Desktop — versão publicada mais recente'
$shortcut.WindowStyle = 1
$shortcut.Save()

if (-not (Test-Path -LiteralPath $temporaryShortcutPath -PathType Leaf)) {
    throw "O Windows não criou o atalho temporário: $temporaryShortcutPath"
}

if (Test-Path -LiteralPath $shortcutPath) {
    Remove-Item -LiteralPath $shortcutPath -Force
}
Move-Item -LiteralPath $temporaryShortcutPath -Destination $shortcutPath -Force

$check = $shell.CreateShortcut($shortcutPath)
if ($check.TargetPath -ne $resolvedTarget) {
    throw "O atalho foi criado, mas aponta para um destino inesperado: $($check.TargetPath)"
}

Write-Output "Atalho atualizado: $shortcutPath"
Write-Output "Executável: $($check.TargetPath)"
Write-Output "Ícone: $($check.IconLocation)"
