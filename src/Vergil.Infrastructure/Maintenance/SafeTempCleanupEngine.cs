using System.IO;
using System.Runtime.InteropServices;
using System.Text;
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
/// Hardened standard-user temporary file preview and deletion engine.
/// - Operates strictly inside explicitly allowlisted current-user temporary directories (never system dirs,
///   personal documents, Downloads, browser profiles, Prefetch, or registry).
/// - Excludes symbolic links, junctions, reparse points, hard-linked files (nNumberOfLinks != 1),
///   locked/active files, recently modified files (<15 min default), and protected/critical extensions.
/// - Uses Win32 handle-based validation and deletion (CreateFileW with dwShareMode=0 + FILE_FLAG_OPEN_REPARSE_POINT,
///   GetFileInformationByHandle identity + size + timestamp verification, GetFinalPathNameByHandleW containment check,
///   and SetFileInformationByHandle(FileDispositionInfo) deletion on that exact open handle) to prevent TOCTOU races.
/// - Never recursively deletes directories or deletes any allowlisted root directory.
/// </summary>
public sealed class SafeTempCleanupEngine
{
    public static readonly TimeSpan DefaultMinFileAge = TimeSpan.FromMinutes(15);
    private const int MaxPreviewSampleCandidates = 60;
    private const int MaxCandidatesPerRun = 10_000;

    private static readonly HashSet<string> ProtectedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".msi", ".msix", ".msp", ".com", ".scr",
        ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".js", ".wsf", ".reg",
        ".ini", ".inf", ".cat", ".dat", ".db", ".sqlite", ".sqlite3",
        ".sqlite-wal", ".sqlite-shm", ".db-wal", ".db-shm",
        ".lock", ".lck", ".lnk", ".url", ".pfx", ".cer", ".key", ".kdbx"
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

    public SafeTempCleanupEngine(
        IReadOnlyList<string>? explicitTestRoots = null,
        TimeSpan? minFileAge = null,
        Func<DateTimeOffset>? clock = null)
    {
        _explicitTestRoots = explicitTestRoots;
        _minFileAge = minFileAge ?? DefaultMinFileAge;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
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
        long totalBytes = 0;

        foreach (string root in canonicalRoots)
        {
            string rootPrefix = EnsureTrailingSlash(root);
            string dirLabel = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(dirLabel)) dirLabel = root;

            var dirQueue = new Queue<string>();
            dirQueue.Enqueue(root);

            while (dirQueue.Count > 0 && approved.Count < MaxCandidatesPerRun)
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
                    if (approved.Count >= MaxCandidatesPerRun)
                    {
                        notes.Add($"Preview reached safety cap of {MaxCandidatesPerRun:N0} files per run.");
                        break;
                    }

                    CandidateInspectionResult inspected = InspectCandidateForPreview(file, rootPrefix, dirLabel, nowUtc);
                    switch (inspected.Kind)
                    {
                        case InspectionKind.Eligible when inspected.Candidate is not null:
                            approved.Add(inspected.Candidate);
                            totalBytes += inspected.Candidate.SizeBytes;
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
                    }
                }
            }
        }

        notes.Add($"Minimum file age before cleanup: {(int)_minFileAge.TotalMinutes} minute(s). Active, locked, protected, reparse-point, and hard-linked files are automatically excluded.");
        notes.Add("Deletion removes only the individually approved files after re-verifying file identity, canonical containment, size, and modification timestamp on an exclusive file handle.");

        var preview = new TempCleanupPreview(
            PreviewId: Guid.NewGuid().ToString("N")[..12],
            CreatedAtUtc: nowUtc,
            ScannedRoots: canonicalRoots,
            EligibleFileCount: approved.Count,
            EstimatedRecoverableBytes: totalBytes,
            ExcludedActiveOrRecentCount: excludedRecent,
            ExcludedLockedCount: excludedLocked,
            ExcludedReparseOrHardLinkCount: excludedReparseOrHardLink,
            ExcludedProtectedCount: excludedProtected,
            SampleCandidates: approved.OrderByDescending(c => c.SizeBytes).Take(MaxPreviewSampleCandidates).ToList(),
            Notes: notes);

        return (preview, approved, canonicalRoots);
    }

    internal TempCleanupDeletionOutcome DeleteApprovedCandidates(
        IReadOnlyList<TempFileCandidate> approvedCandidates,
        IReadOnlyList<string> canonicalRoots,
        Action<int>? reportProgressPercent = null)
    {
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

            // Open with dwShareMode = 0 (exclusive: rejects locked/active files) and FILE_FLAG_OPEN_REPARSE_POINT (never follows symlinks).
            using SafeFileHandle handle = CreateFileW(
                candidate.CanonicalPath,
                DeleteRight | FileReadAttributes,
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
            bool attrsBad = (info.FileAttributes & (FileAttributeDirectory | FileAttributeReparsePoint | FileAttributeSystem | FileAttributeReadOnly | FileAttributeOffline)) != 0;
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
                || lastWriteUtc != candidate.LastWriteUtc)
            {
                skippedCount++;
                AddBoundedDetail(details, $"Skipped '{candidate.RelativeName}' (file was modified or replaced after preview).");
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

            // Atomic handle-based deletion: sets delete disposition directly on the validated exclusive handle.
            var disposition = new FileDispositionInfo { DeleteFile = true };
            if (!SetFileInformationByHandle(handle, FileDispositionInfoClass, ref disposition, Marshal.SizeOf<FileDispositionInfo>()))
            {
                int err = Marshal.GetLastWin32Error();
                failedCount++;
                AddBoundedDetail(details, $"Failed to delete '{candidate.RelativeName}' (Win32 error {err}).");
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
                if (TryValidateRootDirectory(rawRoot, enforceUserProfileBoundary: false, out string canonical, out string? rejectReason))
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

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string localTemp = Path.Combine(localAppData, "Temp");
            if (TryValidateRootDirectory(localTemp, enforceUserProfileBoundary: true, out string canonicalLocal, out string? rejectReason))
            {
                if (seen.Add(canonicalLocal)) result.Add(canonicalLocal);
            }
            else if (!string.IsNullOrWhiteSpace(rejectReason))
            {
                notes.Add(rejectReason);
            }
        }

        string? envTemp = Environment.GetEnvironmentVariable("TEMP");
        if (!string.IsNullOrWhiteSpace(envTemp))
        {
            if (TryValidateRootDirectory(envTemp, enforceUserProfileBoundary: true, out string canonicalEnv, out string? rejectReason))
            {
                if (seen.Add(canonicalEnv)) result.Add(canonicalEnv);
            }
            else if (!string.IsNullOrWhiteSpace(rejectReason))
            {
                notes.Add($"Skipped %TEMP% override: {rejectReason}");
            }
        }

        return result;
    }

    private static bool TryValidateRootDirectory(
        string candidateDir,
        bool enforceUserProfileBoundary,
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

        if (enforceUserProfileBoundary)
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(userProfile))
            {
                rejectReason = "Unable to resolve current user profile directory.";
                return false;
            }

            string userPrefix = EnsureTrailingSlash(Path.GetFullPath(userProfile));
            if (!resolved.StartsWith(userPrefix, StringComparison.OrdinalIgnoreCase))
            {
                rejectReason = $"Rejected '{resolved}' because it is outside the current user's profile.";
                return false;
            }

            string leaf = Path.GetFileName(resolved);
            if (!leaf.Equals("Temp", StringComparison.OrdinalIgnoreCase)
                && !leaf.Equals("Tmp", StringComparison.OrdinalIgnoreCase))
            {
                rejectReason = $"Rejected '{resolved}' because only dedicated Temp directories are allowlisted.";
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
        if (IsProtectedFileNameOrExtension(fileName))
        {
            return new CandidateInspectionResult(InspectionKind.ExcludedProtected, null);
        }

        using SafeFileHandle handle = CreateFileW(
            filePath,
            FileReadAttributes,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            return err is 5 or 32 or 33
                ? new CandidateInspectionResult(InspectionKind.ExcludedLocked, null)
                : new CandidateInspectionResult(InspectionKind.ExcludedProtected, null);
        }

        if (!GetFileInformationByHandle(handle, out ByHandleFileInformation info))
        {
            return new CandidateInspectionResult(InspectionKind.ExcludedProtected, null);
        }

        if ((info.FileAttributes & FileAttributeReparsePoint) != 0 || info.NumberOfLinks != 1)
        {
            return new CandidateInspectionResult(InspectionKind.ExcludedReparseOrHardLink, null);
        }

        if ((info.FileAttributes & (FileAttributeDirectory | FileAttributeSystem | FileAttributeReadOnly | FileAttributeOffline)) != 0)
        {
            return new CandidateInspectionResult(InspectionKind.ExcludedProtected, null);
        }

        if (!TryGetCanonicalFinalPath(handle, out string canonicalPath)
            || !canonicalPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return new CandidateInspectionResult(InspectionKind.ExcludedReparseOrHardLink, null);
        }

        DateTimeOffset lastWriteUtc = FileTimeToDateTimeOffset(info.LastWriteTime);
        if (nowUtc - lastWriteUtc < _minFileAge)
        {
            return new CandidateInspectionResult(InspectionKind.ExcludedRecent, null);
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
            return new CandidateInspectionResult(InspectionKind.ExcludedLocked, null);
        }

        long sizeBytes = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
        ulong fileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        string relName = canonicalPath[rootPrefix.Length..];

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
                FileIndex: fileIndex));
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
            || fileName.StartsWith("ntuser", StringComparison.OrdinalIgnoreCase))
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

    private enum InspectionKind
    {
        Eligible,
        ExcludedRecent,
        ExcludedLocked,
        ExcludedReparseOrHardLink,
        ExcludedProtected
    }

    private readonly record struct CandidateInspectionResult(InspectionKind Kind, TempFileCandidate? Candidate);

    private const uint DeleteRight = 0x00010000;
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
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileAttributeOffline = 0x00001000;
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
