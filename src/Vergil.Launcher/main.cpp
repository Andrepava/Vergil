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

    // 4. Verify launcher, fixed worker binary, self-contained runtime files, no reparse points, and restrictive NTFS ACLs.
    if (!vergil::launcher::VerifyProtectedDeployment(paths, selfPath, error))
    {
        return 104;
    }

    // 5. Parse and strictly validate the exact 4 IPC bootstrap parameters.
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

    // 6. Verify token file exists and has no reparse point in its directory chain.
    if (vergil::launcher::HasReparsePointInPath(validated.tokenFilePath))
    {
        return 107;
    }

    // 7. Construct clean allowlisted child environment block strictly from Windows APIs (zero HKCU/caller inheritance).
    std::wstring sys32, winDir, pfDir, pf86Dir, progDataDir;
    if (!vergil::launcher::QueryTrustedSystemDirectories(sys32, winDir, pfDir, pf86Dir, progDataDir, error))
    {
        return 108;
    }

    std::vector<wchar_t> cleanEnv = vergil::launcher::BuildCleanEnvironmentBlock(
        sys32, winDir, pfDir, pf86Dir, progDataDir);

    // 8. Bind child worker lifetime to a Job Object so Vergil.Elevated and any non-servicing children
    //    terminate automatically if the launcher exits. JOB_OBJECT_LIMIT_BREAKAWAY_OK allows ONLY
    //    authorized Windows servicing children (SFC/DISM) explicitly spawned with CREATE_BREAKAWAY_FROM_JOB
    //    to survive launcher/worker shutdown without leaving Windows servicing corrupted mid-operation.
    HANDLE job = CreateJobObjectW(nullptr, nullptr);
    if (job != nullptr)
    {
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limitInfo{};
        limitInfo.BasicLimitInformation.LimitFlags =
            JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_BREAKAWAY_OK;
        SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limitInfo, sizeof(limitInfo));
    }

    // 9. Spawn fixed Vergil.Elevated.exe with explicit path, validated command line, no inherited handles,
    //    protected working directory, and the sanitized allowlisted environment block.
    std::vector<wchar_t> mutableCmdLine(validated.commandLine.begin(), validated.commandLine.end());
    mutableCmdLine.push_back(L'\0');

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESHOWWINDOW;
    si.wShowWindow = SW_HIDE;

    PROCESS_INFORMATION pi{};
    BOOL created = CreateProcessW(
        paths.workerExe.c_str(),
        mutableCmdLine.data(),
        nullptr,
        nullptr,
        FALSE, // bInheritHandles = FALSE
        CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW | CREATE_SUSPENDED,
        cleanEnv.data(),
        paths.installDir.c_str(),
        &si,
        &pi);

    if (!created)
    {
        if (job != nullptr)
        {
            CloseHandle(job);
        }
        return 109;
    }

    if (job != nullptr)
    {
        AssignProcessToJobObject(job, pi.hProcess);
    }

    ResumeThread(pi.hThread);
    CloseHandle(pi.hThread);

    WaitForSingleObject(pi.hProcess, INFINITE);

    DWORD childExitCode = 0;
    GetExitCodeProcess(pi.hProcess, &childExitCode);

    CloseHandle(pi.hProcess);
    if (job != nullptr)
    {
        CloseHandle(job);
    }

    return static_cast<int>(childExitCode);
}
