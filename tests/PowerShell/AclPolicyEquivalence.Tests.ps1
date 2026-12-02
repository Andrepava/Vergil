# Version-controlled PowerShell regression test suite for R-011A-04 (ACL policy equivalence).
# Dot-sources scripts/Install-Vergil.ps1 (no installation performed) and verifies:
#   1. Every row of tests/Fixtures/acl_policy_matrix.tsv via raw Win32 SDDL descriptor evaluation.
#   2. Real Windows filesystem handle-bound inspection via Test-VergilStrictAclAndOwnership
#      on live Windows-managed ancestors (C:\, C:\Program Files, C:\ProgramData) and an isolated
#      user-owned temporary directory (must be rejected as untrusted owner under ApplicationOwned).

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$installScript = Join-Path (Join-Path $repoRoot 'scripts') 'Install-Vergil.ps1'
$matrixPath = Join-Path (Join-Path (Join-Path $repoRoot 'tests') 'Fixtures') 'acl_policy_matrix.tsv'

if (-not (Test-Path -LiteralPath $installScript)) {
    throw "Install script not found: $installScript"
}
if (-not (Test-Path -LiteralPath $matrixPath)) {
    throw "Shared ACL policy matrix not found: $matrixPath"
}

# Dot-source Install-Vergil.ps1 (main execution block is skipped when dot-sourced).
. $installScript

$passed = 0
$failed = 0
$failures = New-Object System.Collections.Generic.List[string]

$lines = [System.IO.File]::ReadAllLines($matrixPath)
$matrixCount = 0

foreach ($rawLine in $lines) {
    $line = $rawLine.Trim()
    if ([string]::IsNullOrWhiteSpace($line) -or $line.StartsWith('#')) {
        continue
    }

    $parts = $line.Split("`t")
    if ($parts.Length -lt 5) {
        throw "Malformed matrix row (expected 5 tab-separated columns): $line"
    }

    $id = $parts[0]
    $scope = $parts[1]
    $expected = $parts[2]
    $sddl = $parts[3]
    $desc = $parts[4]
    $matrixCount++

    $errorMsg = [VergilInstallNative]::EvaluateSddlSecurityDescriptor($sddl, $scope, $id)
    if ($null -ne $errorMsg -and $errorMsg -like '*ConvertStringSecurityDescriptorToSecurityDescriptorW failed*') {
        $failed++
        $failures.Add("SDDL PARSE FAIL [$id]: $errorMsg")
        continue
    }
    $actualAllow = ($null -eq $errorMsg)
    $expectedAllow = ($expected -eq 'ALLOW')

    if ($actualAllow -eq $expectedAllow) {
        $passed++
    } else {
        $failed++
        $failures.Add("MATRIX FAIL [$id] scope=$scope expected=$expected actualAllow=$actualAllow desc='$desc' error='$errorMsg'")
    }
}

if ($matrixCount -lt 35) {
    throw "Expected at least 35 shared ACL policy matrix rows, found $matrixCount."
}

# Live read-only Win32 filesystem handle checks (zero mutations to host directories):
$liveChecks = @(
    @{ Name = 'live-system-drive-root'; Path = 'C:\'; IsDir = $true; Scope = 'WindowsDriveRoot'; ExpectAllow = $true },
    @{ Name = 'live-program-files'; Path = [VergilInstallNative]::GetKnownFolderPath([VergilInstallNative]::FolderIdProgramFiles); IsDir = $true; Scope = 'WindowsProgramFilesRoot'; ExpectAllow = $true },
    @{ Name = 'live-program-data'; Path = [VergilInstallNative]::GetKnownFolderPath([VergilInstallNative]::FolderIdProgramData); IsDir = $true; Scope = 'WindowsProgramDataRoot'; ExpectAllow = $true },
    @{ Name = 'live-program-files-as-app-owned-reject'; Path = [VergilInstallNative]::GetKnownFolderPath([VergilInstallNative]::FolderIdProgramFiles); IsDir = $true; Scope = 'ApplicationOwned'; ExpectAllow = $false }
)

foreach ($check in $liveChecks) {
    $threw = $false
    $errText = ''
    try {
        Test-VergilStrictAclAndOwnership -Path $check.Path -IsDirectory $check.IsDir -Scope $check.Scope
    } catch {
        $threw = $true
        $errText = $_.Exception.Message
    }

    $actualAllow = (-not $threw)
    if ($actualAllow -eq $check.ExpectAllow) {
        $passed++
    } else {
        $failed++
        $failures.Add("LIVE FAIL [$($check.Name)] path='$($check.Path)' scope=$($check.Scope) expectedAllow=$($check.ExpectAllow) actualAllow=$actualAllow error='$errText'")
    }
}

# Isolated temporary directory owned by current non-elevated user must be rejected under ApplicationOwned.
$isAdmin = Test-VergilIsAdministrator
if (-not $isAdmin) {
    $tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("vergil-acl-ps-test-" + [Guid]::NewGuid().ToString('N'))
    [void][System.IO.Directory]::CreateDirectory($tempDir)
    try {
        $threw = $false
        try {
            Test-VergilStrictAclAndOwnership -Path $tempDir -IsDirectory $true -Scope 'ApplicationOwned'
        } catch {
            $threw = $true
        }
        if ($threw) {
            $passed++
        } else {
            $failed++
            $failures.Add("LIVE FAIL [temp-user-owned-dir] expected rejection for standard-user-owned directory '$tempDir'.")
        }
    } finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "PowerShell ACL Policy Equivalence Suite ($($PSVersionTable.PSVersion)): Passed=$passed, Failed=$failed (MatrixRows=$matrixCount)"
if ($failed -gt 0) {
    foreach ($f in $failures) {
        Write-Error $f
    }
    exit 1
}
exit 0
