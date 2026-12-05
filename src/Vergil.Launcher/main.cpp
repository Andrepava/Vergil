#include "LauncherSecurity.h"

#include <shellapi.h>
#include <string>
#include <vector>

namespace
{
    bool IsProcessElevatedAdmin()
    {
        HANDLE token = nullptr;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
        {
            return false;
        }

        TOKEN_ELEVATION elevation{};
        DWORD cb = sizeof(elevation);
        bool elevated = GetTokenInformation(token, TokenElevation, &elevation, sizeof(elevation), &cb) != FALSE
            && elevation.TokenIsElevated != 0;
        CloseHandle(token);

        if (!elevated)
        {
            return false;
        }

        SID_IDENTIFIER_AUTHORITY ntAuthority = SECURITY_NT_AUTHORITY;
        PSID adminGroup = nullptr;
        if (!AllocateAndInitializeSid(
                &ntAuthority,
                2,
                SECURITY_BUILTIN_DOMAIN_RID,
                DOMAIN_ALIAS_RID_ADMINS,
                0, 0, 0, 0, 0, 0,
                &adminGroup))
        {
            return false;
        }

        BOOL isMember = FALSE;
        bool ok = CheckTokenMembership(nullptr, adminGroup, &isMember) != FALSE && isMember != FALSE;
        FreeSid(adminGroup);
        return ok;
    }

    bool GetCurrentExecutablePath(std::wstring& out)
    {
        std::vector<wchar_t> buf(1024, L'\0');
        DWORD len = GetModuleFileNameW(nullptr, buf.data(), static_cast<DWORD>(buf.size()));
        if (len == 0 || len >= buf.size())
        {
            return false;
        }
        out.assign(buf.data(), len);
        return true;
    }
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    // 1. Lock process-wide DLL search order strictly to System32 (paired with /DEPENDENTLOADFLAG:0x800).
    if (!SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32))
    {
        return 100;
    }

    // 2. Strictly require administrative elevation.
    if (!IsProcessElevatedAdmin())
    {
        return 101;
    }

    // 3. Resolve fixed protected Program Files installation paths from Windows Known Folders.
    vergil::launcher::ProtectedPaths paths{};
    std::wstring error;
    if (!vergil::launcher::ResolveFixedProtectedPaths(paths, error))
    {
        return 102;
    }

    std::wstring selfPath;
    if (!GetCurrentExecutablePath(selfPath))
    {
        return 103;
    }

    // 4. V-03: Verify unified trusted ownership, ancestors, launcher, worker, and ALL deployed dependencies recursively.
    if (!vergil::launcher::VerifyProtectedDeployment(paths, selfPath, error))
    {
        return 104;
    }

    // 5. Parse and strictly validate the exact 6 IPC bootstrap parameters (--pipe, --caller-pid, --caller-sid, --token-file, --token-id, --scope).
    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (argv == nullptr)
    {
        return 105;
    }

    vergil::launcher::ValidatedWorkerArgs validated{};
    bool argsOk = vergil::launcher::ValidateAndFormatWorkerArguments(
        argc,
        argv,
        paths.workerExe,
        validated,
        error);
    LocalFree(argv);

    if (!argsOk)
    {
        return 106;
    }

    // 6. V-13: Verify launching desktop process identity (installed Vergil.Desktop.exe, matching SID, non-elevated, creation time).
    std::wstring callerLocalAppData;
    uint64_t callerCreationTime100ns = 0;
    if (!vergil::launcher::VerifyCallerProcessIdentity(
            validated.callerPidValue,
            validated.callerSid,
            paths.desktopExe,
            true,
            callerCreationTime100ns,
            callerLocalAppData,
            error))
    {
        return 116;
    }

    // 7. V-04: Handle-bound verification of bootstrap token file (no reparse point, single-link, bounded size, owner/DACL, object identity).
    if (!vergil::launcher::VerifyBootstrapTokenFile(
            validated.tokenFilePath,
            validated.callerSid,
            validated.tokenIdentity,
            callerLocalAppData,
            error))
    {
        return 107;
    }

    // 8. Construct clean allowlisted child environment block strictly from Windows APIs (zero HKCU/caller inheritance).
    std::wstring sys32, winDir, pfDir, pf86Dir, progDataDir;
    if (!vergil::launcher::QueryTrustedSystemDirectories(sys32, winDir, pfDir, pf86Dir, progDataDir, error))
    {
        return 108;
    }

    std::vector<wchar_t> cleanEnv = vergil::launcher::BuildCleanEnvironmentBlock(
        sys32, winDir, pfDir, pf86Dir, progDataDir);

    std::wstring finalCmdLine = vergil::launcher::BuildFinalWorkerCommandLine(
        validated,
        callerCreationTime100ns);

    // 9. V-15: Fail-closed contained launch inside Kill-On-Job-Close + Breakaway-OK Job Object.
    //    Never resumes an uncontained worker; terminates and cleans up on any containment or resumption failure.
    vergil::launcher::WorkerContainmentOps ops = vergil::launcher::WorkerContainmentOps::CreateDefaultWin32();
    vergil::launcher::ContainedLaunchResult launchResult = vergil::launcher::LaunchContainedWorker(
        paths.workerExe,
        finalCmdLine,
        paths.installDir,
        cleanEnv,
        ops);

    return launchResult.exitCode;
}
