# Version-controlled PowerShell regression test suite for Task 011E (V-01, V-08, V-09, V-16, V-30).
# Compatible with both Windows PowerShell 5.1 and PowerShell 7+.
# Uses exclusively disposable temporary fixtures under %TEMP%; NEVER touches C:\Program Files\VERGIL,
# %ProgramData%\VERGIL, %LOCALAPPDATA%\VERGIL, or the user's Start Menu.

param([string]$CasePattern = '*')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$packageScript   = Join-Path (Join-Path $repoRoot 'scripts') 'package-alpha-release.ps1'
$installScript   = Join-Path (Join-Path $repoRoot 'scripts') 'Install-Vergil.ps1'
$uninstallScript = Join-Path (Join-Path $repoRoot 'scripts') 'Uninstall-Vergil.ps1'

# Dot-source all three scripts (main execution blocks are skipped when dot-sourced).
. $packageScript
. $installScript
. $uninstallScript

$script:Passed = 0
$script:Failed = 0
$script:Failures = New-Object 'System.Collections.Generic.List[string]'

function Invoke-TestCase {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][scriptblock]$Body
    )

    if ($Name -notlike $CasePattern) { return }
    try {
        & $Body
        $script:Passed++
    } catch {
        $script:Failed++
        $script:Failures.Add("FAIL [$Name]: $($_.Exception.Message)")
    }
}

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw $Message }
}

function Assert-Throws {
    param(
        [Parameter(Mandatory = $true)][scriptblock]$Action,
        [string]$MatchPattern = ''
    )
    $threw = $false
    $msg = ''
    try {
        & $Action
    } catch {
        $threw = $true
        $msg = $_.Exception.Message
    }
    if (-not $threw) {
        throw "Expected exception (pattern='$MatchPattern'), but action succeeded."
    }
    if (-not [string]::IsNullOrWhiteSpace($MatchPattern) -and ($msg -notmatch $MatchPattern)) {
        throw "Exception message '$msg' did not match expected pattern '$MatchPattern'."
    }
    return $msg
}

function New-DisposableRoot {
    $dir = Join-Path ([System.IO.Path]::GetTempPath()) ("vergil-011e-test-" + [Guid]::NewGuid().ToString('N'))
    [void][System.IO.Directory]::CreateDirectory($dir)
    return $dir
}

function Remove-DisposableRoot {
    param([string]$Root)
    if (-not [string]::IsNullOrWhiteSpace($Root) -and (Test-Path -LiteralPath $Root)) {
        $fullRoot = [IO.Path]::GetFullPath($Root)
        if ([IO.Path]::GetDirectoryName($fullRoot) -ine [IO.Path]::GetTempPath().TrimEnd('\') -or
            [IO.Path]::GetFileName($fullRoot) -notmatch '^vergil-011e-test-[a-f0-9]{32}$') { throw 'Unexpected fixture cleanup path.' }
        $pending = New-Object Collections.Stack
        $pending.Push($fullRoot)
        while ($pending.Count) {
            foreach ($child in [IO.Directory]::EnumerateDirectories($pending.Pop())) {
                if ([IO.File]::GetAttributes($child) -band [IO.FileAttributes]::ReparsePoint) { [IO.Directory]::Delete($child) }
                else { $pending.Push($child) }
            }
        }
        Remove-Item -LiteralPath $Root -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$script:FixtureAssemblies = @{}

function New-MockReleasePackage {
    param(
        [Parameter(Mandatory = $true)][string]$PackageDir,
        [string]$Version = '0.1.0-alpha',
        [string]$MarkerContent = 'v1',
        [string]$CommitSha = '0123456789abcdef0123456789abcdef01234567',
        [switch]$OmitProvenance
    )

    [void][System.IO.Directory]::CreateDirectory((Join-Path $PackageDir 'Desktop\wwwroot'))
    [void][System.IO.Directory]::CreateDirectory((Join-Path $PackageDir 'Desktop\Assets'))
    [void][System.IO.Directory]::CreateDirectory((Join-Path $PackageDir 'Elevated'))

    Set-Content -LiteralPath (Join-Path $PackageDir 'Desktop\Vergil.Desktop.exe') -Value "DESKTOP-$MarkerContent" -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $PackageDir 'Desktop\Vergil.Core.dll') -Value "CORE-DLL-$MarkerContent" -Encoding UTF8
    [void][IO.Directory]::CreateDirectory((Join-Path $PackageDir 'Desktop\wwwroot\assets'))
    Set-Content (Join-Path $PackageDir 'Desktop\wwwroot\assets\app.js') $MarkerContent
    Set-Content -LiteralPath (Join-Path $PackageDir 'Desktop\wwwroot\index.html') -Value '<script type="module" src="./assets/app.js"></script>'  -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $PackageDir 'Desktop\Assets\vergil.ico') -Value "ICO-$MarkerContent" -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $PackageDir 'Elevated\Vergil.Launcher.exe') -Value "LAUNCHER-$MarkerContent" -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $PackageDir 'Elevated\Vergil.Elevated.exe') -Value "ELEVATED-$MarkerContent" -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $PackageDir 'Elevated\Vergil.Elevated.runtimeconfig.json') -Value '{"runtimeOptions":{}}' -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $PackageDir 'Install-Vergil.ps1') -Value "# install $MarkerContent" -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $PackageDir 'Uninstall-Vergil.ps1') -Value "# uninstall $MarkerContent" -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $PackageDir 'THIRD_PARTY_NOTICES.md') -Value "# notices $MarkerContent" -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $PackageDir 'RELEASE_NOTES.md') -Value "# notes $MarkerContent" -Encoding UTF8

    if (!$script:FixtureAssemblies.ContainsKey("$Version+$CommitSha")) {
        $tempDll = Join-Path $PackageDir 'version-fixture.dll'
        $typeName = 'Payload' + [guid]::NewGuid().ToString('N')
        $source = "[assembly:System.Reflection.AssemblyInformationalVersionAttribute(""$Version+$CommitSha"")] public class $typeName {}"
        $sourcePath = Join-Path $PackageDir 'version-fixture.cs'
        Set-Content -LiteralPath $sourcePath -Value $source -Encoding ASCII
        & (Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe') /nologo /target:library "/out:$tempDll" $sourcePath | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Fixture assembly compilation failed.' }
        Remove-Item -LiteralPath $sourcePath
        $script:FixtureAssemblies["$Version+$CommitSha"] = [IO.File]::ReadAllBytes($tempDll)
        Remove-Item -LiteralPath $tempDll
    }
    foreach ($component in @('Desktop','Elevated')) {
        $dir = Join-Path $PackageDir $component
        $managed = @("Vergil.$component.dll",'Vergil.Core.dll')
        if ($component -eq 'Desktop') { $managed += 'Vergil.Infrastructure.dll' }
        foreach ($dll in $managed) {
            [IO.File]::WriteAllBytes((Join-Path $dir $dll), $script:FixtureAssemblies["$Version+$CommitSha"])
        }
        $assets = @('hostfxr.dll','hostpolicy.dll','coreclr.dll','clrjit.dll','System.Private.CoreLib.dll')
        if ($component -eq 'Desktop') {
            $assets += @('Microsoft.Web.WebView2.Wpf.dll','Microsoft.Web.WebView2.Core.dll','WebView2Loader.dll','PresentationFramework.dll','e_sqlite3.dll')
        }
        foreach ($asset in $assets) { Set-Content (Join-Path $dir $asset) $asset }
        $targetName = '.NETCoreApp,Version=v10.0/win-x64'
        $deps = @{runtimeTarget=@{name=$targetName}; targets=@{$targetName=@{"Vergil.$component/$Version"=@{runtime=@{"Vergil.$component.dll"=@{}}}}}}
        Set-Content (Join-Path $dir "Vergil.$component.deps.json") ($deps | ConvertTo-Json -Depth 8)
        Set-Content (Join-Path $dir "Vergil.$component.runtimeconfig.json") '{"runtimeOptions":{"tfm":"net10.0","includedFrameworks":[{"name":"Microsoft.NETCore.App"}]}}'
    }

    if (-not $OmitProvenance) {
        $prov = [ordered]@{
            schemaVersion = 1
            product       = 'VERGIL'
            version       = $Version
            gitCommit     = $CommitSha
            gitBranch     = 'main'
            gitTreeClean  = $true
            signed        = $false
        }
        $prov.builtUtc = '2026-01-01T00:00:00Z'
        $prov.targetRuntime = 'win-x64'
        $prov.frontendDependencyRestoration = 'npm ci'
        $prov.frontendLockfileSha256 = 'a' * 64
        $prov.toolchains = @{dotnetSdk='10';node='22';npm='11';msbuild='17';git='2';powershell='5.1';os='Windows'}
        $prov.dependencies = @{nugetDirect=@{test='1'};frontendProduction=@{test='1'}}
        $prov.components = @{}
        foreach ($path in @('Desktop\Vergil.Desktop.exe','Desktop\Vergil.Desktop.dll','Desktop\wwwroot\index.html',
                'Elevated\Vergil.Launcher.exe','Elevated\Vergil.Elevated.exe','Elevated\Vergil.Elevated.dll')) {
            $prov.components[$path] = (Get-FileHash (Join-Path $PackageDir $path)).Hash.ToLowerInvariant()
        }
        Set-Content -LiteralPath (Join-Path $PackageDir 'RELEASE_PROVENANCE.json') -Value ($prov | ConvertTo-Json -Depth 4) -Encoding UTF8
    }

    return (New-VergilPackageSha256Manifest -DistDir $PackageDir)
}

function New-ShortcutFile {
    param(
        [Parameter(Mandatory = $true)][string]$ShortcutPath,
        [Parameter(Mandatory = $true)][string]$TargetPath
    )
    $wsh = New-Object -ComObject WScript.Shell
    $sc = $wsh.CreateShortcut($ShortcutPath)
    $sc.TargetPath = $TargetPath
    $sc.Save()
}

# ==============================================================================
# GROUP A: V-01 (Release Provenance) & V-16 (Packaging Destination Safety)
# ==============================================================================

Invoke-TestCase 'V-01.1 Dirty and unverified Git inputs rejected; clean Git revision accepted' {
    $root = New-DisposableRoot
    try {
        # Unverified non-Git directory rejected
        $env:GIT_CEILING_DIRECTORIES = $root
        $nonGit = Join-Path $root 'not-a-repo'
        [void][System.IO.Directory]::CreateDirectory($nonGit)
        Assert-Throws { Assert-VergilCleanGitRevision -RepoRoot $nonGit } 'not a verifiable Git'

        # Clean disposable Git repository
        $gitRepo = Join-Path $root 'clean-repo'
        [void][System.IO.Directory]::CreateDirectory($gitRepo)
        & git -C $gitRepo init -q | Out-Null
        & git -C $gitRepo config user.email 'test@vergil.local'
        & git -C $gitRepo config user.name 'VERGIL Test'
        Set-Content -LiteralPath (Join-Path $gitRepo 'README.md') -Value 'clean' -Encoding UTF8
        & git -C $gitRepo add README.md
        & git -C $gitRepo commit -q -m 'initial'

        $cleanInfo = Assert-VergilCleanGitRevision -RepoRoot $gitRepo
        Assert-True ($cleanInfo.CommitSha -match '^[0-9a-f]{40}$') 'Expected 40-char commit SHA.'
        Assert-True $cleanInfo.IsClean 'Expected IsClean=true.'

        # Untracked file makes tree dirty -> rejected
        Set-Content -LiteralPath (Join-Path $gitRepo 'stray.txt') -Value 'dirty' -Encoding UTF8
        Assert-Throws { Assert-VergilCleanGitRevision -RepoRoot $gitRepo } 'dirty'
        Remove-Item -LiteralPath (Join-Path $gitRepo 'stray.txt') -Force

        # Tracked modification makes tree dirty -> rejected
        Set-Content -LiteralPath (Join-Path $gitRepo 'README.md') -Value 'modified' -Encoding UTF8
        Assert-Throws { Assert-VergilCleanGitRevision -RepoRoot $gitRepo } 'dirty'
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase 'V-01.2 Stale launcher and stale frontend build artifacts rejected; fresh accepted' {
    $root = New-DisposableRoot
    try {
        $launcher = Join-Path $root 'Vergil.Launcher.exe'
        Set-Content -LiteralPath $launcher -Value 'stale-binary' -Encoding UTF8
        $oldTime = [DateTime]::UtcNow.AddMinutes(-10)
        [System.IO.File]::SetLastWriteTimeUtc($launcher, $oldTime)

        $buildStart = [DateTime]::UtcNow
        Assert-Throws { Assert-VergilFreshBuildArtifact -Path $launcher -BuildStartedUtc $buildStart -Label 'native Vergil.Launcher.exe' } 'Stale'

        # Freshly written artifact passes
        Set-Content -LiteralPath $launcher -Value 'fresh-binary' -Encoding UTF8
        $hash = Assert-VergilFreshBuildArtifact -Path $launcher -BuildStartedUtc $buildStart -Label 'native Vergil.Launcher.exe'
        Assert-True ($hash -match '^[0-9a-f]{64}$') 'Expected SHA-256 hash for fresh artifact.'
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase 'V-01.3 Managed assembly provenance verification detects commit mismatch' {
    # Check against an existing built assembly in repo if present, or verify mismatch rejection on a dotnet assembly.
    $coreDll = Join-Path $repoRoot 'src\Vergil.Core\bin\Release\net10.0\Vergil.Core.dll'
    if (Test-Path -LiteralPath $coreDll -PathType Leaf) {
        Assert-Throws {
            Assert-VergilManagedAssemblyProvenance -AssemblyPath $coreDll -ExpectedVersion '0.1.0-alpha' -ExpectedCommitSha 'ffffffffffffffffffffffffffffffffffffffff'
        } 'provenance mismatch'
    } else {
        # Fallback: verify missing assembly fails closed
        Assert-Throws {
            Assert-VergilManagedAssemblyProvenance -AssemblyPath $coreDll -ExpectedVersion '0.1.0-alpha' -ExpectedCommitSha 'ffffffffffffffffffffffffffffffffffffffff'
        } 'missing'
    }
}

Invoke-TestCase 'V-01.4 Archive manifest verification detects valid, modified, unexpected, and missing files and records separate SHA-256' {
    $root = New-DisposableRoot
    try {
        $fakeRepo = Join-Path $root 'repo'
        [void][System.IO.Directory]::CreateDirectory((Join-Path $fakeRepo 'release'))
        $dest = Resolve-VergilSafePackagingDestination -RepoRoot $fakeRepo -Version '0.1.0-alpha'
        $manifestInfo = New-MockReleasePackage -PackageDir $dest.DistDir -Version '0.1.0-alpha' -MarkerContent 'ok'

        [System.IO.Compression.ZipFile]::CreateFromDirectory($dest.DistDir, $dest.ZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
        $verified = Test-VergilZipArchiveAgainstManifest -ZipPath $dest.ZipPath -ManifestPath $manifestInfo.ManifestPath
        Assert-True ($verified.VerifiedFileCount -eq $manifestInfo.FileCount) 'Expected all files verified in archive.'
        Assert-True ($verified.ArchiveSha256 -match '^[0-9a-f]{64}$') 'Expected valid archive SHA-256.'

        Write-VergilArchiveSidecarAndProvenance -Destination $dest -CommitSha '0123456789abcdef0123456789abcdef01234567' -Branch 'main' -ArchiveVerification $verified
        Assert-True (Test-Path -LiteralPath $dest.ZipSha256Path -PathType Leaf) 'Expected separate .zip.sha256 file.'
        Assert-True (Test-Path -LiteralPath $dest.CandidateMetaPath -PathType Leaf) 'Expected separate .provenance.json file.'
        $sidecarText = (Get-Content -LiteralPath $dest.ZipSha256Path -Raw).Trim()
        Assert-True ($sidecarText -eq "$($verified.ArchiveSha256)  VERGIL-0.1.0-alpha-win-x64.zip") 'Sidecar SHA-256 mismatch.'
        $candMeta = Get-Content -LiteralPath $dest.CandidateMetaPath -Raw | ConvertFrom-Json
        Assert-True ($candMeta.gitCommit -eq '0123456789abcdef0123456789abcdef01234567') 'Candidate commit mismatch.'
        Assert-True ($candMeta.archiveSha256 -eq $verified.ArchiveSha256) 'Candidate archiveSha256 mismatch.'

        # Tampered/modified file inside ZIP -> rejected
        $badModZip = Join-Path $root 'modified.zip'
        Copy-Item -LiteralPath $dest.ZipPath -Destination $badModZip
        $z = [System.IO.Compression.ZipFile]::Open($badModZip, [System.IO.Compression.ZipArchiveMode]::Update)
        try {
            $e = $z.GetEntry('Desktop/Vergil.Desktop.exe')
            if ($null -eq $e) { $e = $z.GetEntry('Desktop\Vergil.Desktop.exe') }
            $e.Delete()
            $ne = $z.CreateEntry('Desktop/Vergil.Desktop.exe')
            $sw = New-Object System.IO.StreamWriter($ne.Open())
            $sw.Write('TAMPERED')
            $sw.Dispose()
        } finally { $z.Dispose() }
        Assert-Throws { Test-VergilZipArchiveAgainstManifest -ZipPath $badModZip -ManifestPath $manifestInfo.ManifestPath } 'SHA-256 mismatch'

        # Unexpected file inside ZIP -> rejected
        $badExtraZip = Join-Path $root 'extra.zip'
        Copy-Item -LiteralPath $dest.ZipPath -Destination $badExtraZip
        $z = [System.IO.Compression.ZipFile]::Open($badExtraZip, [System.IO.Compression.ZipArchiveMode]::Update)
        try {
            $ne = $z.CreateEntry('Desktop/injected.dll')
            $sw = New-Object System.IO.StreamWriter($ne.Open())
            $sw.Write('UNEXPECTED')
            $sw.Dispose()
        } finally { $z.Dispose() }
        Assert-Throws { Test-VergilZipArchiveAgainstManifest -ZipPath $badExtraZip -ManifestPath $manifestInfo.ManifestPath } 'Unexpected file'

        # Missing file from ZIP -> rejected
        $badMissingZip = Join-Path $root 'missing.zip'
        Copy-Item -LiteralPath $dest.ZipPath -Destination $badMissingZip
        $z = [System.IO.Compression.ZipFile]::Open($badMissingZip, [System.IO.Compression.ZipArchiveMode]::Update)
        try {
            $e = $z.GetEntry('RELEASE_NOTES.md')
            $e.Delete()
        } finally { $z.Dispose() }
        Assert-Throws { Test-VergilZipArchiveAgainstManifest -ZipPath $badMissingZip -ManifestPath $manifestInfo.ManifestPath } 'missing expected file'
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase 'V-16.1 Malformed versions and unexpected output roots rejected' {
    $root = New-DisposableRoot
    try {
        $fakeRepo = Join-Path $root 'repo'
        [void][System.IO.Directory]::CreateDirectory((Join-Path $fakeRepo 'release'))

        foreach ($badVer in @('', '   ', '..\evil', '0.1.0-alpha\..\..\x', '0.1.0/alpha', 'v0.1.0', '0.1', '0.1.0 alpha', ('0.1.0-' + ('a' * 65)))) {
            Assert-Throws { Resolve-VergilSafePackagingDestination -RepoRoot $fakeRepo -Version $badVer }
        }

        # Valid version accepted
        $ok = Resolve-VergilSafePackagingDestination -RepoRoot $fakeRepo -Version '0.1.0-alpha'
        Assert-True ($ok.DistName -eq 'VERGIL-0.1.0-alpha-win-x64') 'Expected canonical dist name.'

        # Unexpected output root rejected
        $outside = Join-Path $root 'outside'
        [void][System.IO.Directory]::CreateDirectory($outside)
        Assert-Throws { Resolve-VergilSafePackagingDestination -RepoRoot $fakeRepo -Version '0.1.0-alpha' -ReleaseBase $outside } 'Unexpected packaging output root'
        Assert-Throws { Resolve-VergilSafePackagingDestination -RepoRoot $fakeRepo -Version '0.1.0-alpha' -ReleaseBase (Join-Path $fakeRepo 'release\..\outside') } 'Unexpected packaging output root'
        Assert-Throws { Resolve-VergilSafePackagingDestination -RepoRoot $fakeRepo -Version '0.1.0-alpha' -ReleaseBase '\\server\share\release' } 'UNC'
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase 'V-16.2 Reparse-point ancestor (NTFS junction) rejected without deleting target' {
    $root = New-DisposableRoot
    try {
        $fakeRepo = Join-Path $root 'repo'
        $victim   = Join-Path $root 'victim'
        [void][System.IO.Directory]::CreateDirectory($fakeRepo)
        [void][System.IO.Directory]::CreateDirectory($victim)
        Set-Content -LiteralPath (Join-Path $victim 'precious.txt') -Value 'KEEP-ME' -Encoding UTF8

        $junctionPath = Join-Path $fakeRepo 'release'
        $mkOut = cmd /c mklink /J "`"$junctionPath`"" "`"$victim`"" 2>&1
        Assert-True ($LASTEXITCODE -eq 0) "Failed to create test NTFS junction: $mkOut"

        Assert-Throws { Resolve-VergilSafePackagingDestination -RepoRoot $fakeRepo -Version '0.1.0-alpha' } 'Reparse point'
        Assert-True (Test-Path -LiteralPath (Join-Path $victim 'precious.txt') -PathType Leaf) 'Victim file must remain untouched!'
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase 'V-16.3 Packaging cleanup restricts deletion to verified VERGIL artifacts and preserves unrelated files' {
    $root = New-DisposableRoot
    try {
        $fakeRepo = Join-Path $root 'repo'
        $relDir = Join-Path $fakeRepo 'release'
        [void][System.IO.Directory]::CreateDirectory($relDir)
        $dest = Resolve-VergilSafePackagingDestination -RepoRoot $fakeRepo -Version '0.1.0-alpha'

        # Unrelated sibling file inside release\ must always be preserved
        $sibling = Join-Path $relDir 'unrelated-notes.txt'
        Set-Content -LiteralPath $sibling -Value 'do-not-delete' -Encoding UTF8

        # Case A: Unrelated folder at distDir (no manifest/provenance) -> refused and preserved
        [void][System.IO.Directory]::CreateDirectory($dest.DistDir)
        $unrelatedInside = Join-Path $dest.DistDir 'my-work.txt'
        Set-Content -LiteralPath $unrelatedInside -Value 'keep' -Encoding UTF8
        Assert-Throws { Remove-VergilVerifiedPackagingArtifacts -Destination $dest } 'missing VERGIL package manifest'
        Assert-True (Test-Path -LiteralPath $unrelatedInside -PathType Leaf) 'Unrelated file inside distDir must be preserved.'
        Remove-Item -LiteralPath $dest.DistDir -Recurse -Force

        # Case B: Verified package folder WITH an extra unrelated file -> refused and preserved
        [void](New-MockReleasePackage -PackageDir $dest.DistDir -Version '0.1.0-alpha' -MarkerContent 'ok')
        $extraInside = Join-Path $dest.DistDir 'extra-unrelated.txt'
        Set-Content -LiteralPath $extraInside -Value 'keep' -Encoding UTF8
        Assert-Throws { Remove-VergilVerifiedPackagingArtifacts -Destination $dest } 'unrelated or unexpected files'
        Assert-True (Test-Path -LiteralPath $extraInside -PathType Leaf) 'Extra file inside package dir must be preserved.'
        Remove-Item -LiteralPath $extraInside -Force

        # Case C: Unrelated ZIP without matching sidecar -> refused and preserved
        Set-Content -LiteralPath $dest.ZipPath -Value 'not-a-verified-vergil-zip' -Encoding UTF8
        Assert-Throws { Remove-VergilVerifiedPackagingArtifacts -Destination $dest } 'missing matching sidecar'
        Assert-True (Test-Path -LiteralPath $dest.ZipPath -PathType Leaf) 'Unverified ZIP must be preserved.'
        Remove-Item -LiteralPath $dest.ZipPath -Force

        # Case D: Verified package folder + verified ZIP + sidecar + provenance -> cleanly removed while sibling preserved
        $mInfo = New-MockReleasePackage -PackageDir $dest.DistDir -Version '0.1.0-alpha' -MarkerContent 'clean'
        [System.IO.Compression.ZipFile]::CreateFromDirectory($dest.DistDir, $dest.ZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
        $ver = Test-VergilZipArchiveAgainstManifest -ZipPath $dest.ZipPath -ManifestPath $mInfo.ManifestPath
        Write-VergilArchiveSidecarAndProvenance -Destination $dest -CommitSha '0123456789abcdef0123456789abcdef01234567' -Branch 'main' -ArchiveVerification $ver

        Remove-VergilVerifiedPackagingArtifacts -Destination $dest
        Assert-True (-not (Test-Path -LiteralPath $dest.DistDir)) 'Verified old DistDir should be removed.'
        Assert-True (-not (Test-Path -LiteralPath $dest.ZipPath)) 'Verified old ZipPath should be removed.'
        Assert-True (-not (Test-Path -LiteralPath $dest.ZipSha256Path)) 'Verified old sidecar should be removed.'
        Assert-True (Test-Path -LiteralPath $sibling -PathType Leaf) 'Unrelated sibling file in release\ MUST be preserved.'
    } finally {
        Remove-DisposableRoot $root
    }
}

# ==============================================================================
# GROUP B: V-08 (Installed-Content Ownership) & V-09 (Transactional Recovery)
# ==============================================================================

Invoke-TestCase 'V-08.1 Valid fresh install, upgrade, uninstall, and user-data preservation' {
    $root = New-DisposableRoot
    try {
        $pf       = Join-Path $root 'ProgramFiles'
        $start    = Join-Path $root 'StartMenu'
        $state    = Join-Path $root 'ProgramData\VERGIL\deployment'
        $userData = Join-Path $root 'LocalAppData\VERGIL'
        $pkgV1    = Join-Path $root 'pkg-v1'
        $pkgV2    = Join-Path $root 'pkg-v2'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($start)
        [void][System.IO.Directory]::CreateDirectory($userData)
        Set-Content -LiteralPath (Join-Path $userData 'vergil.db') -Value 'USER-SQLITE-DATA' -Encoding UTF8

        [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')
        [void](New-MockReleasePackage -PackageDir $pkgV2 -Version '0.1.0-alpha' -MarkerContent 'v2')

        # Fresh install
        $r1 = Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest
        Assert-True ($r1.Committed -and $r1.BackupCleanupSucceeded -and (-not $r1.Upgraded)) 'Expected clean committed fresh install.'
        Assert-True (Test-Path -LiteralPath (Join-Path $pf 'VERGIL\vergil-install-inventory.json') -PathType Leaf) 'Expected persistent inventory.'
        Assert-True (Test-Path -LiteralPath (Join-Path $start 'VERGIL.lnk') -PathType Leaf) 'Expected verified shortcut.'
        Assert-True ((Get-Content -LiteralPath (Join-Path $pf 'VERGIL\Vergil.Desktop.exe') -Raw).Trim() -eq 'DESKTOP-v1') 'Expected v1 binary.'

        # Valid upgrade
        $r2 = Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest
        Assert-True ($r2.Committed -and $r2.BackupCleanupSucceeded -and $r2.Upgraded) 'Expected clean committed upgrade.'
        Assert-True ((Get-Content -LiteralPath (Join-Path $pf 'VERGIL\Vergil.Desktop.exe') -Raw).Trim() -eq 'DESKTOP-v2') 'Expected v2 binary.'
        Assert-True (Test-Path -LiteralPath (Join-Path $userData 'vergil.db') -PathType Leaf) 'User data must be preserved across upgrade.'

        # Valid uninstall
        $u1 = Invoke-VergilSafeUninstall -ProgramFilesDir $pf -StartMenuProgramsDir $start -RunRegistryPath '' -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest
        Assert-True ($u1.RemovedDir -and $u1.RemovedShortcut -and $u1.Committed -and $u1.BackupCleanupSucceeded) 'Expected clean uninstall.'
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $pf 'VERGIL'))) 'Install dir should be removed.'
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $start 'VERGIL.lnk'))) 'VERGIL shortcut should be removed.'
        Assert-True (Test-Path -LiteralPath (Join-Path $userData 'vergil.db') -PathType Leaf) 'User data MUST be preserved on uninstall.'
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase 'V-08.2 Unrelated directory, unexpected extra file, missing/invalid inventory, and legacy policy' {
    $root = New-DisposableRoot
    try {
        $pf    = Join-Path $root 'ProgramFiles'
        $start = Join-Path $root 'StartMenu'
        $state = Join-Path $root 'ProgramData\VERGIL\deployment'
        $pkgV1 = Join-Path $root 'pkg-v1'
        $pkgV2 = Join-Path $root 'pkg-v2'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($start)
        [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')
        [void](New-MockReleasePackage -PackageDir $pkgV2 -Version '0.1.0-alpha' -MarkerContent 'v2')

        # A. Unrelated protected directory at ProgramFiles\VERGIL -> refused by BOTH install and uninstall
        $unrelatedDir = Join-Path $pf 'VERGIL'
        [void][System.IO.Directory]::CreateDirectory($unrelatedDir)
        $unrelatedFile = Join-Path $unrelatedDir 'corp-tool.exe'
        Set-Content -LiteralPath $unrelatedFile -Value 'UNRELATED' -Encoding UTF8

        Assert-Throws { Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'inventory.*missing'
        Assert-Throws { Invoke-VergilSafeUninstall -ProgramFilesDir $pf -StartMenuProgramsDir $start -RunRegistryPath '' -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'inventory.*missing'
        Assert-True (Test-Path -LiteralPath $unrelatedFile -PathType Leaf) 'Unrelated directory content must be preserved.'
        Remove-Item -LiteralPath $unrelatedDir -Recurse -Force

        # B. Valid install + unexpected extra file -> refused by BOTH upgrade and uninstall
        [void](Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest)
        $extraFile = Join-Path $pf 'VERGIL\admin-custom-note.txt'
        Set-Content -LiteralPath $extraFile -Value 'KEEP' -Encoding UTF8

        Assert-Throws { Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'unexpected non-VERGIL file'
        Assert-Throws { Invoke-VergilSafeUninstall -ProgramFilesDir $pf -StartMenuProgramsDir $start -RunRegistryPath '' -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'unexpected non-VERGIL file'
        Assert-True (Test-Path -LiteralPath $extraFile -PathType Leaf) 'Unexpected extra file must be preserved.'
        Remove-Item -LiteralPath $extraFile -Force

        # C. Invalid installation inventory (malformed JSON, then wrong installRoot binding) -> refused
        $invPath = Join-Path $pf 'VERGIL\vergil-install-inventory.json'
        $origInv = Get-Content -LiteralPath $invPath -Raw -Encoding UTF8
        Set-Content -LiteralPath $invPath -Value '{ bad json' -Encoding UTF8
        Assert-Throws { Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'malformed JSON'
        Assert-Throws { Invoke-VergilSafeUninstall -ProgramFilesDir $pf -StartMenuProgramsDir $start -RunRegistryPath '' -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'malformed JSON'

        $wrongRootInv = ($origInv | ConvertFrom-Json)
        $wrongRootInv.installRoot = 'D:\SomeOtherPlace\VERGIL'
        Set-Content -LiteralPath $invPath -Value ($wrongRootInv | ConvertTo-Json -Depth 8) -Encoding UTF8
        Assert-Throws { Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'does not match'
        Assert-Throws { Invoke-VergilSafeUninstall -ProgramFilesDir $pf -StartMenuProgramsDir $start -RunRegistryPath '' -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'does not match'

        # D. Legacy pre-011E layout (inventory deleted, valid SHA256SUMS.txt present):
        #    Refused by default (no silent adoption); explicit -AllowLegacyMigration succeeds ONLY when no unexpected files exist.
        Remove-Item -LiteralPath $invPath -Force
        Assert-Throws { Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'legacy pre-011E'
        Assert-Throws { Invoke-VergilSafeUninstall -ProgramFilesDir $pf -StartMenuProgramsDir $start -RunRegistryPath '' -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'legacy pre-011E'

        # Legacy with unexpected file still refused even with -AllowLegacyMigration
        Set-Content -LiteralPath $extraFile -Value 'KEEP' -Encoding UTF8
        Assert-Throws { Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -AllowLegacyMigration -SkipAclHardeningForUnprivilegedTest } 'unexpected non-VERGIL file'
        Remove-Item -LiteralPath $extraFile -Force

        # Clean legacy layout migrates safely with explicit -AllowLegacyMigration
        $migrated = Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -AllowLegacyMigration -SkipAclHardeningForUnprivilegedTest
        Assert-True ($migrated.Committed -and (Test-Path -LiteralPath $invPath -PathType Leaf)) 'Legacy migration should install verified inventory.'
        Remove-Item -LiteralPath $invPath
        $removed = Invoke-VergilSafeUninstall -ProgramFilesDir $pf -StartMenuProgramsDir $start -RunRegistryPath '' -DeploymentStateDir $state -AllowLegacyUninstall -SkipAclCheckForUnprivilegedTest
        Assert-True ($removed.Committed -and $removed.BackupCleanupSucceeded -and !(Test-Path $migrated.TargetDir)) 'Opted-in verified legacy uninstall failed.'

    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase 'V-08.3 Unrelated same-name Start Menu shortcut preserved on BOTH install and uninstall' {
    $root = New-DisposableRoot
    try {
        $pf    = Join-Path $root 'ProgramFiles'
        $start = Join-Path $root 'StartMenu'
        $state = Join-Path $root 'ProgramData\VERGIL\deployment'
        $pkgV1 = Join-Path $root 'pkg-v1'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($start)
        [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')

        $otherExe = Join-Path $root 'OtherApp.exe'
        Set-Content -LiteralPath $otherExe -Value 'OTHER' -Encoding UTF8
        $scPath = Join-Path $start 'VERGIL.lnk'
        New-ShortcutFile -ShortcutPath $scPath -TargetPath $otherExe

        # Install refuses before modifying ProgramFiles\VERGIL and preserves unrelated shortcut
        Assert-Throws { Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'unrelated target'
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $pf 'VERGIL'))) 'Install dir should not be created when shortcut conflict blocks install.'
        $wsh = New-Object -ComObject WScript.Shell
        Assert-True ([string]::Equals($wsh.CreateShortcut($scPath).TargetPath, $otherExe, [System.StringComparison]::OrdinalIgnoreCase)) 'Unrelated shortcut must not be overwritten.'

        # Install with -SkipShortcut succeeds, then uninstall with unrelated shortcut refuses and preserves BOTH
        [void](Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipShortcut -SkipAclHardeningForUnprivilegedTest)
        Assert-Throws { Invoke-VergilSafeUninstall -ProgramFilesDir $pf -StartMenuProgramsDir $start -RunRegistryPath '' -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'unrelated target'
        Assert-True (Test-Path -LiteralPath $scPath -PathType Leaf) 'Unrelated shortcut must NOT be deleted.'
        Assert-True (Test-Path -LiteralPath (Join-Path $pf 'VERGIL\Vergil.Desktop.exe') -PathType Leaf) 'Install dir should remain intact when uninstall refuses on unrelated shortcut.'
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase 'V-09.1 Interruption after EVERY meaningful transaction phase recovers cleanly' {
    $phases = @('Staging', 'Staged', 'MovingTargetToBackup', 'TargetMovedToBackup', 'MovingStageToTarget', 'StageMovedToTarget', 'Committed', 'CleaningBackup')
    foreach ($phase in $phases) {
        $root = New-DisposableRoot
        try {
            $pf    = Join-Path $root 'ProgramFiles'
            $start = Join-Path $root 'StartMenu'
            $state = Join-Path $root 'ProgramData\VERGIL\deployment'
            $pkgV1 = Join-Path $root 'pkg-v1'
            $pkgV2 = Join-Path $root 'pkg-v2'
            [void][System.IO.Directory]::CreateDirectory($pf)
            [void][System.IO.Directory]::CreateDirectory($start)
            [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')
            [void](New-MockReleasePackage -PackageDir $pkgV2 -Version '0.1.0-alpha' -MarkerContent 'v2')

            [void](Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest)

            Assert-Throws {
                Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -InterruptAfterPhase $phase -SkipAclHardeningForUnprivilegedTest
            } "SIMULATED_INTERRUPTION_AFTER_PHASE:$phase"

            Assert-True (Test-Path -LiteralPath (Join-Path $state 'transaction.json') -PathType Leaf) "Expected durable transaction.json after interruption at $phase."

            $rec = Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest
            Assert-True ($rec.RecoveryNeeded -and $rec.Recovered) "Recovery failed for phase $phase."
            Assert-True (-not (Test-Path -LiteralPath (Join-Path $state 'transaction.json'))) "transaction.json should be cleared after recovery of $phase."

            $activeContent = (Get-Content -LiteralPath (Join-Path $pf 'VERGIL\Vergil.Desktop.exe') -Raw).Trim()
            if ($phase -in @('Committed', 'CleaningBackup')) {
                Assert-True ($activeContent -eq 'DESKTOP-v2') "Post-commit phase $phase must keep committed v2 (got $activeContent)."
            } else {
                Assert-True ($activeContent -eq 'DESKTOP-v1') "Pre-commit phase $phase must restore verified v1 (got $activeContent)."
            }
            # Zero leftover stage/backup/failed dirs (use PS wildcard rather than Win32 -Filter which matches 'VERGIL' itself)
            $leftovers = @(Get-ChildItem -LiteralPath $pf | Where-Object { $_.Name -like 'VERGIL.*' })
            Assert-True ($leftovers.Count -eq 0) "Expected zero leftover transient dirs after recovery of $phase."
        } finally {
            Remove-DisposableRoot $root
        }
    }
}

Invoke-TestCase 'V-09.2 Tampered transaction journal paths rejected without deleting anything' {
    $root = New-DisposableRoot
    try {
        $pf    = Join-Path $root 'ProgramFiles'
        $state = Join-Path $root 'ProgramData\VERGIL\deployment'
        $victim = Join-Path $root 'VictimDir'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($state)
        [void][System.IO.Directory]::CreateDirectory($victim)
        Set-Content -LiteralPath (Join-Path $victim 'keep.txt') -Value 'SAFE' -Encoding UTF8

        $badTx = [ordered]@{
            schemaVersion   = 1
            transactionId   = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'
            operation       = 'Upgrade'
            phase           = 'Staged'
            programFilesDir = $pf
            targetDir       = (Join-Path $pf 'VERGIL')
            stageDir        = $victim
            backupDir       = (Join-Path $pf 'VERGIL.backup.aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa')
            hadPrevious     = $false
            committed       = $false
        }
        Set-Content -LiteralPath (Join-Path $state 'transaction.json') -Value ($badTx | ConvertTo-Json) -Encoding UTF8

        Assert-Throws { Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'does not match expected'
        Assert-True (Test-Path -LiteralPath (Join-Path $victim 'keep.txt') -PathType Leaf) 'Victim directory must remain untouched.'
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase 'V-09.3 Concurrent install and uninstall serialized by shared deployment lock' {
    $root = New-DisposableRoot
    try {
        $pf    = Join-Path $root 'ProgramFiles'
        $start = Join-Path $root 'StartMenu'
        $state = Join-Path $root 'ProgramData\VERGIL\deployment'
        $pkgV1 = Join-Path $root 'pkg-v1'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($start)
        [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')

        $heldLock = Enter-VergilDeploymentLock -DeploymentStateDir $state -Operation 'Install' -SkipAclHardeningForUnprivilegedTest
        try {
            Assert-Throws { Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'Concurrent VERGIL deployment'
            Assert-Throws { Invoke-VergilSafeUninstall -ProgramFilesDir $pf -StartMenuProgramsDir $start -RunRegistryPath '' -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'Concurrent VERGIL deployment'
        } finally {
            Exit-VergilDeploymentLock -LockHandle $heldLock
        }

        # After lock release, install succeeds cleanly
        $ok = Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest
        Assert-True $ok.Committed 'Install should succeed once shared lock is released.'
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase 'V-09.4 Locked file, failed directory replacement, failed rollback, and post-commit backup cleanup failure' {
    $root = New-DisposableRoot
    try {
        $pf    = Join-Path $root 'ProgramFiles'
        $start = Join-Path $root 'StartMenu'
        $state = Join-Path $root 'ProgramData\VERGIL\deployment'
        $pkgV1 = Join-Path $root 'pkg-v1'
        $pkgV2 = Join-Path $root 'pkg-v2'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($start)
        [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')
        [void](New-MockReleasePackage -PackageDir $pkgV2 -Version '0.1.0-alpha' -MarkerContent 'v2')

        [void](Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest)

        # A. Locked file inside ProgramFiles\VERGIL:
        #    1) Exclusive lock (FileShare.None) blocks pre-upgrade inspection; v1 stays intact.
        #    2) Shared-read lock (FileShare.Read) passes pre-upgrade inspection and blocks Directory.Move(target, backup); v1 stays intact!
        $lockedPath = Join-Path $pf 'VERGIL\Vergil.Desktop.exe'
        $exclLock = [System.IO.File]::Open($lockedPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
        try {
            Assert-Throws {
                Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest
            }
        } finally {
            $exclLock.Dispose()
        }
        Assert-True ((Get-Content -LiteralPath $lockedPath -Raw).Trim() -eq 'DESKTOP-v1') 'Exclusively locked-file upgrade failure must preserve v1.'

        $readLock = [System.IO.File]::Open($lockedPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
        try {
            Assert-Throws {
                Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest
            } 'Installation failed'
        } finally {
            $readLock.Dispose()
        }
        Assert-True ((Get-Content -LiteralPath $lockedPath -Raw).Trim() -eq 'DESKTOP-v1') 'Directory-move locked-file upgrade failure must preserve v1.'

        # B. Failed post-swap step -> verified rollback restores v1
        [void](Assert-Throws {
            Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest -AfterSwapBeforeCleanupHook {
                throw 'Simulated post-swap failure'
            }
        } 'restored and verified')
        Assert-True ((Get-Content -LiteralPath $lockedPath -Raw).Trim() -eq 'DESKTOP-v1') 'Verified rollback must restore v1.'

        # C. Failed rollback -> MUST NOT report restoration succeeded, preserves recoverable state for subsequent recovery!
        $failedRollbackMsg = Assert-Throws {
            Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest -AfterSwapBeforeCleanupHook {
                throw 'Simulated swap-stage failure'
            } -BeforeRestoreHook {
                throw 'Simulated restore I/O failure'
            }
        } 'rollback could NOT be verified'
        Assert-True ($failedRollbackMsg -notmatch 'was restored and verified') 'Must NOT claim rollback succeeded when restore failed.'
        Assert-True (Test-Path -LiteralPath (Join-Path $state 'transaction.json') -PathType Leaf) 'Recoverable journal must be preserved after failed rollback.'

        # Subsequent recovery restores verified v1 cleanly!
        $recAfterFail = Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest
        Assert-True ($recAfterFail.Recovered -and $recAfterFail.Action -eq 'RestoredPreviousInstallation') 'Subsequent recovery must restore v1.'
        Assert-True ((Get-Content -LiteralPath $lockedPath -Raw).Trim() -eq 'DESKTOP-v1') 'Restored v1 must match original content.'

        # D. Failed backup cleanup after successful commit -> reports Committed=true, BackupCleanupSucceeded=false, keeps v2!
        $resCleanupFail = Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest -FailOnBackupCleanup
        Assert-True $resCleanupFail.Committed 'Committed installation must stay Committed=true.'
        Assert-True (-not $resCleanupFail.BackupCleanupSucceeded) 'BackupCleanupSucceeded must be false.'
        Assert-True (Test-Path -LiteralPath $resCleanupFail.PendingBackupDir -PathType Container) 'Pending backup dir should still exist.'
        Assert-True ((Get-Content -LiteralPath $lockedPath -Raw).Trim() -eq 'DESKTOP-v2') 'Committed v2 must remain active.'

        # Recovery completes pending backup cleanup while preserving committed v2
        $recCleanup = Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest
        Assert-True ($recCleanup.Recovered -and $recCleanup.Action -eq 'CompletedCommittedCleanup') 'Recovery must finish pending backup cleanup.'
        Assert-True (-not (Test-Path -LiteralPath $resCleanupFail.PendingBackupDir)) 'Pending backup dir should now be removed.'
        Assert-True ((Get-Content -LiteralPath $lockedPath -Raw).Trim() -eq 'DESKTOP-v2') 'Committed v2 must stay intact after cleanup recovery.'
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase 'V-09.5 Real child process abrupt termination releases lock and leaves recoverable state' {
    $root = New-DisposableRoot
    try {
        $pf    = Join-Path $root 'ProgramFiles'
        $start = Join-Path $root 'StartMenu'
        $state = Join-Path $root 'ProgramData\VERGIL\deployment'
        $pkgV1 = Join-Path $root 'pkg-v1'
        $pkgV2 = Join-Path $root 'pkg-v2'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($start)
        [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')
        [void](New-MockReleasePackage -PackageDir $pkgV2 -Version '0.1.0-alpha' -MarkerContent 'v2')

        [void](Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest)

        # Spawn a real separate PowerShell process that terminates abruptly via Environment.FailFast-equivalent exit after TargetMovedToBackup.
        $childScript = Join-Path $root 'crash-child.ps1'
        @"
. '$installScript'
try {
    Invoke-VergilStagedInstall -PackageRoot '$pkgV2' -ProgramFilesDir '$pf' -StartMenuProgramsDir '$start' -DeploymentStateDir '$state' -InterruptAfterPhase 'TargetMovedToBackup' -SkipAclHardeningForUnprivilegedTest
} catch {
    [System.Environment]::Exit(42)
}
"@ | Set-Content -LiteralPath $childScript -Encoding UTF8

        $psExe = if ($PSVersionTable.PSVersion.Major -ge 7) { 'pwsh' } else { 'powershell.exe' }
        $proc = Start-Process -FilePath $psExe -ArgumentList @('-NoProfile', '-File', $childScript) -Wait -PassThru -WindowStyle Hidden
        Assert-True ($proc.ExitCode -eq 42) "Expected child process exit code 42, got $($proc.ExitCode)."
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $pf 'VERGIL'))) 'Target dir should be moved aside in TargetMovedToBackup phase.'

        # Parent process acquires lock cleanly (OS released lock on child exit) and recovers v1!
        $rec = Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest
        Assert-True ($rec.Recovered -and $rec.Action -eq 'RestoredPreviousInstallation') 'Expected recovery after child process exit to restore v1.'
        Assert-True ((Get-Content -LiteralPath (Join-Path $pf 'VERGIL\Vergil.Desktop.exe') -Raw).Trim() -eq 'DESKTOP-v1') 'Restored v1 content mismatch.'
    } finally {
        Remove-DisposableRoot $root
    }
}

# ==============================================================================
# GROUP C: V-30 (Documentation, Version Metadata, & Third-Party Notices)
# ==============================================================================

Invoke-TestCase 'V-30.1 Repository version metadata is aligned across .csproj, package.json, and package-lock.json' {
    Assert-True (Assert-VergilRepositoryVersionConsistency -RepoRoot $repoRoot -ExpectedVersion '0.1.1-alpha') 'Repository version metadata mismatch.'
}

Invoke-TestCase 'V-30.2 Documentation and scripts match actual deployment layout, parameters, and notices' {
    $readme = Get-Content -LiteralPath (Join-Path $repoRoot 'README.md') -Raw -Encoding UTF8
    Assert-True ($readme -notmatch '-RemoveUserData\s*\r?\n') 'README must not instruct users to pass nonexistent -RemoveUserData parameter.'
    Assert-True ($readme -notmatch 'copies `Desktop\\` to `C:\\Program Files\\VERGIL\\Desktop\\`') 'README must not describe outdated VERGIL\Desktop layout.'
    Assert-True ($readme -match 'flattens `Desktop\\` directly into `C:\\Program Files\\VERGIL\\`') 'README must document flattened Desktop deployment layout.'
    Assert-True ($readme -match 'External network traffic DOES occur') 'README must accurately disclose network activity for Windows operations.'
    $store = Get-Content -LiteralPath (Join-Path $repoRoot 'src\Vergil.Infrastructure\Persistence\SqlitePersistenceStore.cs') -Raw -Encoding UTF8
    $versions = [regex]::Matches($store, '(?m)^\s*public const int CurrentSchemaVersion\s*=\s*(\d+);')
    Assert-True ($versions.Count -eq 1) 'Expected one authoritative SQLite schema version.'
    $schema = $versions[0].Groups[1].Value
    $operations = Get-Content -LiteralPath (Join-Path $repoRoot 'docs\OPERATIONS.md') -Raw -Encoding UTF8
    foreach ($guide in @($readme, $operations)) {
        Assert-True ($guide -match "WAL mode and schema version $schema\b") "Expected WAL mode and schema version $schema."
        Assert-True ($guide -notmatch "schema (?:version |v)(?!$schema\b)\d+") 'Conflicting SQLite schema version in current documentation.'
    }
    Assert-True ($readme -notmatch 'schema v5|WAL v5') 'README must not contain outdated SQLite schema v5 references.'

    $uninst = Get-Content -LiteralPath $uninstallScript -Raw -Encoding UTF8
    Assert-True ($uninst -notmatch "Remove-ItemProperty -Path 'HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Run' -Name 'VERGIL'") 'Uninstall-Vergil.ps1 must not print unverified manual Remove-ItemProperty command.'

    $notices = Get-Content -LiteralPath (Join-Path $repoRoot 'THIRD_PARTY_NOTICES.md') -Raw -Encoding UTF8
    foreach ($requiredNotice in @('Microsoft.Web.WebView2', 'BSD-3-Clause', 'SIL OPEN FONT LICENSE Version 1.1', 'scheduler', 'lucide-react', 'ISC License', 'SQLitePCLRaw', 'Visual C\+\+ Static Runtime')) {
        Assert-True ($notices -match $requiredNotice) "THIRD_PARTY_NOTICES.md missing required section/notice: $requiredNotice"
    }
}

# ==============================================================================
# TASK 011E-R1: R1 (Ownership vs Complete Integrity), R2 (Equivalent Recovery), R3 (Frontend Provenance)
# ==============================================================================

Invoke-TestCase '011E-R1 R1.1 CompleteIntegrity rejects missing non-core DLL, missing frontend asset, and modified file while OwnershipOnly allows safe removal of incomplete install' {
    $root = New-DisposableRoot
    try {
        $pf    = Join-Path $root 'ProgramFiles'
        $start = Join-Path $root 'StartMenu'
        $state = Join-Path $root 'ProgramData\VERGIL\deployment'
        $pkgV1 = Join-Path $root 'pkg-v1'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($start)
        [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')

        [void](Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest)
        $installDir = Join-Path $pf 'VERGIL'

        # Complete valid installation passes CompleteIntegrity in both installer and uninstaller
        $c1 = Test-VergilInstalledContentOwnership -TargetDir $installDir -ExpectedInstallRoot $installDir -Mode 'CompleteIntegrity' -SkipAclCheckForUnprivilegedTest
        $c2 = Test-VergilUninstallContentOwnership -TargetDir $installDir -ExpectedInstallRoot $installDir -Mode 'CompleteIntegrity' -SkipAclCheckForUnprivilegedTest
        Assert-True ($c1.IsComplete -and $c1.MissingCount -eq 0 -and $c2.IsComplete -and $c2.MissingCount -eq 0) 'Complete install must pass CompleteIntegrity.'

        # Missing non-core DLL fails CompleteIntegrity in both scripts
        $coreDllPath = Join-Path $installDir 'Vergil.Core.dll'
        $coreDllSaved = [IO.File]::ReadAllBytes($coreDllPath)
        Remove-Item -LiteralPath $coreDllPath -Force
        [void](Assert-Throws { Test-VergilInstalledContentOwnership -TargetDir $installDir -ExpectedInstallRoot $installDir -Mode 'CompleteIntegrity' -SkipAclCheckForUnprivilegedTest } 'incomplete VERGIL installation')
        [void](Assert-Throws { Test-VergilUninstallContentOwnership -TargetDir $installDir -ExpectedInstallRoot $installDir -Mode 'CompleteIntegrity' -SkipAclCheckForUnprivilegedTest } 'incomplete VERGIL installation')
        # OwnershipOnly still identifies remaining VERGIL-owned content
        $ownOnly = Test-VergilInstalledContentOwnership -TargetDir $installDir -ExpectedInstallRoot $installDir -Mode 'OwnershipOnly' -SkipAclCheckForUnprivilegedTest
        Assert-True ($ownOnly.Verified -and (-not $ownOnly.IsComplete) -and ($ownOnly.MissingCount -eq 1)) 'OwnershipOnly should report verified but incomplete.'
        [IO.File]::WriteAllBytes($coreDllPath,$coreDllSaved)

        # Missing frontend asset fails CompleteIntegrity
        $indexPath = Join-Path $installDir 'wwwroot\index.html'
        Remove-Item -LiteralPath $indexPath -Force
        [void](Assert-Throws { Test-VergilInstalledContentOwnership -TargetDir $installDir -ExpectedInstallRoot $installDir -Mode 'CompleteIntegrity' -SkipAclCheckForUnprivilegedTest } 'incomplete VERGIL installation')

        # Modified declared file rejected in BOTH CompleteIntegrity and OwnershipOnly
        $origNotes = Get-Content -LiteralPath (Join-Path $installDir 'RELEASE_NOTES.md') -Raw -Encoding UTF8
        Set-Content -LiteralPath (Join-Path $installDir 'RELEASE_NOTES.md') -Value 'TAMPERED' -Encoding UTF8
        [void](Assert-Throws { Test-VergilInstalledContentOwnership -TargetDir $installDir -ExpectedInstallRoot $installDir -Mode 'OwnershipOnly' -SkipAclCheckForUnprivilegedTest } 'hash does not match')
        [void](Assert-Throws { Test-VergilUninstallContentOwnership -TargetDir $installDir -ExpectedInstallRoot $installDir -Mode 'OwnershipOnly' -SkipAclCheckForUnprivilegedTest } 'hash does not match')
        Set-Content -LiteralPath (Join-Path $installDir 'RELEASE_NOTES.md') -Value $origNotes -NoNewline -Encoding UTF8

        # Unexpected file remains protected even under OwnershipOnly
        $extraFile = Join-Path $installDir 'keep-admin-file.txt'
        Set-Content -LiteralPath $extraFile -Value 'KEEP' -Encoding UTF8
        [void](Assert-Throws { Invoke-VergilSafeUninstall -ProgramFilesDir $pf -StartMenuProgramsDir $start -RunRegistryPath '' -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'unexpected non-VERGIL file')
        Assert-True (Test-Path -LiteralPath $extraFile -PathType Leaf) 'Unexpected file must remain protected.'
        Remove-Item -LiteralPath $extraFile -Force

        # Partially missing but VERGIL-owned installation (wwwroot\index.html absent) CAN be safely uninstalled
        $uninstPartial = Invoke-VergilSafeUninstall -ProgramFilesDir $pf -StartMenuProgramsDir $start -RunRegistryPath '' -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest
        Assert-True ($uninstPartial.RemovedDir -and $uninstPartial.Committed -and (-not $uninstPartial.RemovedWasComplete)) 'Incomplete VERGIL-owned install should uninstall safely.'
        Assert-True (-not (Test-Path -LiteralPath $installDir)) 'Incomplete install dir should be removed.'
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase '011E-R1 R1.2 Incomplete restored installation cannot produce verified rollback success' {
    $root = New-DisposableRoot
    try {
        $pf    = Join-Path $root 'ProgramFiles'
        $start = Join-Path $root 'StartMenu'
        $state = Join-Path $root 'ProgramData\VERGIL\deployment'
        $pkgV1 = Join-Path $root 'pkg-v1'
        $pkgV2 = Join-Path $root 'pkg-v2'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($start)
        [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')
        [void](New-MockReleasePackage -PackageDir $pkgV2 -Version '0.1.0-alpha' -MarkerContent 'v2')

        [void](Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest)

        # Corrupt backup by deleting non-core Vergil.Core.dll before rollback restore -> rollback MUST fail verification!
        $errMsg = Assert-Throws {
            Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest -AfterSwapBeforeCleanupHook {
                throw 'Simulated swap failure'
            } -BeforeRestoreHook {
                param($bDir, $tDir)
                [void]$tDir
                Remove-Item -LiteralPath (Join-Path $bDir 'Vergil.Core.dll') -Force
            }
        } 'rollback could NOT be verified'
        Assert-True ($errMsg -notmatch 'was restored and verified') 'Incomplete restored installation must NOT report verified rollback.'
        Assert-True (Test-Path -LiteralPath (Join-Path $state 'transaction.json') -PathType Leaf) 'Journal must remain preserved when rollback fails completeness check.'
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase '011E-R1 R2.1 Equivalent recovery across installer and uninstaller for interrupted upgrade, interrupted uninstall, missing target+backup, intact target without backup, and committed incomplete target' {
    # A. Interrupted upgrade recovered through UNINSTALLER & interrupted uninstall recovered through BOTH installer and uninstaller
    foreach ($scenario in @('UpgradeRecoveredByUninstaller', 'UninstallRecoveredByInstaller', 'UninstallRecoveredByUninstaller')) {
        $root = New-DisposableRoot
        try {
            $pf    = Join-Path $root 'ProgramFiles'
            $start = Join-Path $root 'StartMenu'
            $state = Join-Path $root 'ProgramData\VERGIL\deployment'
            $pkgV1 = Join-Path $root 'pkg-v1'
            $pkgV2 = Join-Path $root 'pkg-v2'
            [void][System.IO.Directory]::CreateDirectory($pf)
            [void][System.IO.Directory]::CreateDirectory($start)
            [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')
            [void](New-MockReleasePackage -PackageDir $pkgV2 -Version '0.1.0-alpha' -MarkerContent 'v2')

            [void](Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest)

            if ($scenario -eq 'UpgradeRecoveredByUninstaller') {
                [void](Assert-Throws { Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -InterruptAfterPhase 'TargetMovedToBackup' -SkipAclHardeningForUnprivilegedTest } 'SIMULATED_INTERRUPTION_AFTER_PHASE:TargetMovedToBackup')
                $rec = Invoke-VergilUninstallDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest
            } elseif ($scenario -eq 'UninstallRecoveredByInstaller') {
                [void](Assert-Throws { Invoke-VergilSafeUninstall -ProgramFilesDir $pf -StartMenuProgramsDir $start -RunRegistryPath '' -DeploymentStateDir $state -InterruptAfterPhase 'TargetMovedToBackup' -SkipAclCheckForUnprivilegedTest } 'SIMULATED_INTERRUPTION_AFTER_PHASE:TargetMovedToBackup')
                $rec = Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest
            } else {
                [void](Assert-Throws { Invoke-VergilSafeUninstall -ProgramFilesDir $pf -StartMenuProgramsDir $start -RunRegistryPath '' -DeploymentStateDir $state -InterruptAfterPhase 'TargetMovedToBackup' -SkipAclCheckForUnprivilegedTest } 'SIMULATED_INTERRUPTION_AFTER_PHASE:TargetMovedToBackup')
                $rec = Invoke-VergilUninstallDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest
            }

            Assert-True ($rec.Recovered -and $rec.Action -eq 'RestoredPreviousInstallation') "Expected RestoredPreviousInstallation for $scenario."
            Assert-True ((Get-Content -LiteralPath (Join-Path $pf 'VERGIL\Vergil.Desktop.exe') -Raw).Trim() -eq 'DESKTOP-v1') "Expected restored v1 for $scenario."
            Assert-True (-not (Test-Path -LiteralPath (Join-Path $state 'transaction.json'))) "Journal should be cleared after $scenario."
        } finally {
            Remove-DisposableRoot $root
        }
    }

    # B. Previous installation recorded but BOTH target and backup missing -> indeterminate, journal preserved in BOTH installer and uninstaller!
    $root = New-DisposableRoot
    try {
        $pf    = Join-Path $root 'ProgramFiles'
        $start = Join-Path $root 'StartMenu'
        $state = Join-Path $root 'ProgramData\VERGIL\deployment'
        $pkgV1 = Join-Path $root 'pkg-v1'
        $pkgV2 = Join-Path $root 'pkg-v2'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($start)
        [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')
        [void](New-MockReleasePackage -PackageDir $pkgV2 -Version '0.1.0-alpha' -MarkerContent 'v2')

        [void](Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest)
        [void](Assert-Throws { Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -InterruptAfterPhase 'TargetMovedToBackup' -SkipAclHardeningForUnprivilegedTest } 'TargetMovedToBackup')

        $tx = Get-Content -LiteralPath (Join-Path $state 'transaction.json') -Raw | ConvertFrom-Json
        Remove-Item -LiteralPath $tx.backupDir -Recurse -Force

        [void](Assert-Throws { Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'Indeterminate recovery state')
        Assert-True (Test-Path -LiteralPath (Join-Path $state 'transaction.json') -PathType Leaf) 'Installer recovery must preserve journal on indeterminate missing target+backup.'
        [void](Assert-Throws { Invoke-VergilUninstallDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'Indeterminate recovery state')
        Assert-True (Test-Path -LiteralPath (Join-Path $state 'transaction.json') -PathType Leaf) 'Uninstaller recovery must preserve journal on indeterminate missing target+backup.'
    } finally {
        Remove-DisposableRoot $root
    }

    # C. Backup absent while valid previous target remains (MovingTargetToBackup) -> verified in BOTH scripts; incomplete target rejected!
    $root = New-DisposableRoot
    try {
        $pf    = Join-Path $root 'ProgramFiles'
        $start = Join-Path $root 'StartMenu'
        $state = Join-Path $root 'ProgramData\VERGIL\deployment'
        $pkgV1 = Join-Path $root 'pkg-v1'
        $pkgV2 = Join-Path $root 'pkg-v2'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($start)
        [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')
        [void](New-MockReleasePackage -PackageDir $pkgV2 -Version '0.1.0-alpha' -MarkerContent 'v2')

        [void](Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest)
        [void](Assert-Throws { Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -InterruptAfterPhase 'MovingTargetToBackup' -SkipAclHardeningForUnprivilegedTest } 'MovingTargetToBackup')

        $recUninst = Invoke-VergilUninstallDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest
        Assert-True ($recUninst.Recovered -and $recUninst.Action -eq 'VerifiedIntactPreviousInstallation') 'Uninstaller recovery should verify intact target when backup is absent.'
        Assert-True ((Get-Content -LiteralPath (Join-Path $pf 'VERGIL\Vergil.Desktop.exe') -Raw).Trim() -eq 'DESKTOP-v1') 'Intact v1 should remain.'
    } finally {
        Remove-DisposableRoot $root
    }

    # D. Committed upgrade with missing or incomplete target and recoverable backup -> backup MUST NOT be deleted, journal preserved!
    $root = New-DisposableRoot
    try {
        $pf    = Join-Path $root 'ProgramFiles'
        $start = Join-Path $root 'StartMenu'
        $state = Join-Path $root 'ProgramData\VERGIL\deployment'
        $pkgV1 = Join-Path $root 'pkg-v1'
        $pkgV2 = Join-Path $root 'pkg-v2'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($start)
        [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')
        [void](New-MockReleasePackage -PackageDir $pkgV2 -Version '0.1.0-alpha' -MarkerContent 'v2')

        [void](Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest)
        [void](Assert-Throws { Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -InterruptAfterPhase 'Committed' -SkipAclHardeningForUnprivilegedTest } 'Committed')
        $tx = Get-Content -LiteralPath (Join-Path $state 'transaction.json') -Raw | ConvertFrom-Json

        # Make committed target incomplete (delete Vergil.Core.dll) -> BOTH installer and uninstaller MUST refuse and keep backup!
        Remove-Item -LiteralPath (Join-Path $pf 'VERGIL\Vergil.Core.dll') -Force
        [void](Assert-Throws { Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'incomplete VERGIL installation')
        Assert-True (Test-Path -LiteralPath $tx.backupDir -PathType Container) 'Recoverable backup must be preserved when committed target is incomplete.'
        Assert-True (Test-Path -LiteralPath (Join-Path $state 'transaction.json') -PathType Leaf) 'Journal must remain preserved.'

        [void](Assert-Throws { Invoke-VergilUninstallDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'incomplete VERGIL installation')
        Assert-True (Test-Path -LiteralPath $tx.backupDir -PathType Container) 'Uninstaller recovery must preserve backup when committed target is incomplete.'

        # Remove committed target entirely -> BOTH refuse and keep backup!
        Remove-Item -LiteralPath (Join-Path $pf 'VERGIL') -Recurse -Force
        [void](Assert-Throws { Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'Indeterminate recovery state')
        [void](Assert-Throws { Invoke-VergilUninstallDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'Indeterminate recovery state')
        Assert-True (Test-Path -LiteralPath $tx.backupDir -PathType Container) 'Recoverable backup must be preserved when committed target is missing.'
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase '011E-R1 R2.2 Transient dir unexpected content refusal, partial post-commit backup cleanup recovery, and commit journal-write failure rollback' {
    # A. Unexpected file inside transient stageDir -> refused by BOTH installer and uninstaller, file and journal preserved!
    $root = New-DisposableRoot
    try {
        $pf    = Join-Path $root 'ProgramFiles'
        $start = Join-Path $root 'StartMenu'
        $state = Join-Path $root 'ProgramData\VERGIL\deployment'
        $pkgV1 = Join-Path $root 'pkg-v1'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($start)
        [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')

        [void](Assert-Throws { Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -InterruptAfterPhase 'Staged' -SkipAclHardeningForUnprivilegedTest } 'Staged')
        $tx = Get-Content -LiteralPath (Join-Path $state 'transaction.json') -Raw | ConvertFrom-Json
        $strayInStage = Join-Path $tx.stageDir 'unexpected-user-file.txt'
        Set-Content -LiteralPath $strayInStage -Value 'KEEP' -Encoding UTF8

        [void](Assert-Throws { Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'unexpected non-VERGIL file')
        [void](Assert-Throws { Invoke-VergilUninstallDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'unexpected non-VERGIL file')
        Assert-True (Test-Path -LiteralPath $strayInStage -PathType Leaf) 'Unexpected content in stageDir must be preserved.'
        Assert-True (Test-Path -LiteralPath (Join-Path $state 'transaction.json') -PathType Leaf) 'Journal must remain unresolved.'
    } finally {
        Remove-DisposableRoot $root
    }

    # B. Partial post-commit backup cleanup (inventory + DLL already deleted mid-cleanup) recovers safely via durable backup-inventory sidecar!
    foreach ($recoverVia in @('Installer', 'Uninstaller')) {
        $root = New-DisposableRoot
        try {
            $pf    = Join-Path $root 'ProgramFiles'
            $start = Join-Path $root 'StartMenu'
            $state = Join-Path $root 'ProgramData\VERGIL\deployment'
            $pkgV1 = Join-Path $root 'pkg-v1'
            $pkgV2 = Join-Path $root 'pkg-v2'
            [void][System.IO.Directory]::CreateDirectory($pf)
            [void][System.IO.Directory]::CreateDirectory($start)
            [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')
            [void](New-MockReleasePackage -PackageDir $pkgV2 -Version '0.1.0-alpha' -MarkerContent 'v2')

            [void](Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest)
            $res = Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest -FailOnBackupCleanup
            Assert-True ($res.Committed -and (-not $res.BackupCleanupSucceeded)) 'Expected pending backup cleanup.'

            # Simulate interrupted recursive deletion: remove backup's own inventory AND Vergil.Core.dll!
            Remove-Item -LiteralPath (Join-Path $res.PendingBackupDir 'vergil-install-inventory.json') -Force
            Remove-Item -LiteralPath (Join-Path $res.PendingBackupDir 'Vergil.Core.dll') -Force

            # If an unexpected file is present in the partially deleted backup, recovery MUST still refuse!
            $strayInBackup = Join-Path $res.PendingBackupDir 'foreign.txt'
            Set-Content -LiteralPath $strayInBackup -Value 'KEEP' -Encoding UTF8
            [void](Assert-Throws { Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'unexpected non-VERGIL file')
            Assert-True (Test-Path -LiteralPath $strayInBackup -PathType Leaf) 'Foreign file in partially cleaned backup must be preserved.'
            Remove-Item -LiteralPath $strayInBackup -Force

            # Once only verified owned residual files remain, recovery completes cleanly via external backup-inventory sidecar!
            $rec = if ($recoverVia -eq 'Installer') {
                Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest
            } else {
                Invoke-VergilUninstallDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest
            }
            Assert-True ($rec.Recovered -and $rec.Action -eq 'CompletedCommittedCleanup') "Partial backup cleanup recovery via $recoverVia should succeed."
            Assert-True (-not (Test-Path -LiteralPath $res.PendingBackupDir)) "Pending backup dir should be removed via $recoverVia."
            Assert-True ((Get-Content -LiteralPath (Join-Path $pf 'VERGIL\Vergil.Desktop.exe') -Raw).Trim() -eq 'DESKTOP-v2') 'Committed v2 must stay intact.'
        } finally {
            Remove-DisposableRoot $root
        }
    }

    # C. Journal-write failure at commitment boundary -> rolls back cleanly, never records contradictory committed state!
    $root = New-DisposableRoot
    try {
        $pf    = Join-Path $root 'ProgramFiles'
        $start = Join-Path $root 'StartMenu'
        $state = Join-Path $root 'ProgramData\VERGIL\deployment'
        $pkgV1 = Join-Path $root 'pkg-v1'
        $pkgV2 = Join-Path $root 'pkg-v2'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($start)
        [void](New-MockReleasePackage -PackageDir $pkgV1 -Version '0.1.0-alpha' -MarkerContent 'v1')
        [void](New-MockReleasePackage -PackageDir $pkgV2 -Version '0.1.0-alpha' -MarkerContent 'v2')

        [void](Invoke-VergilStagedInstall -PackageRoot $pkgV1 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest)

        # Upgrade commit-write failure rolls back to verified v1 cleanly
        [void](Assert-Throws {
            Invoke-VergilStagedInstall -PackageRoot $pkgV2 -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest -BeforeCommitWriteHook {
                throw 'Simulated commit journal write I/O error'
            }
        } 'restored and verified')
        Assert-True ((Get-Content -LiteralPath (Join-Path $pf 'VERGIL\Vergil.Desktop.exe') -Raw).Trim() -eq 'DESKTOP-v1') 'Commit-write failure must restore v1.'
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $state 'transaction.json'))) 'Clean rollback should clear journal.'

        # Uninstall commit-write failure restores verified v1 cleanly
        [void](Assert-Throws {
            Invoke-VergilSafeUninstall -ProgramFilesDir $pf -StartMenuProgramsDir $start -RunRegistryPath '' -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest -BeforeCommitWriteHook {
                throw 'Simulated uninstall commit journal write I/O error'
            }
        } 'restored and verified')
        Assert-True ((Get-Content -LiteralPath (Join-Path $pf 'VERGIL\Vergil.Desktop.exe') -Raw).Trim() -eq 'DESKTOP-v1') 'Uninstall commit-write failure must restore v1.'
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase '011E-R1 R3 Frontend lockfile dependency restoration (npm ci) and pre-finalization source revision revalidation' {
    $root = New-DisposableRoot
    try {
        # A. Frontend release build requires package-lock.json and strictly invokes npm ci before npm run build
        $fakeRepo = Join-Path $root 'fe-repo'
        $feDir = Join-Path $fakeRepo 'src\vergil-ui'
        $wwwrootDir = Join-Path $fakeRepo 'src\Vergil.Desktop\wwwroot'
        [void][System.IO.Directory]::CreateDirectory($feDir)
        [void][System.IO.Directory]::CreateDirectory($wwwrootDir)
        Set-Content -LiteralPath (Join-Path $feDir 'package.json') -Value '{"name":"vergil-ui","version":"0.1.0-alpha"}' -Encoding UTF8

        # Missing lockfile -> rejected even if stale wwwroot exists
        Set-Content -LiteralPath (Join-Path $wwwrootDir 'index.html') -Value 'stale' -Encoding UTF8
        [void](Assert-Throws { Invoke-VergilFrontendReleaseBuild -RepoRoot $fakeRepo -BuildStartedUtc ([DateTime]::UtcNow) } 'package-lock\.json not found')

        Set-Content -LiteralPath (Join-Path $feDir 'package-lock.json') -Value '{"name":"vergil-ui","version":"0.1.0-alpha","lockfileVersion":3}' -Encoding UTF8

        # Failed npm ci prevents npm run build and aborts (never accepts stale node_modules)
        $invokedOnFail = New-Object 'System.Collections.Generic.List[string]'
        [void](Assert-Throws {
            Invoke-VergilFrontendReleaseBuild -RepoRoot $fakeRepo -BuildStartedUtc ([DateTime]::UtcNow) -NpmCommandRunner {
                param($npmArgs, $workDir)
                [void]$workDir
                $cmd = ($npmArgs -join ' ')
                $invokedOnFail.Add($cmd)
                if ($cmd -eq 'ci') { return 1 }
                return 0
            }
        } 'npm ci.*failed')
        Assert-True ($invokedOnFail.Count -eq 1 -and $invokedOnFail[0] -eq 'ci') 'Failed npm ci must prevent npm run build from running.'

        # Successful npm ci followed by npm run build succeeds and enforces exact call ordering
        $invokedOnOk = New-Object 'System.Collections.Generic.List[string]'
        $buildStart = [DateTime]::UtcNow
        $feRes = Invoke-VergilFrontendReleaseBuild -RepoRoot $fakeRepo -BuildStartedUtc $buildStart -NpmCommandRunner {
            param($npmArgs, $workDir)
            [void]$workDir
            $cmd = ($npmArgs -join ' ')
            $invokedOnOk.Add($cmd)
            if ($cmd -eq 'run build') {
                [void][System.IO.Directory]::CreateDirectory($wwwrootDir)
                Set-Content -LiteralPath (Join-Path $wwwrootDir 'index.html') -Value '<html>fresh</html>' -Encoding UTF8
            }
            return 0
        }
        Assert-True ($invokedOnOk.Count -eq 2 -and $invokedOnOk[0] -eq 'ci' -and $invokedOnOk[1] -eq 'run build') 'Expected strict npm ci then npm run build ordering.'
        Assert-True ($feRes.DependenciesRestoredFromLockfile -and ($feRes.LockfileSha256 -match '^[0-9a-f]{64}$')) 'Expected verified lockfile restoration result.'

        # B. Source revision changed or newly dirty working tree during packaging -> rejected before finalization!
        $gitRepo = Join-Path $root 'rev-repo'
        foreach ($relDir in @('src\Vergil.Core', 'src\Vergil.Infrastructure', 'src\Vergil.Elevated', 'src\Vergil.Desktop', 'src\vergil-ui')) {
            [void][System.IO.Directory]::CreateDirectory((Join-Path $gitRepo $relDir))
        }
        foreach ($proj in @('src\Vergil.Core\Vergil.Core.csproj', 'src\Vergil.Infrastructure\Vergil.Infrastructure.csproj', 'src\Vergil.Elevated\Vergil.Elevated.csproj', 'src\Vergil.Desktop\Vergil.Desktop.csproj')) {
            Set-Content -LiteralPath (Join-Path $gitRepo $proj) -Value '<Project><PropertyGroup><Version>0.1.0-alpha</Version></PropertyGroup></Project>' -Encoding UTF8
        }
        Set-Content -LiteralPath (Join-Path $gitRepo 'src\vergil-ui\package.json') -Value '{"name":"vergil-ui","version":"0.1.0-alpha"}' -Encoding UTF8
        Set-Content -LiteralPath (Join-Path $gitRepo 'src\vergil-ui\package-lock.json') -Value '{"name":"vergil-ui","version":"0.1.0-alpha","packages":{"":{"version":"0.1.0-alpha"}}}' -Encoding UTF8

        & git -C $gitRepo init -q | Out-Null
        & git -C $gitRepo config user.email 'test@vergil.local'
        & git -C $gitRepo config user.name 'VERGIL Test'
        & git -C $gitRepo add -A
        & git -C $gitRepo commit -q -m 'base'
        $initialGit = Assert-VergilCleanGitRevision -RepoRoot $gitRepo

        # Clean unchanged revision passes
        $rechecked = Assert-VergilReleaseRevisionUnchanged -RepoRoot $gitRepo -ExpectedCommitSha $initialGit.CommitSha -ExpectedVersion '0.1.0-alpha'
        Assert-True ($rechecked.CommitSha -eq $initialGit.CommitSha) 'Unchanged clean revision should pass.'

        # Newly dirty untracked file rejected
        $newDirty = Join-Path $gitRepo 'untracked-mid-build.txt'
        Set-Content -LiteralPath $newDirty -Value 'dirty' -Encoding UTF8
        [void](Assert-Throws { Assert-VergilReleaseRevisionUnchanged -RepoRoot $gitRepo -ExpectedCommitSha $initialGit.CommitSha -ExpectedVersion '0.1.0-alpha' } 'dirty')

        # Committing that file changes HEAD -> rejected as changed source revision!
        & git -C $gitRepo add untracked-mid-build.txt
        & git -C $gitRepo commit -q -m 'mid-build commit'
        [void](Assert-Throws { Assert-VergilReleaseRevisionUnchanged -RepoRoot $gitRepo -ExpectedCommitSha $initialGit.CommitSha -ExpectedVersion '0.1.0-alpha' } 'source revision changed')
    } finally {
        Remove-DisposableRoot $root
    }
}

# ==============================================================================
# TASK 011E-R2: R1 (Native Process Output/Exit-Code Isolation) & R2 (Transaction-Bound Identity)
# ==============================================================================

Invoke-TestCase '013F Transactional shell changes restore owned state and preserve account and conflicts' {
    # Substitute only registry access and account identity. Shortcuts are real disposable .lnk files.
    function Get-VergilShellAccount { $script:testShellAccount }
    function Get-VergilRunValue { $script:testRun }
    function Set-VergilRunValue { param($Value) $script:testRun = $Value }
    $root = New-DisposableRoot
    try {
        $pf = Join-Path $root 'pf'
        $state = Join-Path $root 'state'
        $menu = Join-Path $root 'menu'
        $pkg = Join-Path $root 'pkg'
        $lnk = Join-Path $menu 'VERGIL.lnk'
        [void][IO.Directory]::CreateDirectory($pf)
        [void][IO.Directory]::CreateDirectory($menu)
        [void](New-MockReleasePackage $pkg)
        $install = @{ProgramFilesDir=$pf;DeploymentStateDir=$state;StartMenuProgramsDir=$menu;SkipAclHardeningForUnprivilegedTest=$true;PackageRoot=$pkg}
        $remove = @{ProgramFilesDir=$pf;DeploymentStateDir=$state;StartMenuProgramsDir=$menu;SkipAclCheckForUnprivilegedTest=$true}
        $script:testShellAccount = 'fixture-account-A'
        $script:testRun = $null
        [void](Assert-Throws { Invoke-VergilStagedInstall @install -InterruptAfterPhase ShortcutChanged } 'SIMULATED_INTERRUPTION')
        Assert-True (Test-Path $lnk) 'Expected fresh shortcut before rollback.'
        [void](Invoke-VergilUninstallDeploymentRecovery $pf $state -SkipAclCheckForUnprivilegedTest)
        Assert-True (!(Test-Path $lnk)) 'Fresh shortcut survived rollback.'
        [void](Invoke-VergilStagedInstall @install)
        $exe = Join-Path $pf 'VERGIL\Vergil.Desktop.exe'
        $wsh = New-Object -ComObject WScript.Shell
        $link = $wsh.CreateShortcut($lnk)
        $link.Description = 'Previously owned shortcut'
        $link.Save()
        $prior = (Get-FileHash $lnk).Hash
        [void](Assert-Throws { Invoke-VergilStagedInstall @install -BeforeCommitWriteHook { throw 'commit failure' } } 'restored and verified')
        Assert-True ((Get-FileHash $lnk).Hash -eq $prior) 'Upgrade rollback lost original shortcut bytes.'
        $priorBytes = [IO.File]::ReadAllBytes($lnk)
        [void](Assert-Throws { Invoke-VergilStagedInstall @install -BeforeCommitWriteHook {
            New-ShortcutFile $lnk (Join-Path $root 'unrelated.exe')
        } } 'rollback could NOT be verified')
        Assert-True ($wsh.CreateShortcut($lnk).TargetPath -eq (Join-Path $root 'unrelated.exe')) 'Conflicting shortcut overwritten.'
        Assert-True (Test-Path (Join-Path $state 'transaction.json')) 'Lost conflicting shortcut transaction.'
        [IO.File]::WriteAllBytes($lnk,$priorBytes)
        [void](Invoke-VergilDeploymentRecovery $pf $state -SkipAclHardeningForUnprivilegedTest)
        foreach ($phase in @('ShortcutChanged','StartupChanged')) {
            $script:testRun = @{kind='String';value=('"'+$exe+'"')}
            [void](Assert-Throws { Invoke-VergilSafeUninstall @remove -InterruptAfterPhase $phase } 'SIMULATED_INTERRUPTION')
            Assert-True (!(Test-Path $lnk)) 'Uninstall failed to remove shortcut.'
            if ($phase -eq 'StartupChanged') {
                Assert-True ($null -eq $script:testRun) 'Owned Run value was not removed.'
                $script:testShellAccount = 'fixture-account-B'
                [void](Assert-Throws { Invoke-VergilDeploymentRecovery $pf $state -SkipAclHardeningForUnprivilegedTest } 'originating account')
                Assert-True ($null -eq $script:testRun) 'Recovery restored startup to wrong account.'
                $script:testShellAccount = 'fixture-account-A'
                $script:testRun = @{kind='String';value='unrelated.exe'}
                [void](Assert-Throws { Invoke-VergilUninstallDeploymentRecovery $pf $state -SkipAclCheckForUnprivilegedTest } 'changed')
                Assert-True ($script:testRun.value -eq 'unrelated.exe') 'Conflicting Run entry overwritten.'
                $script:testRun = $null
            }
            [void](Invoke-VergilUninstallDeploymentRecovery $pf $state -SkipAclCheckForUnprivilegedTest)
            Assert-True ((Get-FileHash $lnk).Hash -eq $prior) 'Uninstall rollback lost shortcut.'
            Assert-True ($script:testRun.value -eq ('"'+$exe+'"')) 'Uninstall rollback lost opted-in startup.'
            $again = Invoke-VergilDeploymentRecovery $pf $state -SkipAclHardeningForUnprivilegedTest
            Assert-True (!$again.RecoveryNeeded) 'Repeated recovery performed work.'
        }
        foreach ($value in @($null,'unrelated.exe')) {
            $script:testRun = if ($value) { @{kind='String';value=$value} }
            [void](Assert-Throws { Invoke-VergilSafeUninstall @remove -BeforeCommitWriteHook { throw 'commit failure' } } 'restored and verified')
            if ($value) { Assert-True ($script:testRun.value -eq $value) 'Unrelated startup modified.' }
            else { Assert-True ($null -eq $script:testRun) 'Startup preference invented.' }
        }
        $script:testRun = @{kind='String';value=('"'+$exe+'"')}
        $result = Invoke-VergilSafeUninstall @remove
        Assert-True ($result.Committed -and $result.RemovedStartup -and $result.RemovedShortcut -and !(Test-Path $lnk) -and $null -eq $script:testRun) 'Normal uninstall shell state mismatch.'
    } finally { Remove-DisposableRoot $root }
}

Invoke-TestCase '013F-R1 Shortcut write prefixes recover through both deployment entry points' {
    $root = New-DisposableRoot
    try {
        $pf = Join-Path $root 'pf'
        $state = Join-Path $root 'state'
        $menu = Join-Path $root 'menu'
        $pkg = Join-Path $root 'pkg'
        $lnk = Join-Path $menu 'VERGIL.lnk'
        $neighbor = Join-Path $menu 'other.lnk'
        [void][IO.Directory]::CreateDirectory($pf)
        [void][IO.Directory]::CreateDirectory($menu)
        [void](New-MockReleasePackage $pkg)
        New-ShortcutFile $neighbor (Join-Path $root 'other.exe')
        $neighborHash = (Get-FileHash $neighbor).Hash
        $install = @{ProgramFilesDir=$pf;DeploymentStateDir=$state;StartMenuProgramsDir=$menu;SkipAclHardeningForUnprivilegedTest=$true;PackageRoot=$pkg}
        $remove = @{ProgramFilesDir=$pf;DeploymentStateDir=$state;StartMenuProgramsDir=$menu;SkipAclCheckForUnprivilegedTest=$true;RunRegistryPath=''}
        foreach ($engine in @('installer','uninstaller')) {
            $recover = {
                if ($engine -eq 'installer') { Invoke-VergilDeploymentRecovery $pf $state -SkipAclHardeningForUnprivilegedTest }
                else { Invoke-VergilUninstallDeploymentRecovery $pf $state -SkipAclCheckForUnprivilegedTest }
            }
            foreach ($stateOfWrite in @('absent','empty','partial','complete')) {
                [void](Assert-Throws { Invoke-VergilStagedInstall @install -InterruptAfterPhase ShortcutChanged } 'SIMULATED_INTERRUPTION')
                $journal = Join-Path $state 'transaction.json'
                $tx = Get-Content $journal -Raw | ConvertFrom-Json
                $bytes = [IO.File]::ReadAllBytes($lnk)
                Assert-True ([Convert]::ToBase64String($bytes) -ceq $tx.shell.after) 'Published shortcut differs from journal.'
                [IO.File]::Delete($lnk)
                $scratch = Join-Path $menu "VERGIL.$($tx.transactionId).lnk"
                if ($stateOfWrite -ne 'absent') {
                    $count = switch ($stateOfWrite) { empty {0} partial {17} complete {$bytes.Length} }
                    $stream = [IO.File]::Open($scratch,'CreateNew','Write','None')
                    try { $stream.Write($bytes,0,$count); $stream.Flush($true) } finally { $stream.Dispose() }
                }
                if ($stateOfWrite -eq 'partial') {
                    $bytes[0] = $bytes[0] -bxor 255
                    [IO.File]::WriteAllBytes($scratch,$bytes[0..16])
                    [void](Assert-Throws $recover 'scratch')
                    Assert-True ((Test-Path $journal) -and ([IO.File]::ReadAllBytes($scratch)[0] -eq $bytes[0]) -and !(Test-Path $lnk)) 'Contradictory scratch or journal lost.'
                    $bytes[0] = $bytes[0] -bxor 255
                    [IO.File]::WriteAllBytes($scratch,$bytes[0..16])
                }
                [void](& $recover)
                Assert-True (!(Test-Path $lnk) -and !(Test-Path $scratch) -and !(Test-Path $journal) -and !(Test-Path (Join-Path $pf 'VERGIL'))) 'Fresh install rollback incomplete.'
                Assert-True (!(& $recover).RecoveryNeeded) 'Repeated recovery performed work.'
            }
            # Reconstruct a write interrupted while rollback was restoring the original shortcut.
            [void](Invoke-VergilStagedInstall @install)
            $original = [IO.File]::ReadAllBytes($lnk)
            [void](Assert-Throws { Invoke-VergilSafeUninstall @remove -InterruptAfterPhase ShortcutChanged } 'SIMULATED_INTERRUPTION')
            $tx = Get-Content $journal -Raw | ConvertFrom-Json
            $scratch = Join-Path $menu "VERGIL.$($tx.transactionId).lnk"
            [IO.File]::WriteAllBytes($scratch,$original[0..16])
            [void](& $recover)
            Assert-True ([Convert]::ToBase64String([IO.File]::ReadAllBytes($lnk)) -ceq [Convert]::ToBase64String($original)) 'Restored shortcut bytes differ.'
            Assert-True (!(Test-Path $scratch) -and !(& $recover).RecoveryNeeded) 'Restoration left pending work.'
            $result = Invoke-VergilSafeUninstall @remove
            Assert-True ($result.Committed -and $result.RemovedShortcut -and !(Test-Path $lnk)) 'Ordinary shortcut removal failed.'
        }
        Assert-True ((Get-FileHash $neighbor).Hash -eq $neighborHash) 'Unrelated shortcut changed.'
    } finally { Remove-DisposableRoot $root }
}

# Production security and transaction paths. Only known-folder resolution points
# at the fixture. An explicit selection must fail if prerequisites are missing.
if ($CasePattern -ne '*' -or (Test-VergilIsAdministrator)) {
    Invoke-TestCase '014D-F01 Strict NTFS shortcut publication and journal recovery' {
        if (!(Test-VergilIsAdministrator)) { throw 'Elevated Windows administrator token required for trusted NTFS owner.' }
        $root = New-DisposableRoot
        try {
            Assert-True ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($root)).DriveFormat -eq 'NTFS') 'NTFS temp volume required.'
            $pf = Join-Path $root 'pf'
            $state = Join-Path $root 'deployment-state\deployment'
            $menu = Join-Path $root 'menu'
            $pkg = Join-Path $root 'pkg'
            $target = Join-Path $pf 'VERGIL'
            $exe = Join-Path $target 'Vergil.Desktop.exe'
            $path = Join-Path $menu 'VERGIL.lnk'
            $journal = Join-Path $state 'transaction.json'
            $fixturePrograms = $menu
            function Get-VergilFixedSystemPaths { @{StartMenuPrograms=$fixturePrograms} }
            function Get-VergilUninstallFixedPaths { @{StartMenuPrograms=$fixturePrograms} }
            [void][IO.Directory]::CreateDirectory($pf)
            [void][IO.Directory]::CreateDirectory($menu)
            $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
            $acl = [Security.AccessControl.DirectorySecurity]::new()
            $acl.SetSecurityDescriptorSddlForm("O:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OIIO;0x00010040;;;$sid)")
            Set-Acl -LiteralPath $menu -AclObject $acl
            $menuSddl = (Get-Acl -LiteralPath $menu).Sddl
            $probe = Join-Path $menu 'control.lnk'
            [IO.File]::WriteAllBytes($probe, [byte[]]@())
            $probeAcl = Get-Acl -LiteralPath $probe
            $probeAcl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
            Set-Acl -LiteralPath $probe -AclObject $probeAcl
            $probeAcl = Get-Acl -LiteralPath $probe
            Assert-True (!$probeAcl.AreAccessRulesProtected) 'Control did not inherit.'
            [void](Assert-Throws { Test-VergilStrictAclAndOwnership $probe $false } "forbidden rights 0x00010040")
            [void](New-MockReleasePackage $pkg)
            $install = @{ProgramFilesDir=$pf; DeploymentStateDir=$state; StartMenuProgramsDir=$menu; PackageRoot=$pkg}
            $remove = @{ProgramFilesDir=$pf; DeploymentStateDir=$state; StartMenuProgramsDir=$menu; RunRegistryPath=''}

            function Assert-ShortcutDescriptor([string]$File) {
                Test-VergilStrictAclAndOwnership $File $false
                Test-VergilUninstallStrictAclAndOwnership $File $false
                $actual = Get-Acl -LiteralPath $File
                Assert-True ($actual.AreAccessRulesProtected -and $actual.GetOwner([Security.Principal.SecurityIdentifier]).Value -eq 'S-1-5-32-544') 'Expected protected administrator-owned shortcut.'
                $rules = $actual.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])
                Assert-True ($rules.Count -eq 3) 'Unexpected shortcut ACE count.'
                foreach ($principal in @('S-1-5-32-544','S-1-5-18','S-1-5-32-545')) {
                    $rule = @($rules | Where-Object { $_.IdentityReference.Value -eq $principal })
                    $rights = if ($principal -eq 'S-1-5-32-545') { 0x1200a9 } else { 0x1f01ff }
                    Assert-True ($rule.Count -eq 1 -and !$rule[0].IsInherited -and $rule[0].AccessControlType -eq 'Allow' -and [int]$rule[0].FileSystemRights -eq $rights) "Unexpected shortcut ACE for $principal."
                }
            }

            foreach ($phase in @('ShortcutCreated','ShortcutPrepared','ShortcutChanged')) {
                [void](Assert-Throws { Invoke-VergilStagedInstall @install -InterruptAfterPhase $phase } "SIMULATED_INTERRUPTION_AFTER_PHASE:$phase")
                $tx = Get-Content -LiteralPath $journal -Raw | ConvertFrom-Json
                $scratch = Join-Path $menu "VERGIL.$($tx.transactionId).lnk"
                Assert-True ($tx.shellStarted -and !$tx.committed -and $tx.phase -eq 'StageMovedToTarget') 'Unexpected interruption journal.'
                $published = $phase -eq 'ShortcutChanged'
                Assert-True ((Test-Path $path) -eq $published -and (Test-Path $scratch) -ne $published) 'Unexpected rename state.'
                $artifact = if ($published) { $path } else { $scratch }
                Assert-ShortcutDescriptor $artifact
                $expected = if ($phase -eq 'ShortcutCreated') { '' } else { $tx.shell.after }
                Assert-True ([Convert]::ToBase64String([IO.File]::ReadAllBytes($artifact)) -ceq $expected) 'Unexpected shortcut bytes.'
                if ($phase -eq 'ShortcutPrepared') {
                    # Model a process exit with only a journal-confirmed prefix on disk.
                    [IO.File]::WriteAllBytes($scratch, [Convert]::FromBase64String($expected)[0..16])
                    $rec = Invoke-VergilUninstallDeploymentRecovery $pf $state
                } else { $rec = Invoke-VergilDeploymentRecovery $pf $state }
                Assert-True ($rec.Action -eq 'RolledBackIncompleteFreshInstall' -and !(Test-Path $target) -and !(Test-Path $journal) -and !(Test-Path $scratch) -and !(Test-Path $path)) 'Incomplete fresh rollback.'
            }

            [void](Invoke-VergilStagedInstall @install)
            Assert-ShortcutDescriptor $path
            $wsh = New-Object -ComObject WScript.Shell
            $old = $wsh.CreateShortcut($path)
            Assert-True ($old.TargetPath -ieq $exe -and $old.WorkingDirectory -ieq $target -and $old.IconLocation -match 'vergil\.ico,\s*0$' -and $old.Description -like '*0.1.0-alpha*') 'Shortcut properties changed.'
            $icon = Join-Path $target 'Assets\vergil.ico'
            [IO.File]::WriteAllBytes($path, [VergilInstallNative]::CreateShortcutBytes($exe, $target, $icon, 'Previously verified shortcut'))
            # A different, strictly acceptable destination DACL detects ReplaceFile DACL merging.
            $provisionedSddl = (Get-Acl -LiteralPath $path).Sddl
            $oldAcl = Get-Acl -LiteralPath $path
            $oldAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new('S-1-5-11'), 'Read', 'Allow'))
            Set-Acl -LiteralPath $path -AclObject $oldAcl
            Assert-True ((Get-Acl -LiteralPath $path).Sddl -cne $provisionedSddl) 'Replacement control requires a distinct destination DACL.'
            Test-VergilStrictAclAndOwnership $path $false
            $previous = [Convert]::ToBase64String([IO.File]::ReadAllBytes($path))
            # Deny delete sharing on the verified destination. A failed rename
            # must leave its bytes intact and roll back the completed scratch.
            $locked = [IO.File]::Open($path, 'Open', 'Read', 'Read')
            try {
                [void](Assert-Throws { Invoke-VergilStagedInstall @install } 'Shortcut rename failed.*restored and verified')
                Assert-True ([Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) -ceq $previous) 'Failed rename changed canonical bytes.'
                Assert-True (!(Test-Path $journal) -and [IO.Directory]::GetFiles($menu).Count -eq 2 -and (Test-Path $probe)) 'Failed replacement left transaction artifacts.'
            } finally { $locked.Dispose() }
            [void](Assert-Throws { Invoke-VergilStagedInstall @install -InterruptAfterPhase ShortcutChanged } 'SIMULATED_INTERRUPTION')
            Assert-ShortcutDescriptor $path
            $tx = Get-Content -LiteralPath $journal -Raw | ConvertFrom-Json
            Assert-True ($tx.shell.before -ceq $previous -and $tx.shell.after -cne $previous -and [Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) -ceq $tx.shell.after) 'Replacement bytes mismatch.'

            # Same-target edits and unrelated targets must both survive refused recovery.
            foreach ($other in @($exe,(Join-Path $root 'unrelated.exe'))) {
                [IO.File]::WriteAllBytes($path, [VergilInstallNative]::CreateShortcutBytes($other, $target, $icon, 'External change'))
                $hash = (Get-FileHash $path).Hash
                [void](Assert-Throws { Invoke-VergilUninstallDeploymentRecovery $pf $state } 'changed since transaction began|unrelated target')
                Assert-True ((Test-Path $journal) -and (Get-FileHash $path).Hash -eq $hash) 'Recovery consumed conflicting state.'
            }
            [IO.File]::WriteAllBytes($path, [Convert]::FromBase64String($tx.shell.after))
            [void](Invoke-VergilUninstallDeploymentRecovery $pf $state)
            Assert-ShortcutDescriptor $path
            Assert-True ([Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) -ceq $previous -and !(Test-Path $journal)) 'Upgrade rollback failed.'
            [void](Assert-Throws { Invoke-VergilSafeUninstall @remove -InterruptAfterPhase ShortcutChanged } 'SIMULATED_INTERRUPTION')
            Assert-True (!(Test-Path $path)) 'Interrupted uninstall failed to remove shortcut.'
            [void](Invoke-VergilUninstallDeploymentRecovery $pf $state)
            Assert-ShortcutDescriptor $path
            Assert-True ([Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) -ceq $previous -and !(Test-Path $journal)) 'Uninstall rollback failed.'
            [void](Invoke-VergilSafeUninstall @remove)
            Assert-True (!(Test-Path $path) -and !(Test-Path $journal) -and (Get-Acl -LiteralPath $menu).Sddl -ceq $menuSddl) 'Incomplete uninstall or modified parent DACL.'
        } finally { Remove-DisposableRoot $root }
    }
} else { Write-Host 'SKIP [014D-F01] Trusted-owner NTFS acceptance requires an elevated token.' }

Invoke-TestCase '013F Interrupted inventory publication recovers only recorded bytes' {
    foreach ($engine in @('install','uninstall')) {
        foreach ($phase in @('BeforeInventoryCreate','BeforeInventoryRename','Staging')) {
            $root = New-DisposableRoot
            try {
                $pf = Join-Path $root 'pf'
                $state = Join-Path $root 'state'
                $pkg = Join-Path $root 'pkg'
                $menu = Join-Path $root 'menu'
                [void][IO.Directory]::CreateDirectory($pf)
                [void](New-MockReleasePackage $pkg)
                [void](Assert-Throws { Invoke-VergilStagedInstall $pkg $pf $menu -DeploymentStateDir $state -SkipShortcut -SkipAclHardeningForUnprivilegedTest -InterruptAfterPhase $phase } 'SIMULATED_INTERRUPTION')
                $tx = Get-Content (Join-Path $state 'transaction.json') -Raw | ConvertFrom-Json
                $scratch = Join-Path $tx.stageDir "inventory.$($tx.transactionId).tmp"
                Assert-True ((Test-Path $scratch) -eq ($phase -eq 'BeforeInventoryRename')) 'Incorrect inventory interruption boundary.'
                $recover = {
                    if ($engine -eq 'install') { Invoke-VergilDeploymentRecovery $pf $state -SkipAclHardeningForUnprivilegedTest }
                    else { Invoke-VergilUninstallDeploymentRecovery $pf $state -SkipAclCheckForUnprivilegedTest }
                }
                if ($phase -eq 'BeforeInventoryRename') {
                    $bytes = [IO.File]::ReadAllBytes($scratch)
                    Set-Content $scratch 'unexpected content'
                    [void](Assert-Throws $recover 'scratch bytes')
                    Assert-True ((Get-Content $scratch) -eq 'unexpected content') 'Modified scratch file removed.'
                    [IO.File]::WriteAllBytes($scratch,$bytes)
                    $foreign = Join-Path $tx.stageDir 'inventory.unrelated.tmp'
                    Set-Content $foreign 'neighbor'
                    [void](Assert-Throws $recover 'unexpected')
                    Assert-True ((Get-Content $foreign) -eq 'neighbor') 'Unrelated neighbor removed.'
                    Remove-Item -LiteralPath $foreign
                }
                $result = & $recover
                Assert-True ($result.Recovered -and !(Test-Path $tx.stageDir) -and !(Test-Path $tx.targetDir)) 'Incomplete staging recovery.'
                Assert-True (!(& $recover).RecoveryNeeded) 'Repeated inventory recovery performed work.'
            } finally { Remove-DisposableRoot $root }
        }
    }
}

Invoke-TestCase '013F Ordinary commit and rollback refuse a different same-version participant' {
    foreach ($fault in @('live','backup','uninstallBackup')) {
        $root = New-DisposableRoot
        try {
            $pf = Join-Path $root 'pf'
            $state = Join-Path $root 'state'
            $menu = Join-Path $root 'menu'
            $pkg = Join-Path $root 'pkg'
            [void][IO.Directory]::CreateDirectory($pf)
            [void][IO.Directory]::CreateDirectory($menu)
            $install = @{ProgramFilesDir=$pf;DeploymentStateDir=$state;StartMenuProgramsDir=$menu;SkipAclHardeningForUnprivilegedTest=$true;SkipShortcut=$true;PackageRoot=$pkg}
            [void](New-MockReleasePackage $pkg)
            [void](Invoke-VergilStagedInstall @install)
            $substitute = {
                param($live,$backup)
                $dir = if ($fault -eq 'live') { $live } else { $backup }
                $exe = Join-Path $dir 'Vergil.Desktop.exe'
                Set-Content $exe 'different-content'
                $path = Join-Path $dir 'vergil-install-inventory.json'
                $inv = Get-Content $path -Raw | ConvertFrom-Json
                $inv.files.'Vergil.Desktop.exe' = (Get-FileHash $exe).Hash.ToLowerInvariant()
                Set-Content $path ($inv | ConvertTo-Json -Depth 6) -Encoding UTF8
            }
            if ($fault -eq 'uninstallBackup') {
                [void](Assert-Throws { Invoke-VergilSafeUninstall -ProgramFilesDir $pf -DeploymentStateDir $state -StartMenuProgramsDir $menu -RunRegistryPath '' -SkipAclCheckForUnprivilegedTest -BeforeCommitWriteHook $substitute } 'rollback could NOT be verified')
            } else {
                [void](New-MockReleasePackage $pkg -MarkerContent 'v2')
                [void](Assert-Throws { Invoke-VergilStagedInstall @install -BeforeCommitWriteHook $substitute } 'rollback could NOT be verified')
            }
            $tx = Get-Content (Join-Path $state 'transaction.json') -Raw | ConvertFrom-Json
            Assert-True (!$tx.committed) 'Wrong participant committed.'
            $expectedBackup = if ($fault -eq 'live') { 'DESKTOP-v1' } else { 'different-content' }
            Assert-True ((Get-Content (Join-Path $tx.backupDir 'Vergil.Desktop.exe')).Trim() -eq $expectedBackup) 'Backup lost or moved.'
            Assert-True (Test-Path (Join-Path $state "backup-inventory.$($tx.transactionId).json")) 'Backup evidence missing.'
            if ($fault -eq 'uninstallBackup') {
                Assert-True (!(Test-Path $tx.targetDir)) 'Wrong uninstall backup moved to live path.'
            } else {
                $expectedLive = if ($fault -eq 'live') { 'different-content' } else { 'DESKTOP-v2' }
                Assert-True ((Get-Content (Join-Path $tx.targetDir 'Vergil.Desktop.exe')).Trim() -eq $expectedLive) 'Live participant moved.'
            }
        } finally { Remove-DisposableRoot $root }
    }
}

Invoke-TestCase '013F Incomplete or contradictory release rejected before upgrade mutation' {
    $root = New-DisposableRoot
    try {
        $pkg = Join-Path $root 'candidate'
        $pf = Join-Path $root 'pf'
        $state = Join-Path $root 'state'
        $start = Join-Path $root 'menu'
        [void][IO.Directory]::CreateDirectory($pf)
        [void][IO.Directory]::CreateDirectory($start)
        $argsInstall = @{PackageRoot=$pkg; ProgramFilesDir=$pf; DeploymentStateDir=$state; StartMenuProgramsDir=$start; SkipShortcut=$true; SkipAclHardeningForUnprivilegedTest=$true}
        [void](New-MockReleasePackage $pkg)
        [void](Invoke-VergilStagedInstall @argsInstall)
        $inventory = Join-Path $pf 'VERGIL\vergil-install-inventory.json'
        $before = (Get-FileHash $inventory).Hash
        foreach ($fault in @('Desktop\Vergil.Desktop.dll','Desktop\Vergil.Desktop.runtimeconfig.json','Elevated\Vergil.Elevated.deps.json',
                              'version','gitCommit','product','revision','hash')) {
            [void](New-MockReleasePackage $pkg -MarkerContent 'candidate')
            $path = Join-Path $pkg 'RELEASE_PROVENANCE.json'
            $doc = Get-Content $path -Raw | ConvertFrom-Json
            switch ($fault) {
                'version' { $doc.PSObject.Properties.Remove('version') }
                'gitCommit' { $doc.PSObject.Properties.Remove('gitCommit') }
                'product' { $doc.product = 'unrelated' }
                'revision' { $doc.gitCommit = 'f' * 40 }
                'hash' { $doc.components.'Desktop\Vergil.Desktop.dll' = 'f' * 64 }
                default { Remove-Item -LiteralPath (Join-Path $pkg $fault); $doc.components.PSObject.Properties.Remove($fault) }
            }
            Set-Content $path ($doc | ConvertTo-Json -Depth 6) -Encoding UTF8
            [void](New-VergilPackageSha256Manifest $pkg)
            [void](Assert-Throws { Invoke-VergilStagedInstall @argsInstall })
            Assert-True ((Get-FileHash $inventory).Hash -eq $before) "Installation inventory changed after $fault."
            Assert-True ((Get-Content (Join-Path $pf 'VERGIL\Vergil.Desktop.exe') -Raw).Trim() -eq 'DESKTOP-v1') "Installation changed after $fault."
            Assert-True (!(Test-Path (Join-Path $state 'transaction.json'))) "Started transaction for invalid $fault."
        }
    } finally { Remove-DisposableRoot $root }
}

Invoke-TestCase '013F-R1 Artifact cleanup resumes at verified deletion boundaries' {
    $root = New-DisposableRoot
    try {
        $dest = Resolve-VergilSafePackagingDestination $root '0.1.0-alpha'
        $receipt = $dest.DistDir + '.cleanup.json'
        foreach ($boundary in @('payload','provenance','manifest','directory')) {
            $info = New-MockReleasePackage $dest.DistDir
            $withArchive = $boundary -ne 'manifest'
            if ($withArchive) {
                [IO.Compression.ZipFile]::CreateFromDirectory($dest.DistDir,$dest.ZipPath)
                $verified = Test-VergilZipArchiveAgainstManifest $dest.ZipPath $info.ManifestPath
                Write-VergilArchiveSidecarAndProvenance $dest ('0123456789abcdef' * 2 + '01234567') 'main' $verified
            }
            $neighbor = Join-Path $dest.ReleaseBase 'neighbor.txt'
            Set-Content $neighbor 'keep'
            $late = Join-Path $dest.DistDir 'unexpected.txt'
            $interrupt = {
                param($Removed)
                $leaf = [IO.Path]::GetFileName($Removed)
                if ($boundary -eq 'directory' -and $leaf -eq 'SHA256SUMS.txt') { Set-Content $late 'keep'; return }
                if ($boundary -eq 'payload' -or ($boundary -eq 'provenance' -and $leaf -eq 'RELEASE_PROVENANCE.json') -or
                    ($boundary -eq 'manifest' -and $leaf -eq 'SHA256SUMS.txt')) { throw 'Fixture interruption' }
            }
            $pattern = if ($boundary -eq 'directory') { 'unexpected' } else { 'Fixture interruption' }
            [void](Assert-Throws { Remove-VergilVerifiedPackagingArtifacts $dest -AfterRemoval $interrupt } $pattern)
            Assert-True ([IO.Directory]::Exists($dest.DistDir)) 'Lost distribution before terminal cleanup.'
            Assert-True ((Test-Path $receipt) -eq ($boundary -ne 'payload')) 'Wrong receipt publication boundary.'
            Assert-True ((Test-Path $info.ManifestPath) -eq ($boundary -in @('payload','provenance'))) 'Wrong manifest removal boundary.'
            Assert-True ((Test-Path (Join-Path $dest.DistDir 'RELEASE_PROVENANCE.json')) -eq ($boundary -eq 'payload')) 'Wrong provenance removal boundary.'
            if ($boundary -eq 'provenance') {
                $saved = [IO.File]::ReadAllBytes($info.ManifestPath)
                Set-Content $info.ManifestPath 'unrelated bytes'
                [void](Assert-Throws { Remove-VergilVerifiedPackagingArtifacts $dest } 'metadata changed')
                Assert-True ((Get-Content $info.ManifestPath) -eq 'unrelated bytes' -and (Test-Path $receipt)) 'Modified residual metadata lost.'
                [IO.File]::WriteAllBytes($info.ManifestPath,$saved)
                $meta = [IO.File]::ReadAllBytes($dest.CandidateMetaPath)
                $doc = Get-Content $dest.CandidateMetaPath -Raw | ConvertFrom-Json
                $doc.gitCommit = 'f' * 40
                Set-Content $dest.CandidateMetaPath ($doc | ConvertTo-Json)
                [void](Assert-Throws { Remove-VergilVerifiedPackagingArtifacts $dest } 'sidecar|companion')
                Assert-True ((Get-FileHash $dest.ZipPath).Hash -eq $verified.ArchiveSha256 -and (Test-Path $info.ManifestPath)) 'Refused retry discarded verified evidence.'
                [IO.File]::WriteAllBytes($dest.CandidateMetaPath,$meta)
            }
            if ($boundary -eq 'directory') {
                [void](Assert-Throws { Remove-VergilVerifiedPackagingArtifacts $dest } 'unexpected')
                Assert-True ((Get-Content $late) -eq 'keep') 'Unexpected content lost.'
                [IO.File]::Delete($late)
                $originalDir = Join-Path $root 'original'
                [IO.Directory]::Move($dest.DistDir,$originalDir)
                [void][IO.Directory]::CreateDirectory($dest.DistDir)
                [void](Assert-Throws { Remove-VergilVerifiedPackagingArtifacts $dest } 'identity')
                Assert-True ((Test-Path $dest.DistDir) -and (Test-Path $receipt)) 'Unrelated empty directory lost.'
                [IO.Directory]::Delete($dest.DistDir)
                [IO.Directory]::Move($originalDir,$dest.DistDir)
                $savedReceipt = Join-Path $root 'saved-receipt'
                [IO.File]::Move($receipt,$savedReceipt)
                [void](Assert-Throws { Remove-VergilVerifiedPackagingArtifacts $dest } 'missing')
                Assert-True ((Test-Path $dest.DistDir) -and (Test-Path $dest.ZipPath)) 'Matching archive alone authorized an unidentified directory.'
                [IO.File]::Move($savedReceipt,$receipt)
            }
            Remove-VergilVerifiedPackagingArtifacts $dest
            Remove-VergilVerifiedPackagingArtifacts $dest
            foreach ($removed in @($dest.DistDir,$receipt,$dest.ZipPath,$dest.ZipSha256Path,$dest.CandidateMetaPath)) {
                Assert-True (!(Test-Path $removed)) 'Verified cleanup incomplete.'
            }
            Assert-True ((Get-Content $neighbor) -eq 'keep') 'Neighbor lost.'
        }
    } finally { Remove-DisposableRoot $root }
}

Invoke-TestCase '013F Candidate cleanup preflights every artifact and supports verified remnants' {
    $root = New-DisposableRoot
    try {
        $dest = Resolve-VergilSafePackagingDestination $root '0.1.0-alpha'
        $info = New-MockReleasePackage $dest.DistDir
        [IO.Compression.ZipFile]::CreateFromDirectory($dest.DistDir,$dest.ZipPath)
        $verified = Test-VergilZipArchiveAgainstManifest $dest.ZipPath $info.ManifestPath
        Write-VergilArchiveSidecarAndProvenance $dest ('0123456789abcdef' * 2 + '01234567') 'main' $verified
        $exe = Join-Path $dest.DistDir 'Desktop\Vergil.Desktop.exe'
        $sibling = Join-Path $dest.ReleaseBase 'neighbor.txt'
        Set-Content $sibling 'keep'
        foreach ($fault in @('payload','directory','archive','checksum','metadata')) {
            $path = switch ($fault) {
                'payload' { $exe }
                'directory' { Join-Path $dest.DistDir 'unrelated' }
                'archive' { $dest.ZipPath }
                'checksum' { $dest.ZipSha256Path }
                'metadata' { $dest.CandidateMetaPath }
            }
            $originalSha = [IO.File]::ReadAllBytes($dest.ZipSha256Path)
            if ($fault -ne 'directory') { $original = [IO.File]::ReadAllBytes($path) }
            switch ($fault) {
                'directory' { [void][IO.Directory]::CreateDirectory($path) }
                'checksum' { Set-Content $path ("$($verified.ArchiveSha256)  VERGIL-9.9.9-win-x64.zip") }
                'metadata' {
                    $doc = Get-Content $path -Raw | ConvertFrom-Json
                    $doc.gitCommit = 'f' * 40
                    Set-Content $path ($doc | ConvertTo-Json)
                }
                'archive' {
                    Set-Content $path 'invalid zip'
                    Set-Content $dest.ZipSha256Path ("$((Get-FileHash $path).Hash)  " + [IO.Path]::GetFileName($path))
                }
                default { Set-Content $path 'changed at listed path' }
            }
            [void](Assert-Throws { Remove-VergilVerifiedPackagingArtifacts $dest })
            foreach ($keep in @($path,$exe,$info.ManifestPath,$dest.ZipPath,$dest.ZipSha256Path,$dest.CandidateMetaPath,$sibling)) {
                Assert-True (Test-Path $keep) "Artifact lost during refused $fault preflight."
            }
            if ($fault -eq 'directory') { [IO.Directory]::Delete($path) }
            else { [IO.File]::WriteAllBytes($path,$original) }
            [IO.File]::WriteAllBytes($dest.ZipSha256Path,$originalSha)
        }
        Remove-Item -LiteralPath $exe
        Remove-VergilVerifiedPackagingArtifacts $dest
        Assert-True (!(Test-Path $dest.DistDir) -and !(Test-Path $dest.ZipPath) -and (Get-Content $sibling) -eq 'keep') 'Verified partial cleanup failed.'
        Set-Content $dest.ZipSha256Path (('f' * 64) + '  VERGIL-other-win-x64.zip')
        [void](Assert-Throws { Remove-VergilVerifiedPackagingArtifacts $dest } 'sidecar')
        Set-Content $dest.ZipSha256Path (('f' * 64) + '  ' + [IO.Path]::GetFileName($dest.ZipPath))
        Remove-VergilVerifiedPackagingArtifacts $dest
        Assert-True (!(Test-Path $dest.ZipSha256Path)) 'Exact-candidate checksum remnant not removed.'
        $info = New-MockReleasePackage $dest.DistDir
        [IO.Compression.ZipFile]::CreateFromDirectory($dest.DistDir,$dest.ZipPath)
        $verified = Test-VergilZipArchiveAgainstManifest $dest.ZipPath $info.ManifestPath
        Write-VergilArchiveSidecarAndProvenance $dest ('0123456789abcdef' * 2 + '01234567') 'main' $verified
        [IO.Directory]::Move($dest.DistDir,(Join-Path $root 'saved-distribution'))
        Remove-VergilVerifiedPackagingArtifacts $dest
        Assert-True (!(Test-Path $dest.ZipPath) -and !(Test-Path $dest.CandidateMetaPath)) 'Archive-only remnant failed verification.'

    } finally { Remove-DisposableRoot $root }
}

Invoke-TestCase '013F Distributed notice survives package copy and verified ZIP extraction' {
    $root = New-DisposableRoot
    try {
        $pkg = Join-Path $root 'package'
        [void](New-MockReleasePackage $pkg)
        Copy-VergilPackageSupportFiles $repoRoot $pkg
        $info = New-VergilPackageSha256Manifest $pkg
        $zip = Join-Path $root 'fixture.zip'
        [IO.Compression.ZipFile]::CreateFromDirectory($pkg,$zip)
        [void](Test-VergilZipArchiveAgainstManifest $zip $info.ManifestPath)
        $extracted = Join-Path $root 'extracted'
        [IO.Compression.ZipFile]::ExtractToDirectory($zip,$extracted)
        [void](Test-VergilReleasePackageIntegrity $extracted)
        $path = Join-Path $extracted 'THIRD_PARTY_NOTICES.md'
        Assert-True ((Get-FileHash $path).Hash -eq (Get-FileHash (Join-Path $repoRoot 'THIRD_PARTY_NOTICES.md')).Hash) 'Distributed notices changed.'
        $notice = Get-Content $path -Raw -Encoding UTF8
        $license = Get-Content -LiteralPath (Join-Path $repoRoot 'LICENSE') -Raw -Encoding UTF8
        $embedded = [regex]::Match($notice, '(?s)## VERGIL project license\s+```text\r?\n(.*?)\r?\n```')
        Assert-True ($embedded.Success -and ($embedded.Groups[1].Value.Replace("`r`n", "`n") -ceq $license.TrimEnd("`r", "`n").Replace("`r`n", "`n"))) 'Extracted notice must contain the exact VERGIL license.'
        Assert-True ($notice -notmatch '\]\((?:\./)?LICENSE\)') 'Extracted notice cannot rely on a separate LICENSE file.'
        $block = [regex]::Match($notice,'(?s)### SQLitePCLRaw.*?```text\s*(Apache License.*?)```').Groups[1].Value
        $normalized = [regex]::Replace($block.Trim(),'\s+',' ')
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $hash = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($normalized))).Replace('-','') } finally { $sha.Dispose() }
        Assert-True ($hash -eq '0ffddef9e48f8a09aed5caf2d44f7ba1c1be2d9b8e0a6f693b1635b2d5566645') 'Incomplete Apache 2.0 text in extracted notice.'
    } finally { Remove-DisposableRoot $root }
}

Invoke-TestCase '013F Distributed script bytes parse and dot-source' {
    $root = New-DisposableRoot
    try {
        Copy-VergilPackageSupportFiles $repoRoot $root
        foreach ($scriptPath in @($installScript, $uninstallScript)) {
            $copy = Join-Path $root (Split-Path -Leaf $scriptPath)
            Assert-True ((Get-FileHash $copy).Hash -eq (Get-FileHash $scriptPath).Hash) 'Distributed script bytes changed.'
            $errors = $null
            $null = [Management.Automation.Language.Parser]::ParseFile($copy, [ref]$null, [ref]$errors)
            Assert-True ($errors.Count -eq 0) "Parser rejected $copy."
            . $copy
        }
    } finally { Remove-DisposableRoot $root }
}

Invoke-TestCase '011E-R2 R1 Native process wrapper isolates multi-line stdout/stderr from scalar exit code and handles launch/ci/build failures' {
    $root = New-DisposableRoot
    try {
        # 1. Direct production Invoke-VergilNativeCommand with harmless multi-line stdout/stderr native .cmd fixture
        $okCmd = Join-Path $root 'emit-ok.cmd'
        @"
@echo off
echo line one stdout
echo line two stdout
echo warning on stderr 1>&2
exit /b 0
"@ | Set-Content -LiteralPath $okCmd -Encoding ASCII

        $rawOk = @(Invoke-VergilNativeCommand -Command $okCmd -Arguments @() -WorkingDirectory $root)
        Assert-True ($rawOk.Count -eq 1 -and ($rawOk[0] -is [int]) -and $rawOk[0] -eq 0) "Expected single scalar [int]0, got count=$($rawOk.Count) value='$($rawOk -join '|')'."

        $failCmd = Join-Path $root 'emit-fail.cmd'
        @"
@echo off
echo failing line one
echo failing stderr 1>&2
exit /b 7
"@ | Set-Content -LiteralPath $failCmd -Encoding ASCII

        $rawFail = @(Invoke-VergilNativeCommand -Command $failCmd -Arguments @() -WorkingDirectory $root)
        Assert-True ($rawFail.Count -eq 1 -and ($rawFail[0] -is [int]) -and $rawFail[0] -eq 7) "Expected single scalar [int]7, got count=$($rawFail.Count) value='$($rawFail -join '|')'."

        # 2. Process launch failure reported cleanly
        [void](Assert-Throws { Invoke-VergilNativeCommand -Command 'vergil-nonexistent-native-binary-011er2.exe' -Arguments @() -WorkingDirectory $root } 'Failed to launch native command')

        $invalidExe = Join-Path $root 'invalid-image.exe'
        [IO.File]::WriteAllBytes($invalidExe, [byte[]](0, 1, 2))
        [void](Assert-Throws { Invoke-VergilNativeCommand -Command $invalidExe -WorkingDirectory $root } 'Failed to launch native command|did not report a numeric exit code')

        # 3. Actual production Invoke-VergilFrontendReleaseBuild via real .cmd fixture emitting multi-line stdout
        $fakeRepo = Join-Path $root 'fe-native-repo'
        $feDir = Join-Path $fakeRepo 'src\vergil-ui'
        $wwwrootDir = Join-Path $fakeRepo 'src\Vergil.Desktop\wwwroot'
        [void][System.IO.Directory]::CreateDirectory($feDir)
        Set-Content -LiteralPath (Join-Path $feDir 'package.json') -Value '{"name":"vergil-ui","version":"0.1.0-alpha"}' -Encoding UTF8
        Set-Content -LiteralPath (Join-Path $feDir 'package-lock.json') -Value '{"name":"vergil-ui","version":"0.1.0-alpha","lockfileVersion":3}' -Encoding UTF8

        $callLogOk = Join-Path $root 'npm-ok.log'
        $npmOkCmd = Join-Path $root 'fake-npm-ok.cmd'
        @"
@echo off
echo %*>>"$callLogOk"
echo npm output line 1 for %*
echo npm output line 2 for %*
if "%1"=="run" (
  if not exist "$wwwrootDir" mkdir "$wwwrootDir"
  echo ^<html^>built^</html^>>"$wwwrootDir\index.html"
)
exit /b 0
"@ | Set-Content -LiteralPath $npmOkCmd -Encoding ASCII

        $feOk = Invoke-VergilFrontendReleaseBuild -RepoRoot $fakeRepo -BuildStartedUtc ([DateTime]::UtcNow) -NpmCommand $npmOkCmd
        Assert-True $feOk.DependenciesRestoredFromLockfile 'Expected successful production wrapper build.'
        $loggedOk = @(Get-Content -LiteralPath $callLogOk | ForEach-Object { $_.Trim() })
        Assert-True ($loggedOk.Count -eq 2 -and $loggedOk[0] -eq 'ci' -and $loggedOk[1] -eq 'run build') "Expected ci then run build, got: $($loggedOk -join '; ')"

        # 4. Real .cmd failing on ci with multi-line output prevents run build
        $callLogFailCi = Join-Path $root 'npm-fail-ci.log'
        $npmFailCiCmd = Join-Path $root 'fake-npm-fail-ci.cmd'
        @"
@echo off
echo %*>>"$callLogFailCi"
echo npm ci stdout noise
echo npm ERR! lockfile mismatch 1>&2
exit /b 5
"@ | Set-Content -LiteralPath $npmFailCiCmd -Encoding ASCII

        [void](Assert-Throws { Invoke-VergilFrontendReleaseBuild -RepoRoot $fakeRepo -BuildStartedUtc ([DateTime]::UtcNow) -NpmCommand $npmFailCiCmd } 'npm ci.*exit code 5')
        $loggedFailCi = @(Get-Content -LiteralPath $callLogFailCi | ForEach-Object { $_.Trim() })
        Assert-True ($loggedFailCi.Count -eq 1 -and $loggedFailCi[0] -eq 'ci') 'Failed npm ci must prevent npm run build.'

        # 5. Real .cmd succeeding on ci and failing on run build prevents packaging completion
        $callLogFailBuild = Join-Path $root 'npm-fail-build.log'
        $npmFailBuildCmd = Join-Path $root 'fake-npm-fail-build.cmd'
        @"
@echo off
echo %*>>"$callLogFailBuild"
echo npm output for %*
if "%1"=="ci" exit /b 0
echo tsc error TS2345 1>&2
exit /b 3
"@ | Set-Content -LiteralPath $npmFailBuildCmd -Encoding ASCII

        [void](Assert-Throws { Invoke-VergilFrontendReleaseBuild -RepoRoot $fakeRepo -BuildStartedUtc ([DateTime]::UtcNow) -NpmCommand $npmFailBuildCmd } 'npm run build.*exit code 3')
        $loggedFailBuild = @(Get-Content -LiteralPath $callLogFailBuild | ForEach-Object { $_.Trim() })
        Assert-True ($loggedFailBuild.Count -eq 2 -and $loggedFailBuild[0] -eq 'ci' -and $loggedFailBuild[1] -eq 'run build') 'Expected ci then failing run build.'

        # 6. Process launch failure inside Invoke-VergilFrontendReleaseBuild reported cleanly
        [void](Assert-Throws { Invoke-VergilFrontendReleaseBuild -RepoRoot $fakeRepo -BuildStartedUtc ([DateTime]::UtcNow) -NpmCommand 'vergil-nonexistent-npm-011er2.exe' } 'Failed to launch native command')
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase '011E-R2 R2.1 Transaction-bound recovery distinguishes same-version previous vs replacement builds across installer and uninstaller' {
    # All three packages share the EXACT SAME version '0.1.0-alpha' but have different file content SHA-256 hashes!
    # A. Interrupted upgrade with absent backup and REPLACEMENT build occupying target -> MUST NOT return VerifiedIntactPreviousInstallation!
    $root = New-DisposableRoot
    try {
        $pf    = Join-Path $root 'ProgramFiles'
        $start = Join-Path $root 'StartMenu'
        $state = Join-Path $root 'ProgramData\VERGIL\deployment'
        $pkgA  = Join-Path $root 'pkg-A'
        $pkgB  = Join-Path $root 'pkg-B'
        $pkgC  = Join-Path $root 'pkg-C'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($start)
        [void](New-MockReleasePackage -PackageDir $pkgA -Version '0.1.0-alpha' -MarkerContent 'build-A')
        [void](New-MockReleasePackage -PackageDir $pkgB -Version '0.1.0-alpha' -MarkerContent 'build-B')
        [void](New-MockReleasePackage -PackageDir $pkgC -Version '0.1.0-alpha' -MarkerContent 'build-C')

        # Install build-A (0.1.0-alpha)
        [void](Invoke-VergilStagedInstall -PackageRoot $pkgA -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest)
        # Interrupt upgrade to build-B (0.1.0-alpha) at StageMovedToTarget (target=build-B, backup=build-A)
        [void](Assert-Throws { Invoke-VergilStagedInstall -PackageRoot $pkgB -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -InterruptAfterPhase 'StageMovedToTarget' -SkipAclHardeningForUnprivilegedTest } 'StageMovedToTarget')
        $tx = Get-Content -LiteralPath (Join-Path $state 'transaction.json') -Raw | ConvertFrom-Json

        # Remove backup so backup is absent while internally valid REPLACEMENT (build-B, same version!) occupies target
        $savedBackup = Join-Path $root 'saved-backup-A'
        [System.IO.Directory]::Move($tx.backupDir, $savedBackup)

        [void](Assert-Throws { Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'identity mismatch')
        Assert-True (Test-Path -LiteralPath (Join-Path $state 'transaction.json') -PathType Leaf) 'Installer must preserve journal when target holds replacement instead of previous.'
        [void](Assert-Throws { Invoke-VergilUninstallDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'identity mismatch')
        Assert-True (Test-Path -LiteralPath (Join-Path $state 'transaction.json') -PathType Leaf) 'Uninstaller must preserve journal when target holds replacement instead of previous.'

        # B. Backup contains a DIFFERENT internally valid installation (build-C, same version) than expected previous (build-A) -> rejected!
        $fakePfC = Join-Path $root 'pf-C'
        [void][System.IO.Directory]::CreateDirectory($fakePfC)
        [void](Invoke-VergilStagedInstall -PackageRoot $pkgC -ProgramFilesDir $fakePfC -StartMenuProgramsDir $start -DeploymentStateDir (Join-Path $root 'state-C') -SkipShortcut -SkipAclHardeningForUnprivilegedTest)
        # Rebind build-C's internal inventory installRoot to $pf\VERGIL so it is internally valid for $pf\VERGIL!
        $cInvPath = Join-Path $fakePfC 'VERGIL\vergil-install-inventory.json'
        $cInv = Get-Content -LiteralPath $cInvPath -Raw | ConvertFrom-Json
        $cInv.installRoot = (Join-Path $pf 'VERGIL')
        Set-Content -LiteralPath $cInvPath -Value ($cInv | ConvertTo-Json -Depth 8) -Encoding UTF8
        [System.IO.Directory]::Move((Join-Path $fakePfC 'VERGIL'), $tx.backupDir)

        [void](Assert-Throws { Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'identity mismatch')
        [void](Assert-Throws { Invoke-VergilUninstallDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'identity mismatch')
        Assert-True (Test-Path -LiteralPath (Join-Path $state 'transaction.json') -PathType Leaf) 'Journal must remain preserved when backup identity mismatches.'

        # Restore genuine backup (build-A) -> recovery succeeds and restores build-A cleanly!
        Remove-Item -LiteralPath $tx.backupDir -Recurse -Force
        [System.IO.Directory]::Move($savedBackup, $tx.backupDir)
        $recOk = Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest
        Assert-True ($recOk.Recovered -and $recOk.Action -eq 'RestoredPreviousInstallation') 'Genuine build-A backup should restore cleanly.'
        Assert-True ((Get-Content -LiteralPath (Join-Path $pf 'VERGIL\Vergil.Desktop.exe') -Raw).Trim() -eq 'DESKTOP-build-A') 'Restored target must be build-A.'
    } finally {
        Remove-DisposableRoot $root
    }

    # C. Committed upgrade: target is internally valid build-A (NOT expected replacement build-B) -> BOTH refuse and preserve backup + journal!
    #    Missing/corrupt transaction sidecar -> BOTH refuse and preserve backup + journal!
    $root = New-DisposableRoot
    try {
        $pf    = Join-Path $root 'ProgramFiles'
        $start = Join-Path $root 'StartMenu'
        $state = Join-Path $root 'ProgramData\VERGIL\deployment'
        $pkgA  = Join-Path $root 'pkg-A'
        $pkgB  = Join-Path $root 'pkg-B'
        [void][System.IO.Directory]::CreateDirectory($pf)
        [void][System.IO.Directory]::CreateDirectory($start)
        [void](New-MockReleasePackage -PackageDir $pkgA -Version '0.1.0-alpha' -MarkerContent 'build-A')
        [void](New-MockReleasePackage -PackageDir $pkgB -Version '0.1.0-alpha' -MarkerContent 'build-B')

        [void](Invoke-VergilStagedInstall -PackageRoot $pkgA -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest)
        [void](Assert-Throws { Invoke-VergilStagedInstall -PackageRoot $pkgB -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -InterruptAfterPhase 'Committed' -SkipAclHardeningForUnprivilegedTest } 'Committed')
        $tx = Get-Content -LiteralPath (Join-Path $state 'transaction.json') -Raw | ConvertFrom-Json

        # Swap target with build-A copy (same version 0.1.0-alpha, internally valid, but NOT replacement build-B!)
        $savedTargetB = Join-Path $root 'saved-target-B'
        [System.IO.Directory]::Move($tx.targetDir, $savedTargetB)
        Copy-Item -LiteralPath $tx.backupDir -Destination $tx.targetDir -Recurse

        [void](Assert-Throws { Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'identity mismatch')
        [void](Assert-Throws { Invoke-VergilUninstallDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'identity mismatch')
        Assert-True (Test-Path -LiteralPath $tx.backupDir -PathType Container) 'Backup must be preserved when committed target differs from expected replacement.'
        Assert-True (Test-Path -LiteralPath (Join-Path $state 'transaction.json') -PathType Leaf) 'Journal must be preserved when committed target identity mismatches.'

        # Put genuine build-B back at target, then test MISSING stage-inventory sidecar -> refused!
        Remove-Item -LiteralPath $tx.targetDir -Recurse -Force
        [System.IO.Directory]::Move($savedTargetB, $tx.targetDir)
        $stageSidecar = Join-Path $state ("stage-inventory.$($tx.transactionId).json")
        $savedSidecar = Join-Path $root 'saved-stage-inv.json'
        [System.IO.File]::Move($stageSidecar, $savedSidecar)

        [void](Assert-Throws { Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'transaction inventory.*missing')
        [void](Assert-Throws { Invoke-VergilUninstallDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'transaction inventory.*missing')
        Assert-True (Test-Path -LiteralPath $tx.backupDir -PathType Container) 'Backup must be preserved when stage inventory sidecar is missing.'

        # Restore genuine stage-inventory sidecar -> committed recovery verifies build-B identity and cleans backup!
        [System.IO.File]::Move($savedSidecar, $stageSidecar)
        $recCommit = Invoke-VergilUninstallDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest
        Assert-True ($recCommit.Recovered -and $recCommit.Action -eq 'CompletedCommittedCleanup') 'Genuine build-B committed recovery should clean backup.'
        Assert-True (-not (Test-Path -LiteralPath $tx.backupDir)) 'Verified backup should now be cleaned.'
        Assert-True ((Get-Content -LiteralPath (Join-Path $pf 'VERGIL\Vergil.Desktop.exe') -Raw).Trim() -eq 'DESKTOP-build-B') 'Committed build-B must remain active.'
    } finally {
        Remove-DisposableRoot $root
    }
}

Invoke-TestCase '011E-R2 R2.2 Interrupted uninstall preserves exact previous-content identity including originally incomplete installation' {
    foreach ($recoverVia in @('Installer', 'Uninstaller')) {
        $root = New-DisposableRoot
        try {
            $pf    = Join-Path $root 'ProgramFiles'
            $start = Join-Path $root 'StartMenu'
            $state = Join-Path $root 'ProgramData\VERGIL\deployment'
            $pkgA  = Join-Path $root 'pkg-A'
            [void][System.IO.Directory]::CreateDirectory($pf)
            [void][System.IO.Directory]::CreateDirectory($start)
            [void](New-MockReleasePackage -PackageDir $pkgA -Version '0.1.0-alpha' -MarkerContent 'build-A')

            [void](Invoke-VergilStagedInstall -PackageRoot $pkgA -ProgramFilesDir $pf -StartMenuProgramsDir $start -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest)
            # Make installation originally incomplete (remove Vergil.Core.dll) before starting uninstall
            Remove-Item -LiteralPath (Join-Path $pf 'VERGIL\Vergil.Core.dll') -Force

            [void](Assert-Throws { Invoke-VergilSafeUninstall -ProgramFilesDir $pf -StartMenuProgramsDir $start -RunRegistryPath '' -DeploymentStateDir $state -InterruptAfterPhase 'TargetMovedToBackup' -SkipAclCheckForUnprivilegedTest } 'TargetMovedToBackup')
            $tx = Get-Content -LiteralPath (Join-Path $state 'transaction.json') -Raw | ConvertFrom-Json

            # Deleting one MORE file (RELEASE_NOTES.md) from backup causes mismatch against recorded presentFiles -> MUST refuse!
            $notesInBackup = Join-Path $tx.backupDir 'RELEASE_NOTES.md'
            $savedNotes = Get-Content -LiteralPath $notesInBackup -Raw -Encoding UTF8
            Remove-Item -LiteralPath $notesInBackup -Force

            [void](Assert-Throws { Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest } 'identity mismatch')
            [void](Assert-Throws { Invoke-VergilUninstallDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest } 'identity mismatch')
            Assert-True (Test-Path -LiteralPath (Join-Path $state 'transaction.json') -PathType Leaf) 'Journal must stay preserved when incomplete uninstall backup lost an additional file.'

            # Restore RELEASE_NOTES.md so backup matches the exact recorded incomplete previous-content identity -> recovery succeeds!
            Set-Content -LiteralPath $notesInBackup -Value $savedNotes -NoNewline -Encoding UTF8
            $rec = if ($recoverVia -eq 'Installer') {
                Invoke-VergilDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclHardeningForUnprivilegedTest
            } else {
                Invoke-VergilUninstallDeploymentRecovery -ProgramFilesDir $pf -DeploymentStateDir $state -SkipAclCheckForUnprivilegedTest
            }
            Assert-True ($rec.Recovered -and $rec.Action -eq 'RestoredPreviousInstallation') "Interrupted incomplete uninstall recovery via $recoverVia should succeed."
            Assert-True (Test-Path -LiteralPath (Join-Path $pf 'VERGIL\RELEASE_NOTES.md') -PathType Leaf) 'Restored incomplete install must preserve exact recorded files.'
            Assert-True (-not (Test-Path -LiteralPath (Join-Path $pf 'VERGIL\Vergil.Core.dll'))) 'Originally absent file stays absent.'
        } finally {
            Remove-DisposableRoot $root
        }
    }
}

Write-Host "PowerShell 011E Deployment & Release Integrity Suite ($($PSVersionTable.PSVersion)): Passed=$($script:Passed), Failed=$($script:Failed)"
if ($script:Failed -gt 0) {
    foreach ($f in $script:Failures) {
        Write-Host $f -ForegroundColor Red
    }
    exit 1
}
exit 0
