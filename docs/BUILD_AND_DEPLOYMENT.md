# Build and deployment

The target is **Windows 11 x64**. Source builds are for development. The published educational pre-release is **0.1.0-alpha**. The **0.1.1-alpha** candidate has partial manual acceptance and remains unpublished. Production remains NO-GO. Check [release identities and limitations](RELEASE_STATUS.md) before choosing an archive.

## Build from a checkout

Use the .NET 10 SDK with Windows desktop targeting support, Node.js and npm. Node 22 LTS is an example compatible with the locked Vite engine range. The managed solution includes the desktop, core, infrastructure, elevated worker and managed tests. Building the desktop invokes TypeScript checking and Vite and copies the local bundle into the output. From the repository root, in a standard-user shell, run:

```powershell
Push-Location src/vergil-ui
npm ci
Pop-Location
dotnet build Vergil.slnx -c Release
dotnet test Vergil.slnx -c Release --no-build
dotnet run --project src/Vergil.Desktop/Vergil.Desktop.csproj -c Release --no-build
```

Run the development desktop with the Evergreen Microsoft Edge WebView2 Runtime available. Standard Monitoring works from a build directory. Elevated operations require the trusted installation. The solution build does not produce the native launcher. Its separate Visual C++ project requires Visual Studio MSBuild, the x64 MSVC v143 toolset with C++20 support and a Windows 10 SDK. From a Visual Studio developer shell at the repository root:

```powershell
MSBuild.exe src/Vergil.Launcher/Vergil.Launcher.vcxproj /t:Rebuild /p:Configuration=Release /p:Platform=x64
```

The native project produces the launcher. Native test source, frontend behavioral tests and PowerShell deployment fixtures are separate from the managed suite. [Solution](../Vergil.slnx) · [Desktop build targets](../src/Vergil.Desktop/Vergil.Desktop.csproj) · [Launcher project](../src/Vergil.Launcher/Vergil.Launcher.vcxproj) · [Frontend lockfile](../src/vergil-ui/package-lock.json)

## Package and identify a candidate

### Isolated checkout and evidence retention

The following procedure records the 015G and 015I workflow for an authorized packaging task. For 015J-R1, independent review and a committed revision must precede any new candidate. Existing packages remain unchanged.

1. Record the approved branch, full commit, version, primary workspace status and hashes of records and candidates to preserve. Create an independent local clone with `git clone --no-hardlinks` into a unique, unused directory under `%TEMP%`. Use the local repository as the source. An unpushed commit may be absent from the remote.
2. Verify the approved branch and exact SHA inside the clone. Check `git status --porcelain=v1 --untracked-files=all` for an empty result. Stop on any mismatch. Leave primary edits, untracked records and `release/` untouched. Keep the packager's cleanliness and provenance checks enabled.
3. Run the existing packager from the clone root as described below. Save the toolchain versions, output and exit code. Check embedded and sidecar provenance, SHA-256, runtime, signing status, manifest coverage and expected payload. Inspect the extracted license text, dependency inventory, rendered release notes and unexpected files. Record discrepancies before proceeding.
4. Under the private archive root (`ARCHIVE_ROOT`), use a fresh short-SHA and timestamp suffix for each run. Keep the ZIP, `.zip.sha256` and `.provenance.json` together in `candidates/VERGIL-candidate-<sha>-<timestamp>/`. Extract into `acceptance/VERGIL-acceptance-<sha>-<timestamp>/`. Retain preflight, logs, verification, warnings, inventories and final status under `diagnostic-evidence/VERGIL-<task>-<sha>-<timestamp>/`. Reserve `distribution/` for approved publication.
5. Recheck the archived ZIP and extracted files against the trusted digest and manifest. Compare the primary workspace and preservation inventory with the baseline. Retain the temporary clone on failure. After successful transfer and verification, clean up only the temporary clone created for that task. Record functional acceptance separately.

### Packaging command

Use Git and the build tools above. The packager rejects staged, unstaged or non-ignored untracked content, checks the release version across managed projects and frontend metadata, and rechecks the clean source revision. The default version is `0.1.1-alpha`. Run from the verified clone root. The example uses Windows PowerShell 5.1. The 015I evidence records PowerShell 7.5.0.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\package-alpha-release.ps1
```

Packaging rebuilds the native launcher, restores frontend dependencies using `npm ci`, builds the UI, then builds and publishes the managed hosts self-contained for `win-x64`. It checks the embedded `version+fullCommit` of the VERGIL managed assemblies. The release tree contains a distribution directory and ZIP named for the version and architecture. Inside are `Desktop\`, `Elevated\`, both deployment scripts at the package root, release notes, third-party notices, `RELEASE_PROVENANCE.json` and `SHA256SUMS.txt`. The packager verifies ZIP contents and writes external `.zip.sha256` and `.provenance.json` sidecars. Package cleanup checks ownership and uses a receipt to resume interrupted removal of verified outputs. Conflicting artifacts can stop a subsequent run. [Packaging implementation](../scripts/package-alpha-release.ps1)

Before extraction, compare the computed SHA-256 with the trusted digest for the intended candidate and check the commit in its provenance. These commands refer only to the new clone's staging output. The primary checkout's identically named 0.1.1-alpha ZIP was built from `daae178`. The 015I archive came from `1078031`.

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\release\VERGIL-0.1.1-alpha-win-x64.zip
Get-Content -LiteralPath .\release\VERGIL-0.1.1-alpha-win-x64.zip.sha256
Get-Content -LiteralPath .\release\VERGIL-0.1.1-alpha-win-x64.provenance.json
```

The binaries and deployment scripts are unsigned. A matching digest ties the archive to the reference supplied. A replacement archive and matching replacement checksum can agree. Check candidate identity through a trusted channel and keep endpoint protections enabled.

## Download the published 0.1.0-alpha

The public distribution is available from the
[GitHub pre-release](https://github.com/Andrepava/Vergil/releases/tag/v0.1.0-alpha).

Download the distribution ZIP and its matching SHA-256 checksum.
Verify the distribution archive, then extract it. It contains the
unchanged original installer ZIP, its checksum and provenance,
the project license, third-party notices and the acceptance report.

Review the included README and verify the original installer ZIP
before extracting it and following the installation procedure below.

## Install or upgrade

1. Use a candidate authorized for acceptance. Extract the verified ZIP. The distribution includes the .NET runtime and requires Evergreen WebView2 on the machine.
2. Exit VERGIL and allow active SFC or DISM work to finish. Open an **Administrator Windows PowerShell** prompt in the extracted directory containing `Install-Vergil.ps1`. Run the following command. The execution policy option applies to that invocation.

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-Vergil.ps1
```

3. Close the elevated shell. Launch VERGIL normally from the Start Menu, or run the installed desktop executable as a standard user.

The installer verifies the manifest, provenance, required startup payload and deployment boundary. It flattens the package's desktop contents into `C:\Program Files\VERGIL\`, keeps the launcher and worker under `Elevated\`, and records ownership in `vergil-install-inventory.json`. It applies protected NTFS permissions and checks existing shortcut ownership. Use `-SkipStartMenuShortcut` to omit the shortcut. Upgrades require a complete, verified previous installation. The explicit `-AllowLegacyMigration` option applies only to a qualifying legacy installation with a matching manifest. An unrelated directory, unexpected file or conflicting identity can block replacement. [Installer](../scripts/Install-Vergil.ps1)

## Recover or uninstall

Installation and uninstallation share a protected deployment lock and journal in `%ProgramData%\VERGIL\deployment`. Recovery uses recorded identities and inventories to roll back or finish the interrupted phase, including shortcut and startup state. Partial transaction-owned writes can be reconciled when the bytes match the expected prefix. An unexpected link, owner, hash or conflicting file can require investigation. Preserve the journal and remaining files if recovery refuses them.

From the verified extracted package in an Administrator Windows PowerShell prompt, recover without starting a new deployment:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-Vergil.ps1 -RecoverOnly
```

The uninstaller also supports `-RecoverOnly`. For an ordinary uninstall, exit VERGIL and wait for servicing to finish. If a different account will perform the uninstall, first disable automatic startup in the original user's Settings. Then run from an Administrator Windows PowerShell prompt:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\VERGIL\Uninstall-Vergil.ps1"
```

Uninstall verifies ownership of the remaining installed contents. Its removal checks allow an incomplete owned installation where the surviving evidence is sufficient. It checks shortcut targets and the applicable account's startup entry. For a qualifying pre-inventory installation, `-AllowLegacyUninstall` requires matching legacy evidence. The elevated uninstaller preserves each user's `%LOCALAPPDATA%\VERGIL`, including settings, database and WebView2 profile. Any subsequent removal of that directory is a separate choice for its owner under their standard account. [Uninstaller](../scripts/Uninstall-Vergil.ps1)
