#pragma once

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <string>
#include <vector>

namespace vergil::launcher
{
    struct ProtectedPaths
    {
        std::wstring programFilesDir;
        std::wstring installDir;
        std::wstring launcherExe;
        std::wstring workerExe;
    };

    struct ValidatedWorkerArgs
    {
        std::wstring pipeName;
        std::wstring callerPid;
        std::wstring callerSid;
        std::wstring tokenFilePath;
        std::wstring commandLine;
    };

    // Derives the fixed protected installation paths strictly from Windows Known Folders (never environment variables).
    bool ResolveFixedProtectedPaths(ProtectedPaths& out, std::wstring& error);

    // Walks path and every parent directory; returns true (fail closed) on any reparse point or attribute read failure.
    bool HasReparsePointInPath(const std::wstring& path);

    // Verifies canonical final path of an existing file/directory matches expectedPath (case-insensitive) with no reparse points.
    bool VerifyCanonicalPathMatches(const std::wstring& existingPath, const std::wstring& expectedPath, bool isDirectory, std::wstring& error);

    // Returns true if mask grants any atomic write, delete, ACL-modification, ownership, or generic write/all right.
    // Legitimate read/execute/synchronize masks (e.g., FILE_GENERIC_READ | FILE_GENERIC_EXECUTE = 0x001200A9) return false.
    bool HasForbiddenUnprivilegedWriteMask(ACCESS_MASK mask);

    // Verifies NTFS DACL grants no write/modify/delete/ownership rights to Everyone, Authenticated Users, Builtin Users, or Interactive.
    bool VerifyRestrictiveAcl(const std::wstring& path, std::wstring& error);

    // Verifies launcher self-location, worker executable, and critical self-contained .NET runtime files inside the protected folder.
    bool VerifyProtectedDeployment(const ProtectedPaths& paths, const std::wstring& currentExePath, std::wstring& error);

    // Strictly parses and validates the exact 4 IPC bootstrap arguments; rejects unknown flags, duplicates, traversal, or malformed values.
    bool ValidateAndFormatWorkerArguments(
        int argc,
        const wchar_t* const* argv,
        const std::wstring& fixedWorkerExe,
        ValidatedWorkerArgs& out,
        std::wstring& error);

    // Builds a sorted UTF-16 double-NUL-terminated allowlisted environment block using only Windows API-derived system paths
    // and explicit CLR hardening overrides (zero inheritance of caller or HKCU environment variables).
    std::vector<wchar_t> BuildCleanEnvironmentBlock(
        const std::wstring& system32Dir,
        const std::wstring& windowsDir,
        const std::wstring& programFilesDir,
        const std::wstring& programFilesX86Dir,
        const std::wstring& programDataDir);

    // Helper to query Windows API-derived trusted system directories for BuildCleanEnvironmentBlock.
    bool QueryTrustedSystemDirectories(
        std::wstring& system32Dir,
        std::wstring& windowsDir,
        std::wstring& programFilesDir,
        std::wstring& programFilesX86Dir,
        std::wstring& programDataDir,
        std::wstring& error);
}
