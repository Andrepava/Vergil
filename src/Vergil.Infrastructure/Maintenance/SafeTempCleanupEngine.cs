using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using Vergil.Core.Maintenance;

namespace Vergil.Infrastructure.Maintenance;

internal sealed record TempCleanupDeletionOutcome(
    int DeletedFileCount,
    long DeletedBytes,
    int SkippedCount,
    int FailedCount,
    IReadOnlyList<string> Details);

/// <summary>
/// Hardened standard-user temporary file preview and deletion engine (V-27).
/// - Restricts cleanup in production strictly to the verified current-user OS Known Folder
///   %LOCALAPPDATA%\Temp (never trusts %TEMP%/%TMP% environment-variable overrides alone,
///   and never treats arbitrary directories named Temp/Tmp as safe).
/// - Uses conservative POSITIVE eligibility criteria combining verified location, contextual
///   evidence (OS FILE_ATTRIBUTE_TEMPORARY, recognized temporary cache subdirectories,
///   known machine-generated diagnostic/installer log patterns, or 0-byte orphaned temp stubs),
///   supplementary temporary extensions, and handle-bound magic-byte content inspection to
///   preserve personal documents, photographs, media, archives, recovery files, executables,
///   databases, misleadingly renamed files, and unknown file classes.
/// - Exposes the COMPLETE approved candidate set in the preview (capped at 500 reviewable files
///   per run) so no hidden unreviewed candidates are approved for deletion.
/// - Preserves Win32 handle-based validation and deletion (CreateFileW with dwShareMode=0 +
///   FILE_FLAG_OPEN_REPARSE_POINT, GetFileInformationByHandle identity + size + timestamp
///   verification, GetFinalPathNameByHandleW containment check, and SetFileInformationByHandle
///   deletion on that exact open handle) to prevent TOCTOU races.
/// - Never recursively deletes directories or deletes any allowlisted root directory.
/// </summary>
public sealed partial class SafeTempCleanupEngine
{
    public static readonly TimeSpan DefaultMinFileAge = TimeSpan.FromMinutes(15);
    public const int MaxReviewableCandidatesPerRun = 500;
    private const int ContentProbeBytes = 512;

    public const string ClassOsTemporaryAttribute = "OsTemporaryAttributeArtifact";
    public const string ClassKnownMachineLog = "KnownMachineDiagnosticLog";
    public const string ClassVerifiedTempCacheSubdir = "VerifiedTempCacheSubdirArtifact";
    public const string ClassEmptyOrphanedTempStub = "EmptyOrphanedTempStub";

    private static readonly HashSet<string> SupplementaryTempExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp", ".temp", ".cache"
    };

    private static readonly HashSet<string> SupplementaryCacheSubdirExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp", ".temp", ".cache", ".log"
    };

    private static readonly HashSet<string> RecognizedTempCacheSubdirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "WinGet",
        "Diagnostics",
        "Low",
        "InetCache",
        "ShaderCache",
        "D3DSCache",
        "GPUCache",
        "Code Cache",
        "TempCache"
    };

    public static bool IsValidCandidateId(string? candidateId) =>
        !string.IsNullOrWhiteSpace(candidateId)
        && CandidateIdRegex().IsMatch(candidateId);

    private static readonly HashSet<string> ProtectedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Executables, scripts, installers, libraries, registries, configs, databases, secrets
        ".exe", ".dll", ".sys", ".msi", ".msix", ".msp", ".com", ".scr",
        ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".js", ".wsf", ".reg",
        ".ini", ".inf", ".cat", ".dat", ".db", ".sqlite", ".sqlite3",
        ".sqlite-wal", ".sqlite-shm", ".db-wal", ".db-shm",
        ".lock", ".lck", ".lnk", ".url", ".pfx", ".cer", ".key", ".kdbx",
        // Recovery and backup files
        ".asd", ".wbk", ".bak", ".old", ".orig", ".sav", ".part", ".crdownload", ".download",
        // Personal documents, spreadsheets, presentations, notes, data
        ".doc", ".docx", ".docm", ".xls", ".xlsx", ".xlsm", ".ppt", ".pptx", ".pptm",
        ".pdf", ".rtf", ".odt", ".ods", ".odp", ".txt", ".md", ".csv", ".tsv",
        ".json", ".xml", ".yaml", ".yml", ".html", ".htm", ".eml", ".msg", ".pst", ".ost", ".one", ".onetoc2",
        // Images, photos, graphics, video, audio
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".heif",
        ".raw", ".cr2", ".nef", ".arw", ".dng", ".svg", ".psd", ".ai", ".eps",
        ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".wma",
        ".mp4", ".mov", ".mkv", ".avi", ".wmv", ".webm", ".m4v",
        // Archives and disk images
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".cab", ".iso", ".vhd", ".vhdx"
    };

    private static readonly string[] ForbiddenPathSegments =
    [
        @"\windows\",
        @"\program files\",
        @"\program files (x86)\",
        @"\programdata\",
        @"\prefetch",
        @"\documents",
        @"\downloads",
        @"\desktop",
        @"\pictures",
        @"\videos",
        @"\music",
        @"\onedrive",
        @"\google\chrome\user data",
        @"\microsoft\edge\user data",
        @"\mozilla\firefox\profiles",
        @"\bravesoftware\",
        @"\opera software\",
        @"\vergil\"
    ];

    private readonly IReadOnlyList<string>? _explicitTestRoots;
    private readonly TimeSpan _minFileAge;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string?>? _localAppDataOverride;
    private readonly Func<string?>? _userProfileOverride;
    private readonly Func<string?>? _envTempOverride;
    private readonly Func<TempFileCandidate, SafeFileHandle, bool>? _deleteDispositionOverride;

    public SafeTempCleanupEngine(
        IReadOnlyList<string>? explicitTestRoots = null,
        TimeSpan? minFileAge = null,
        Func<DateTimeOffset>? clock = null)
        : this(
            explicitTestRoots,
            minFileAge,
            clock,
            localAppDataOverride: null,
            userProfileOverride: null,
            envTempOverride: null,
            deleteDispositionOverride: null)
    {
    }

    internal SafeTempCleanupEngine(
        IReadOnlyList<string>? explicitTestRoots,
        TimeSpan? minFileAge,
        Func<DateTimeOffset>? clock,
        Func<string?>? localAppDataOverride,
        Func<string?>? userProfileOverride,
        Func<string?>? envTempOverride,
        Func<TempFileCandidate, SafeFileHandle, bool>? deleteDispositionOverride = null)
    {
        _explicitTestRoots = explicitTestRoots;
        _minFileAge = minFileAge ?? DefaultMinFileAge;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _localAppDataOverride = localAppDataOverride;
        _userProfileOverride = userProfileOverride;
        _envTempOverride = envTempOverride;
        _deleteDispositionOverride = deleteDispositionOverride;
    }

    internal (TempCleanupPreview Preview, IReadOnlyList<TempFileCandidate> ApprovedCandidates, IReadOnlyList<string> CanonicalRoots) BuildPreview()
    {
        DateTimeOffset nowUtc = _clock();
        var canonicalRoots = ResolveValidatedAllowlistedRoots(out List<string> notes);

        var approved = new List<TempFileCandidate>();
        int excludedRecent = 0;
        int excludedLocked = 0;
        int excludedReparseOrHardLink = 0;
        int excludedProtected = 0;
        int excludedUnclassifiedOrPersonal = 0;
        int omittedEligibleCount = 0;
        long totalBytes = 0;
        int observedFileCount = 0;
        long observedTotalBytes = 0;

        foreach (string root in canonicalRoots)
        {
            string rootPrefix = EnsureTrailingSlash(root);
            string dirLabel = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(dirLabel)) dirLabel = root;

            var dirQueue = new Queue<string>();
            dirQueue.Enqueue(root);

            while (dirQueue.Count > 0)
            {
                string currentDir = dirQueue.Dequeue();

                // Verify every directory we enter is canonical, contained, and NOT a reparse point.
                if (!TryValidateDirectoryHandle(currentDir, root, out string canonicalDir))
                {
                    excludedReparseOrHardLink++;
                    continue;
                }

                IEnumerable<string> subDirs;
                try
                {
                    subDirs = Directory.EnumerateDirectories(canonicalDir);
                }
                catch
                {
                    continue;
                }

                foreach (string subDir in subDirs)
                {
                    if (IsReparsePointPath(subDir))
                    {
                        excludedReparseOrHardLink++;
                        continue;
                    }
                    dirQueue.Enqueue(subDir);
                }

                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(canonicalDir);
                }
                catch
                {
                    continue;
                }

                foreach (string file in files)
                {
                    CandidateInspectionResult inspected = InspectCandidateForPreview(file, rootPrefix, dirLabel, nowUtc);
                    if (inspected.ObservedSizeBytes.HasValue)
                    {
                        observedFileCount++;
                        observedTotalBytes += inspected.ObservedSizeBytes.Value;
                    }

                    switch (inspected.Kind)
                    {
                        case InspectionKind.Eligible when inspected.Candidate is not null:
                            if (approved.Count < MaxReviewableCandidatesPerRun)
                            {
                                approved.Add(inspected.Candidate);
                                totalBytes += inspected.Candidate.SizeBytes;
                            }
                            else
                            {
                                omittedEligibleCount++;
                            }
                            break;
                        case InspectionKind.ExcludedRecent:
                            excludedRecent++;
                            break;
                        case InspectionKind.ExcludedLocked:
                            excludedLocked++;
                            break;
                        case InspectionKind.ExcludedReparseOrHardLink:
                            excludedReparseOrHardLink++;
                            break;
                        case InspectionKind.ExcludedProtected:
                            excludedProtected++;
                            break;
                        case InspectionKind.ExcludedUnclassifiedOrPersonal:
                            excludedUnclassifiedOrPersonal++;
                            break;
                    }
                }
            }
        }

        // Sort deterministically so preview list matches approved candidate list 1-to-1.
        approved = approved.OrderByDescending(c => c.SizeBytes).ThenBy(c => c.RelativeName, StringComparer.OrdinalIgnoreCase).ToList();

        bool isTruncated = omittedEligibleCount > 0;
        if (isTruncated)
        {
            notes.Add($"Preview reached the reviewable safety cap of {MaxReviewableCandidatesPerRun:N0} files per run ({omittedEligibleCount:N0} additional eligible file(s) were omitted and will NOT be deleted in this run).");
        }

        notes.Add("Temporary locations may contain useful user data; candidate classifications are contextual indicators only and do not prove a file has no personal value.");
        notes.Add("No candidates are automatically selected. Inspect the list, explicitly select only the files you wish to permanently delete, and confirm before execution.");
        notes.Add($"Minimum file age: {(int)_minFileAge.TotalMinutes} minute(s). Protected document, media, archive, executable, and recovery formats, plus active/locked files, reparse points, and hard links are excluded automatically. Every selected file is revalidated on an exclusive handle immediately before deletion.");

        var preview = new TempCleanupPreview(
            PreviewId: Guid.NewGuid().ToString("N")[..12],
            CreatedAtUtc: nowUtc,
            ScannedRoots: canonicalRoots,
            EligibleFileCount: approved.Count,
            EstimatedRecoverableBytes: totalBytes,
            ExcludedActiveOrRecentCount: excludedRecent,
            ExcludedLockedCount: excludedLocked,
            ExcludedReparseOrHardLinkCount: excludedReparseOrHardLink,
            ExcludedProtectedCount: excludedProtected + excludedUnclassifiedOrPersonal,
            SampleCandidates: approved,
            Notes: notes,
            ExcludedUnclassifiedOrPersonalCount: excludedUnclassifiedOrPersonal,
            IsTruncated: isTruncated,
            PreviewCandidateLimit: MaxReviewableCandidatesPerRun,
            OmittedEligibleCount: omittedEligibleCount,
            DirectDeletionWithheld: false,
            ObservedFileCount: observedFileCount,
            ObservedTotalBytes: observedTotalBytes);

        return (preview, approved, canonicalRoots);
    }

    internal TempCleanupDeletionOutcome DeleteApprovedCandidates(
        IReadOnlyList<TempFileCandidate> approvedCandidates,
        IReadOnlyList<string> canonicalRoots,
        Action<int>? reportProgressPercent = null)
    {
        DateTimeOffset nowUtc = _clock();
        var rootPrefixes = canonicalRoots.Select(EnsureTrailingSlash).ToList();
        int deletedCount = 0;
        long deletedBytes = 0;
        int skippedCount = 0;
        int failedCount = 0;
        var details = new List<string>();

        int total = approvedCandidates.Count;
        for (int i = 0; i < total; i++)
        {
            TempFileCandidate candidate = approvedCandidates[i];
            if (total > 0 && (i == 0 || i == total - 1 || i % 25 == 0))
            {
                reportProgressPercent?.Invoke((int)Math.Round(((i + 1) * 100.0) / total));
            }

            if (!IsPathStrictlyInsideRoots(candidate.CanonicalPath, rootPrefixes))
            {
                skippedCount++;
                AddBoundedDetail(details, $"Skipped out-of-scope candidate: {candidate.RelativeName}");
                continue;
            }

            // Open with dwShareMode = 0 (exclusive: rejects locked/active files), FILE_FLAG_OPEN_REPARSE_POINT (never follows symlinks),
            // and FileReadData so ALL eligibility conditions can be revalidated directly on THIS exact exclusive handle before deletion!
            using SafeFileHandle handle = CreateFileW(
                candidate.CanonicalPath,
                DeleteRight | FileReadAttributes | FileReadData,
                dwShareMode: 0,
                IntPtr.Zero,
                OpenExisting,
                FileFlagOpenReparsePoint,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                int win32Err = Marshal.GetLastWin32Error();
                skippedCount++;
                string reason = win32Err switch
                {
                    2 or 3 => "no longer exists",
                    32 or 33 => "currently in use / locked",
                    5 => "access denied",
                    _ => $"Win32 error {win32Err}"
                };
                AddBoundedDetail(details, $"Skipped '{candidate.RelativeName}' ({reason}).");
                continue;
            }

            if (!GetFileInformationByHandle(handle, out ByHandleFileInformation info))
            {
                skippedCount++;
                AddBoundedDetail(details, $"Skipped '{candidate.RelativeName}' (unable to query handle metadata).");
                continue;
            }

            // Verify file is STILL a normal, single-linked, non-reparse, non-system, non-readonly file with EXACT same identity & content metadata.
            bool attrsBad = (info.FileAttributes & (FileAttributeDirectory | FileAttributeReparsePoint | FileAttributeSystem | FileAttributeReadOnly | FileAttributeOffline | FileAttributeEncrypted)) != 0;
            if (attrsBad || info.NumberOfLinks != 1)
            {
                skippedCount++;
                AddBoundedDetail(details, $"Skipped '{candidate.RelativeName}' (reparse point, protected attribute, or hard link detected on revalidation).");
                continue;
            }

            ulong fileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            long fileSize = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
            DateTimeOffset lastWriteUtc = FileTimeToDateTimeOffset(info.LastWriteTime);

            if (info.VolumeSerialNumber != candidate.VolumeSerial
                || fileIndex != candidate.FileIndex
                || fileSize != candidate.SizeBytes
                || lastWriteUtc != candidate.LastWriteUtc
                || nowUtc - lastWriteUtc < _minFileAge)
            {
                skippedCount++;
                AddBoundedDetail(details, $"Skipped '{candidate.RelativeName}' (file was modified, replaced, or became too recent after preview).");
                continue;
            }

            // Re-verify canonical final path on THIS open handle.
            if (!TryGetCanonicalFinalPath(handle, out string finalPath)
                || !IsPathStrictlyInsideRoots(finalPath, rootPrefixes)
                || !finalPath.Equals(candidate.CanonicalPath, StringComparison.OrdinalIgnoreCase))
            {
                skippedCount++;
                AddBoundedDetail(details, $"Skipped '{candidate.RelativeName}' (canonical path changed after preview).");
                continue;
            }

            // R-011C-04: Revalidate ALL applicable eligibility conditions immediately before deletion on THIS verified exclusive handle!
            byte[] currentHeader = Array.Empty<byte>();
            if (fileSize > 0 && !TryReadLeadingBytes(handle, (int)Math.Min(fileSize, ContentProbeBytes), out currentHeader))
            {
                skippedCount++;
                AddBoundedDetail(details, $"Skipped '{candidate.RelativeName}' (unable to inspect file content on exclusive handle before deletion).");
                continue;
            }

            string finalFileName = Path.GetFileName(finalPath);
            if (!TryClassifyPositiveEligibility(finalFileName, candidate.RelativeName, info.FileAttributes, fileSize, currentHeader, out _))
            {
                skippedCount++;
                AddBoundedDetail(details, $"Skipped '{candidate.RelativeName}' (file no longer satisfies eligibility criteria on exclusive handle revalidation).");
                continue;
            }

            // Atomic handle-based deletion: sets delete disposition directly on the validated exclusive handle.
            bool deleted;
            int deleteErr = 0;
            if (_deleteDispositionOverride is not null)
            {
                deleted = _deleteDispositionOverride(candidate, handle);
                if (!deleted)
                {
                    deleteErr = 5;
                }
            }
            else
            {
                var disposition = new FileDispositionInfo { DeleteFile = true };
                deleted = SetFileInformationByHandle(handle, FileDispositionInfoClass, ref disposition, Marshal.SizeOf<FileDispositionInfo>());
                if (!deleted)
                {
                    deleteErr = Marshal.GetLastWin32Error();
                }
            }

            if (!deleted)
            {
                failedCount++;
                AddBoundedDetail(details, $"Failed to delete '{candidate.RelativeName}' (Win32 error {deleteErr}).");
                continue;
            }

            deletedCount++;
            deletedBytes += candidate.SizeBytes;
        }

        return new TempCleanupDeletionOutcome(deletedCount, deletedBytes, skippedCount, failedCount, details);
    }

    internal List<string> ResolveValidatedAllowlistedRoots(out List<string> notes)
    {
        notes = new List<string>();
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_explicitTestRoots is not null)
        {
            foreach (string rawRoot in _explicitTestRoots)
            {
                if (TryValidateRootDirectory(
                        rawRoot,
                        enforceVerifiedLocalAppDataTemp: false,
                        expectedLocalAppDataPath: null,
                        userProfilePath: null,
                        out string canonical,
                        out string? rejectReason))
                {
                    if (seen.Add(canonical)) result.Add(canonical);
                }
                else if (!string.IsNullOrWhiteSpace(rejectReason))
                {
                    notes.Add(rejectReason);
                }
            }
            return result;
        }

        string? localAppData = _localAppDataOverride is not null
            ? _localAppDataOverride()
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string? userProfile = _userProfileOverride is not null
            ? _userProfileOverride()
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        string? verifiedCanonicalLocalTemp = null;
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string localTemp = Path.Combine(localAppData, "Temp");
            if (TryValidateRootDirectory(
                    localTemp,
                    enforceVerifiedLocalAppDataTemp: true,
                    expectedLocalAppDataPath: localAppData,
                    userProfilePath: userProfile,
                    out string canonicalLocal,
                    out string? rejectReason))
            {
                verifiedCanonicalLocalTemp = canonicalLocal;
                if (seen.Add(canonicalLocal)) result.Add(canonicalLocal);
            }
            else if (!string.IsNullOrWhiteSpace(rejectReason))
            {
                notes.Add(rejectReason);
            }
        }
        else
        {
            notes.Add("Unable to resolve LocalApplicationData Known Folder; no temporary cleanup roots were allowlisted.");
        }

        // V-27: Never trust %TEMP% or %TMP% environment-variable overrides to expand cleanup roots.
        string? envTemp = _envTempOverride is not null
            ? _envTempOverride()
            : Environment.GetEnvironmentVariable("TEMP");
        if (!string.IsNullOrWhiteSpace(envTemp))
        {
            string? normalizedEnv = null;
            try { normalizedEnv = Path.GetFullPath(envTemp).TrimEnd(Path.DirectorySeparatorChar); } catch { }
            if (verifiedCanonicalLocalTemp is null
                || !string.Equals(normalizedEnv, verifiedCanonicalLocalTemp, StringComparison.OrdinalIgnoreCase))
            {
                notes.Add($"Ignored %TEMP% environment override ('{envTemp}'): VERGIL restricts temporary cleanup strictly to the verified LocalApplicationData\\Temp directory.");
            }
        }

        return result;
    }

    internal static bool TryValidateRootDirectory(
        string candidateDir,
        bool enforceVerifiedLocalAppDataTemp,
        string? expectedLocalAppDataPath,
        string? userProfilePath,
        out string canonicalPath,
        out string? rejectReason)
    {
        canonicalPath = string.Empty;
        rejectReason = null;

        if (string.IsNullOrWhiteSpace(candidateDir) || !Directory.Exists(candidateDir))
        {
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidateDir).TrimEnd(Path.DirectorySeparatorChar);
        }
        catch
        {
            rejectReason = $"Invalid temporary root path '{candidateDir}'.";
            return false;
        }

        // Reject reparse points anywhere in the root directory chain.
        if (HasReparsePointInChain(fullPath))
        {
            rejectReason = $"Rejected temporary root '{fullPath}' because a reparse point/junction was detected in its path.";
            return false;
        }

        using SafeFileHandle dirHandle = CreateFileW(
            fullPath,
            FileReadAttributes,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);

        if (dirHandle.IsInvalid || !TryGetCanonicalFinalPath(dirHandle, out string resolved))
        {
            rejectReason = $"Unable to resolve canonical final path for '{fullPath}'.";
            return false;
        }

        resolved = resolved.TrimEnd(Path.DirectorySeparatorChar);
        string lowerWithSlash = resolved.ToLowerInvariant() + @"\";

        foreach (string forbidden in ForbiddenPathSegments)
        {
            if (lowerWithSlash.Contains(forbidden, StringComparison.Ordinal))
            {
                rejectReason = $"Rejected protected directory '{resolved}'.";
                return false;
            }
        }

        if (enforceVerifiedLocalAppDataTemp)
        {
            if (string.IsNullOrWhiteSpace(userProfilePath) || string.IsNullOrWhiteSpace(expectedLocalAppDataPath))
            {
                rejectReason = "Unable to resolve current user profile or LocalApplicationData directory.";
                return false;
            }

            if (HasReparsePointInChain(Path.GetFullPath(expectedLocalAppDataPath)))
            {
                rejectReason = $"Rejected LocalApplicationData path '{expectedLocalAppDataPath}' because a reparse point was detected.";
                return false;
            }

            string userPrefix = EnsureTrailingSlash(Path.GetFullPath(userProfilePath));
            if (!resolved.StartsWith(userPrefix, StringComparison.OrdinalIgnoreCase))
            {
                rejectReason = $"Rejected '{resolved}' because it is outside the current user's profile.";
                return false;
            }

            // V-27: Do NOT treat an arbitrary directory merely named "Temp" or "Tmp" as safe.
            // Require an EXACT canonical match to <VerifiedLocalApplicationData>\Temp!
            using SafeFileHandle localAppHandle = CreateFileW(
                Path.GetFullPath(expectedLocalAppDataPath),
                FileReadAttributes,
                FileShareRead | FileShareWrite | FileShareDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);

            if (localAppHandle.IsInvalid || !TryGetCanonicalFinalPath(localAppHandle, out string canonicalLocalApp))
            {
                rejectReason = "Unable to resolve canonical LocalApplicationData directory.";
                return false;
            }

            string expectedCanonicalTemp = Path.Combine(
                canonicalLocalApp.TrimEnd(Path.DirectorySeparatorChar),
                "Temp");

            if (!resolved.Equals(expectedCanonicalTemp, StringComparison.OrdinalIgnoreCase))
            {
                rejectReason = $"Rejected '{resolved}': only the verified LocalApplicationData\\Temp directory ('{expectedCanonicalTemp}') is eligible.";
                return false;
            }
        }

        canonicalPath = resolved;
        return true;
    }

    private CandidateInspectionResult InspectCandidateForPreview(
        string filePath,
        string rootPrefix,
        string dirLabel,
        DateTimeOffset nowUtc)
    {
        string fileName = Path.GetFileName(filePath);
        bool protectedNameOrExt = IsProtectedFileNameOrExtension(fileName);

        ByHandleFileInformation info;
        string canonicalPath;
        DateTimeOffset lastWriteUtc;
        long sizeBytes;
        string relName;
        byte[] headerBytes = Array.Empty<byte>();

        // Open with FILE_READ_ATTRIBUTES | FILE_READ_DATA and FILE_FLAG_OPEN_REPARSE_POINT so metadata
        // and content-signature inspection operate on the exact same verified open handle.
        // Scoped explicitly so the read handle is closed BEFORE the exclusive lock probe below!
        using (SafeFileHandle handle = CreateFileW(
            filePath,
            FileReadAttributes | FileReadData,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint,
            IntPtr.Zero))
        {
            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                return err is 5 or 32 or 33
                    ? new CandidateInspectionResult(InspectionKind.ExcludedLocked, null)
                    : new CandidateInspectionResult(InspectionKind.ExcludedProtected, null);
            }

            if (!GetFileInformationByHandle(handle, out info))
            {
                return new CandidateInspectionResult(InspectionKind.ExcludedProtected, null);
            }

            if ((info.FileAttributes & FileAttributeReparsePoint) != 0 || info.NumberOfLinks != 1)
            {
                return new CandidateInspectionResult(InspectionKind.ExcludedReparseOrHardLink, null);
            }

            if ((info.FileAttributes & (FileAttributeDirectory | FileAttributeSystem | FileAttributeReadOnly | FileAttributeOffline | FileAttributeEncrypted)) != 0)
            {
                return new CandidateInspectionResult(InspectionKind.ExcludedProtected, null);
            }

            if (!TryGetCanonicalFinalPath(handle, out canonicalPath)
                || !canonicalPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return new CandidateInspectionResult(InspectionKind.ExcludedReparseOrHardLink, null);
            }

            sizeBytes = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
            if (protectedNameOrExt)
            {
                return new CandidateInspectionResult(InspectionKind.ExcludedProtected, null, sizeBytes);
            }

            lastWriteUtc = FileTimeToDateTimeOffset(info.LastWriteTime);
            relName = canonicalPath[rootPrefix.Length..];

            if (nowUtc - lastWriteUtc < _minFileAge)
            {
                return new CandidateInspectionResult(InspectionKind.ExcludedRecent, null, sizeBytes);
            }

            // Read leading content bytes on this exact open handle for content inspection.
            if (sizeBytes > 0)
            {
                if (!TryReadLeadingBytes(handle, (int)Math.Min(sizeBytes, ContentProbeBytes), out headerBytes))
                {
                    return new CandidateInspectionResult(InspectionKind.ExcludedUnclassifiedOrPersonal, null, sizeBytes);
                }
            }
        }

        // Conservative candidate discovery using contextual temporary-artifact indicators.
        // Indicators never claim a file has no personal value; candidates default to unselected for explicit user review.
        if (!TryClassifyPositiveEligibility(
                fileName,
                relName,
                info.FileAttributes,
                sizeBytes,
                headerBytes,
                out string eligibilityClass))
        {
            return new CandidateInspectionResult(InspectionKind.ExcludedUnclassifiedOrPersonal, null, sizeBytes);
        }

        // Non-destructive exclusive-share probe so currently open/locked files are excluded from preview.
        // Note: DELETE access is required so Windows NTFS actually enforces sharing violations (FILE_READ_ATTRIBUTES alone bypasses FileShare.None).
        using SafeFileHandle lockProbe = CreateFileW(
            canonicalPath,
            DeleteRight | FileReadAttributes,
            dwShareMode: 0,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint,
            IntPtr.Zero);

        if (lockProbe.IsInvalid)
        {
            return new CandidateInspectionResult(InspectionKind.ExcludedLocked, null, sizeBytes);
        }

        ulong fileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;

        return new CandidateInspectionResult(
            InspectionKind.Eligible,
            new TempFileCandidate(
                CandidateId: $"{info.VolumeSerialNumber:X8}-{fileIndex:X16}",
                DirectoryLabel: dirLabel,
                RelativeName: relName,
                CanonicalPath: canonicalPath,
                SizeBytes: sizeBytes,
                LastWriteUtc: lastWriteUtc,
                VolumeSerial: info.VolumeSerialNumber,
                FileIndex: fileIndex,
                EligibilityClass: eligibilityClass,
                DefaultSelected: false),
            sizeBytes);
    }

    /// <summary>
    /// Evaluates conservative contextual candidate categories inside verified %LOCALAPPDATA%\Temp (011C-R2).
    /// Treats temporary attributes, recognized cache subdirectories, diagnostic log patterns, extensions,
    /// and content inspection strictly as contextual discovery indicators — NOT proof that a file has no
    /// personal value. All discovered candidates default to unselected for explicit user inspection and selection.
    /// </summary>
    internal static bool TryClassifyPositiveEligibility(
        string fileName,
        string relativePath,
        uint fileAttributes,
        long sizeBytes,
        ReadOnlySpan<byte> headerBytes,
        out string eligibilityClass)
    {
        eligibilityClass = string.Empty;

        if (string.IsNullOrWhiteSpace(fileName) || IsProtectedFileNameOrExtension(fileName))
        {
            return false;
        }

        // Reject files matching known personal/document/image/media/archive/binary/database/key signatures,
        // even if renamed with a temporary extension or attribute.
        if (headerBytes.Length > 0 && HasDisallowedContentSignature(headerBytes))
        {
            return false;
        }

        string ext = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(ext))
        {
            return false;
        }

        // Indicator 1: Zero-byte temporary stub meeting minimum age.
        if (sizeBytes == 0 && (ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase) || ext.Equals(".temp", StringComparison.OrdinalIgnoreCase)))
        {
            eligibilityClass = ClassEmptyOrphanedTempStub;
            return true;
        }

        // Indicator 2: OS-marked FILE_ATTRIBUTE_TEMPORARY artifact with supplementary temp extension.
        bool hasTemporaryAttribute = (fileAttributes & FileAttributeTemporary) != 0;
        if (hasTemporaryAttribute && SupplementaryTempExtensions.Contains(ext))
        {
            eligibilityClass = ClassOsTemporaryAttribute;
            return true;
        }

        // Indicator 3: Recognized machine-generated Windows / installer / diagnostic temporary log (plain text).
        if (ext.Equals(".log", StringComparison.OrdinalIgnoreCase)
            && IsKnownMachineDiagnosticLogName(fileName)
            && LooksLikePlainTextLog(headerBytes))
        {
            eligibilityClass = ClassKnownMachineLog;
            return true;
        }

        // Indicator 4: File inside a recognized temporary cache subdirectory with supplementary temp/cache/log extension.
        if (IsInsideRecognizedTempCacheSubdir(relativePath)
            && SupplementaryCacheSubdirExtensions.Contains(ext))
        {
            if (ext.Equals(".log", StringComparison.OrdinalIgnoreCase) && !LooksLikePlainTextLog(headerBytes))
            {
                return false;
            }

            eligibilityClass = ClassVerifiedTempCacheSubdir;
            return true;
        }

        // Conservative default: skip unclassified files rather than discovering by extension alone.
        return false;
    }

    internal static bool HasDisallowedContentSignature(ReadOnlySpan<byte> header)
    {
        if (header.IsEmpty) return false;

        // PDF (%PDF-)
        if (StartsWithBytes(header, "%PDF-"u8)) return true;

        // ZIP / OOXML (.docx, .xlsx, .pptx, .odt, .ods, .jar, .zip)
        if (header.Length >= 4 && header[0] == 0x50 && header[1] == 0x4B
            && ((header[2] == 0x03 && header[3] == 0x04)
                || (header[2] == 0x05 && header[3] == 0x06)
                || (header[2] == 0x07 && header[3] == 0x08)))
        {
            return true;
        }

        // OLE2 legacy Office (.doc, .xls, .ppt, .msg)
        if (StartsWithBytes(header, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1])) return true;

        // RTF ({\rtf)
        if (StartsWithBytes(header, "{\\rtf"u8)) return true;

        // JPEG (FF D8 FF)
        if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF) return true;

        // PNG
        if (StartsWithBytes(header, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return true;

        // GIF
        if (StartsWithBytes(header, "GIF87a"u8) || StartsWithBytes(header, "GIF89a"u8)) return true;

        // BMP (BM + plausible header size >= 26)
        if (header.Length >= 18 && header[0] == (byte)'B' && header[1] == (byte)'M'
            && header[14] is 12 or 40 or 52 or 56 or 108 or 124 && header[15] == 0 && header[16] == 0 && header[17] == 0)
        {
            return true;
        }

        // TIFF (II*\0 or MM\0*)
        if (StartsWithBytes(header, [0x49, 0x49, 0x2A, 0x00]) || StartsWithBytes(header, [0x4D, 0x4D, 0x00, 0x2A])) return true;

        // RIFF container (WebP, WAV, AVI)
        if (header.Length >= 12 && StartsWithBytes(header, "RIFF"u8)) return true;

        // ISO BMFF (MP4, MOV, HEIC, HEIF, M4A) - "ftyp" at offset 4
        if (header.Length >= 8 && header[4] == (byte)'f' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p') return true;

        // PSD, FLAC, OGG, MP3/ID3, MKV/WebM
        if (StartsWithBytes(header, "8BPS"u8)
            || StartsWithBytes(header, "fLaC"u8)
            || StartsWithBytes(header, "OggS"u8)
            || StartsWithBytes(header, "ID3"u8)
            || StartsWithBytes(header, [0x1A, 0x45, 0xDF, 0xA3]))
        {
            return true;
        }

        // Archives: 7z, RAR, GZIP, BZIP2, XZ, ZSTD, CAB, TAR (ustar at 257)
        if (StartsWithBytes(header, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C])
            || StartsWithBytes(header, [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07])
            || StartsWithBytes(header, [0x1F, 0x8B])
            || StartsWithBytes(header, "BZh"u8)
            || StartsWithBytes(header, [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00])
            || StartsWithBytes(header, [0x28, 0xB5, 0x2F, 0xFD])
            || StartsWithBytes(header, "MSCF"u8))
        {
            return true;
        }

        if (header.Length >= 262 && header.Slice(257, 5).SequenceEqual("ustar"u8))
        {
            return true;
        }

        // SQLite database / KeePass database
        if (StartsWithBytes(header, "SQLite format 3\0"u8)
            || StartsWithBytes(header, [0x03, 0xD9, 0xA2, 0x9A]))
        {
            return true;
        }

        // Windows PE executable / DLL (MZ) or ELF
        if ((header.Length >= 2 && header[0] == (byte)'M' && header[1] == (byte)'Z')
            || StartsWithBytes(header, [0x7F, 0x45, 0x4C, 0x46]))
        {
            return true;
        }

        // PEM / PGP keys or certificates, XML / HTML documents
        ReadOnlySpan<byte> trimmed = TrimLeadingUtf8BomAndWhitespace(header);
        if (StartsWithBytes(trimmed, "-----BEGIN "u8)
            || StartsWithAsciiIgnoreCase(trimmed, "<?xml")
            || StartsWithAsciiIgnoreCase(trimmed, "<!doctype")
            || StartsWithAsciiIgnoreCase(trimmed, "<html"))
        {
            return true;
        }

        return false;
    }

    private static bool LooksLikePlainTextLog(ReadOnlySpan<byte> header)
    {
        if (header.IsEmpty)
        {
            return true;
        }

        if (header.Length >= 2 && ((header[0] == 0xFF && header[1] == 0xFE) || (header[0] == 0xFE && header[1] == 0xFF)))
        {
            return true;
        }

        foreach (byte b in header)
        {
            if (b == 0x00)
            {
                return false;
            }
            if (b < 0x20 && b != (byte)'\r' && b != (byte)'\n' && b != (byte)'\t' && b != 0x0C)
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsKnownMachineDiagnosticLogName(string fileName) =>
        KnownMachineLogRegex().IsMatch(fileName);

    private static bool IsInsideRecognizedTempCacheSubdir(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        int sep = relativePath.IndexOf(Path.DirectorySeparatorChar);
        if (sep <= 0)
        {
            return false;
        }

        string topDir = relativePath[..sep];
        return RecognizedTempCacheSubdirs.Contains(topDir);
    }

    private static bool StartsWithBytes(ReadOnlySpan<byte> data, ReadOnlySpan<byte> prefix) =>
        data.Length >= prefix.Length && data[..prefix.Length].SequenceEqual(prefix);

    private static ReadOnlySpan<byte> TrimLeadingUtf8BomAndWhitespace(ReadOnlySpan<byte> data)
    {
        int i = 0;
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
        {
            i = 3;
        }
        while (i < data.Length && data[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            i++;
        }
        return data[i..];
    }

    private static bool StartsWithAsciiIgnoreCase(ReadOnlySpan<byte> data, string asciiPrefix)
    {
        if (data.Length < asciiPrefix.Length) return false;
        for (int i = 0; i < asciiPrefix.Length; i++)
        {
            byte b = data[i];
            char c = (char)(b is >= (byte)'A' and <= (byte)'Z' ? b + 32 : b);
            if (c != char.ToLowerInvariant(asciiPrefix[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryReadLeadingBytes(SafeFileHandle handle, int maxBytes, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (maxBytes <= 0) return true;

        byte[] buffer = new byte[maxBytes];
        if (!ReadFile(handle, buffer, (uint)maxBytes, out uint bytesRead, IntPtr.Zero))
        {
            return false;
        }

        if (bytesRead == maxBytes)
        {
            bytes = buffer;
        }
        else
        {
            bytes = new byte[bytesRead];
            Buffer.BlockCopy(buffer, 0, bytes, 0, (int)bytesRead);
        }
        return true;
    }

    private static bool TryValidateDirectoryHandle(string dirPath, string canonicalRoot, out string canonicalDir)
    {
        canonicalDir = string.Empty;
        using SafeFileHandle handle = CreateFileW(
            dirPath,
            FileReadAttributes,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);

        if (handle.IsInvalid) return false;
        if (!GetFileInformationByHandle(handle, out ByHandleFileInformation info)) return false;
        if ((info.FileAttributes & FileAttributeDirectory) == 0 || (info.FileAttributes & FileAttributeReparsePoint) != 0)
        {
            return false;
        }
        if (!TryGetCanonicalFinalPath(handle, out string finalPath)) return false;

        finalPath = finalPath.TrimEnd(Path.DirectorySeparatorChar);
        if (!finalPath.Equals(canonicalRoot, StringComparison.OrdinalIgnoreCase)
            && !finalPath.StartsWith(EnsureTrailingSlash(canonicalRoot), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        canonicalDir = finalPath;
        return true;
    }

    private static bool IsProtectedFileNameOrExtension(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return true;
        if (fileName.StartsWith("~$", StringComparison.Ordinal)
            || fileName.StartsWith("vergil", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("ntuser", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("autosave", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("recovery", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("backup", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string ext = Path.GetExtension(fileName);
        return !string.IsNullOrEmpty(ext) && ProtectedExtensions.Contains(ext);
    }

    private static bool HasReparsePointInChain(string fullPath)
    {
        try
        {
            var dir = new DirectoryInfo(fullPath);
            while (dir is not null)
            {
                if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
                dir = dir.Parent;
            }
            return false;
        }
        catch
        {
            return true; // Fail closed
        }
    }

    private static bool IsReparsePointPath(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true; // Fail closed
        }
    }

    private static bool IsPathStrictlyInsideRoots(string canonicalPath, IReadOnlyList<string> rootPrefixes)
    {
        foreach (string prefix in rootPrefixes)
        {
            if (canonicalPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && canonicalPath.Length > prefix.Length)
            {
                return true;
            }
        }
        return false;
    }

    private static string EnsureTrailingSlash(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static void AddBoundedDetail(List<string> details, string line)
    {
        if (details.Count < 25)
        {
            details.Add(line);
        }
    }

    private static bool TryGetCanonicalFinalPath(SafeFileHandle handle, out string normalizedPath)
    {
        normalizedPath = string.Empty;
        var sb = new StringBuilder(512);
        uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, FileNameNormalized);
        if (len == 0)
        {
            return false;
        }

        if (len >= sb.Capacity)
        {
            sb = new StringBuilder((int)len + 1);
            len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, FileNameNormalized);
            if (len == 0 || len >= sb.Capacity) return false;
        }

        string raw = sb.ToString(0, (int)len);
        if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return false; // Reject network UNC shares
        }
        if (raw.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            raw = raw[4..];
        }

        normalizedPath = raw;
        return true;
    }

    private static DateTimeOffset FileTimeToDateTimeOffset(FileTime ft)
    {
        long ticks = ((long)ft.DateTimeHigh << 32) | ft.DateTimeLow;
        return DateTimeOffset.FromFileTime(ticks).ToUniversalTime();
    }

    [GeneratedRegex(@"^(?:MSI[0-9A-Fa-f]{3,16}|dd_[A-Za-z0-9_.\-]+|aria-debug-[A-Za-z0-9_.\-]+|winget-[A-Za-z0-9_.\-]+|wmsetup[A-Za-z0-9_.\-]*|setupact|setuperr|EdgeUpdate[A-Za-z0-9_.\-]*|MicrosoftEdgeUpdate[A-Za-z0-9_.\-]*|ChromeUpdate[A-Za-z0-9_.\-]*|OneDrive[A-Za-z0-9_.\-]*)\.log$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KnownMachineLogRegex();

    [GeneratedRegex(@"^[0-9A-Fa-f]{8}-[0-9A-Fa-f]{16}$", RegexOptions.CultureInvariant)]
    private static partial Regex CandidateIdRegex();

    private enum InspectionKind
    {
        Eligible,
        ExcludedRecent,
        ExcludedLocked,
        ExcludedReparseOrHardLink,
        ExcludedProtected,
        ExcludedUnclassifiedOrPersonal
    }

    private readonly record struct CandidateInspectionResult(InspectionKind Kind, TempFileCandidate? Candidate, long? ObservedSizeBytes = null);

    private const uint DeleteRight = 0x00010000;
    private const uint FileReadData = 0x00000001;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileNameNormalized = 0x0;

    private const uint FileAttributeReadOnly = 0x00000001;
    private const uint FileAttributeSystem = 0x00000004;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeTemporary = 0x00000100;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileAttributeOffline = 0x00001000;
    private const uint FileAttributeEncrypted = 0x00004000;
    private const int FileDispositionInfoClass = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint DateTimeLow;
        public uint DateTimeHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public FileTime CreationTime;
        public FileTime LastAccessTime;
        public FileTime LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo
    {
        [MarshalAs(UnmanagedType.U1)]
        public bool DeleteFile;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(
        SafeFileHandle hFile,
        [Out] byte[] lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        StringBuilder lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle hFile,
        int fileInformationClass,
        ref FileDispositionInfo lpFileInformation,
        int dwBufferSize);
}
