#pragma once

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cstdint>
#include <functional>
#include <string>
#include <vector>

namespace vergil::launcher
{
    enum class SecurityDescriptorScope
    {
        ApplicationOwned,
        WindowsProgramFilesRoot,
        WindowsProgramDataRoot,
        WindowsDriveRoot
    };

    struct ProtectedPaths
    {
        std::wstring programFilesDir;
        std::wstring vergilDir;
        std::wstring desktopExe;
        std::wstring installDir;
        std::wstring launcherExe;
        std::wstring workerExe;
    };

    struct ValidatedWorkerArgs
    {
        std::wstring pipeName;
        std::wstring callerPid;
        DWORD callerPidValue = 0;
        std::wstring callerSid;
        std::wstring tokenFilePath;
        std::wstring tokenIdentity;
        std::wstring scope;
        std::wstring commandLine;
    };

    struct ContainedLaunchResult
    {
        bool succeeded = false;
        int exitCode = 0;
        DWORD win32Error = 0;
        std::wstring error;
    };

    struct WorkerContainmentOps
    {
        std::function<HANDLE()> createJobObject;
        std::function<BOOL(HANDLE, JOBOBJECT_EXTENDED_LIMIT_INFORMATION*)> configureJobObject;
        std::function<BOOL(const wchar_t*, wchar_t*, void*, const wchar_t*, STARTUPINFOW*, PROCESS_INFORMATION*)> createSuspendedProcess;
        std::function<BOOL(HANDLE, HANDLE)> assignProcessToJob;
        std::function<DWORD(HANDLE)> resumeMainThread;
        std::function<BOOL(HANDLE, UINT)> terminateProcess;
        std::function<DWORD(HANDLE, DWORD)> waitForSingleObject;
        std::function<BOOL(HANDLE, DWORD*)> getExitCodeProcess;
        std::function<BOOL(HANDLE)> closeHandle;

        static WorkerContainmentOps CreateDefaultWin32();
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

    // Evaluates a raw Windows security descriptor (OWNER + DACL) under the unified trusted-principal policy (V-03 / R-011A-04).
    // Fails closed on null/unreadable descriptors, untrusted owners, missing/null/empty DACLs, unsupported allow ACEs, or untrusted write grants.
    bool EvaluateSecurityDescriptorPolicy(
        PSID ownerSid,
        PACL dacl,
        SecurityDescriptorScope scope,
        const std::wstring& pathLabel,
        std::wstring& error);

    // Parses a raw Windows SDDL string into a binary security descriptor and evaluates it with EvaluateSecurityDescriptorPolicy (R-011A-04).
    bool EvaluateSddlSecurityDescriptorPolicy(
        const std::wstring& sddl,
        SecurityDescriptorScope scope,
        const std::wstring& pathLabel,
        std::wstring& error);

    // Verifies unified trusted-owner and trusted-write-principal NTFS security descriptor for a path (V-03).
    bool VerifySecurityDescriptor(
        const std::wstring& path,
        SecurityDescriptorScope scope,
        std::wstring& error);

    // Convenience alias enforcing strict ApplicationOwned policy.
    bool VerifyRestrictiveAcl(const std::wstring& path, std::wstring& error);

    // Verifies drive root, Program Files root, VERGIL parent directory, Elevated directory, launcher self-location,
    // required self-contained runtime files, and RECURSIVELY every file/subdirectory in Elevated (V-03).
    bool VerifyProtectedDeployment(const ProtectedPaths& paths, const std::wstring& currentExePath, std::wstring& error);

    // Strictly parses and validates the exact 6 IPC bootstrap arguments (--pipe, --caller-pid, --caller-sid, --token-file, --token-id, --scope).
    bool ValidateAndFormatWorkerArguments(
        int argc,
        const wchar_t* const* argv,
        const std::wstring& fixedWorkerExe,
        ValidatedWorkerArgs& out,
        std::wstring& error);

    // Appends launcher-verified caller creation time and token object identity to the final worker command line.
    std::wstring BuildFinalWorkerCommandLine(
        const ValidatedWorkerArgs& args,
        uint64_t callerCreationTime100ns);

    // V-04: Opens the bootstrap token file with FILE_FLAG_OPEN_REPARSE_POINT, verifies type, single-link, bounded size,
    // canonical path, owner SID, and restrictive DACL on THAT SAME HANDLE, and checks the creation-time identity.
    // Never deletes the file.
    bool VerifyBootstrapTokenFile(
        const std::wstring& tokenFilePath,
        const std::wstring& expectedCallerSid,
        const std::wstring& expectedIdentity,
        const std::wstring& callerLocalAppData,
        std::wstring& error);

    // V-13: Verifies that callerPid is a live, non-elevated process executing the expected protected desktop binary
    // under expectedCallerSid, and returns its exact 64-bit CreationTime to prevent PID reuse.
    bool VerifyCallerProcessIdentity(
        DWORD callerPid,
        const std::wstring& expectedCallerSid,
        const std::wstring& expectedDesktopExePath,
        bool requireTrustedDesktopAcl,
        uint64_t& outCreationTime100ns,
        std::wstring& callerLocalAppData,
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

    // V-15: Fail-closed contained worker launch using a Kill-On-Job-Close + Breakaway-OK Job Object.
    // Validates Job creation, configuration, suspended creation, job assignment, thread resumption, wait, and exit code.
    // Terminates and cleans up any uncontained suspended process if assignment or resumption fails; never resumes uncontained.
    ContainedLaunchResult LaunchContainedWorker(
        const std::wstring& workerExe,
        const std::wstring& commandLine,
        const std::wstring& workingDirectory,
        std::vector<wchar_t>& cleanEnvironment,
        const WorkerContainmentOps& ops);
}
