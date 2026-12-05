$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\..\scripts\Install-Vergil.ps1')

$file = [System.IO.Path]::GetTempFileName()
$link = "$file.alias"
$linkCreated = $false
try {
    [VergilInstallNative]::AssertSafeFilesystemObject($file, $false)
    $null = New-Item -ItemType HardLink -Path $link -Target $file
    $linkCreated = $true
    try {
        [VergilInstallNative]::AssertSafeFilesystemObject($file, $false)
        throw 'Installer accepted a multiply linked dependency.'
    } catch {
        if ($_.Exception.Message -notmatch 'hard-linked file rejected') { throw }
    }
} finally {
    if ($linkCreated) { Remove-Item -LiteralPath $link }
    Remove-Item -LiteralPath $file
}
