#include "LauncherSecurity.h"

#include <aclapi.h>
#include <sddl.h>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <map>
#include <sstream>
#include <string>
#include <vector>

namespace
{
    int g_failures = 0;
    int g_passed = 0;

    void Expect(bool condition, const char* name)
    {
        if (!condition)
        {
            std::printf("[FAIL] %s\n", name);
            ++g_failures;
        }
        else
        {
            std::printf("[PASS] %s\n", name);
            ++g_passed;
        }
    }

    std::map<std::wstring, std::wstring> ParseEnvironmentBlock(const std::vector<wchar_t>& block)
    {
        std::map<std::wstring, std::wstring> result;
        size_t i = 0;
        while (i < block.size() && block[i] != L'\0')
        {
            std::wstring entry(&block[i]);
            i += entry.size() + 1;
            size_t eq = entry.find(L'=');
            if (eq != std::wstring::npos)
            {
                result[entry.substr(0, eq)] = entry.substr(eq + 1);
            }
        }
        return result;
    }

    void InitSidExplicitAccess(EXPLICIT_ACCESSW& ea, PSID sid, DWORD permissions, ACCESS_MODE mode, DWORD inheritance)
    {
        ZeroMemory(&ea, sizeof(ea));
        ea.grfAccessPermissions = permissions;
        ea.grfAccessMode = mode;
        ea.grfInheritance = inheritance;
        BuildTrusteeWithSidW(&ea.Trustee, sid);
    }

    bool GetCurrentUserSidString(std::wstring& out)
    {
        HANDLE hTok = nullptr;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &hTok))
        {
            return false;
        }
        DWORD needed = 0;
        GetTokenInformation(hTok, TokenUser, nullptr, 0, &needed);
        std::vector<BYTE> buf(needed);
        bool ok = GetTokenInformation(hTok, TokenUser, buf.data(), needed, &needed) != FALSE;
        CloseHandle(hTok);
        if (!ok) return false;

        LPWSTR raw = nullptr;
        auto* tu = reinterpret_cast<PTOKEN_USER>(buf.data());
        if (!ConvertSidToStringSidW(tu->User.Sid, &raw) || raw == nullptr)
        {
            return false;
        }
        out.assign(raw);
        LocalFree(raw);
        return true;
    }

    void TestFixedExecutableSelection()
    {
        SetEnvironmentVariableW(L"ProgramFiles", L"C:\\Users\\attacker\\FakeProgramFiles");

        vergil::launcher::ProtectedPaths paths{};
        std::wstring err;
        bool ok = vergil::launcher::ResolveFixedProtectedPaths(paths, err);
        Expect(ok, "ResolveFixedProtectedPaths succeeds via SHGetKnownFolderPath");
        Expect(paths.programFilesDir.find(L"attacker") == std::wstring::npos, "ProgramFiles ignores poisoned env var");
        Expect(paths.workerExe == paths.installDir + L"\\Vergil.Elevated.exe", "Worker executable is fixed to Vergil.Elevated.exe");
        Expect(paths.launcherExe == paths.installDir + L"\\Vergil.Launcher.exe", "Launcher executable is fixed to Vergil.Launcher.exe");
        Expect(paths.desktopExe == paths.vergilDir + L"\\Vergil.Desktop.exe", "Desktop executable is fixed to Program Files\\VERGIL\\Vergil.Desktop.exe");
    }

    void TestCleanChildEnvironment()
    {
        SetEnvironmentVariableW(L"DOTNET_ROOT", L"C:\\Users\\attacker\\dotnet");
        SetEnvironmentVariableW(L"DOTNET_STARTUP_HOOKS", L"C:\\Users\\attacker\\hook.dll");
        SetEnvironmentVariableW(L"DOTNET_ADDITIONAL_DEPS", L"C:\\Users\\attacker\\evil.deps.json");
        SetEnvironmentVariableW(L"DOTNET_SHARED_STORE", L"C:\\Users\\attacker\\store");
        SetEnvironmentVariableW(L"CORECLR_ENABLE_PROFILING", L"1");
        SetEnvironmentVariableW(L"CORECLR_PROFILER_PATH", L"C:\\Users\\attacker\\prof.dll");
        SetEnvironmentVariableW(L"DOTNET_JitName", L"eviljit.dll");
        SetEnvironmentVariableW(L"DOTNET_GCName", L"evilgc.dll");
        SetEnvironmentVariableW(L"DOTNET_DiagnosticPorts", L"evil-port");
        SetEnvironmentVariableW(L"COMPlus_StartupHooks", L"evil.dll");

        std::wstring sys32, winDir, pf, pf86, progData, err;
        Expect(vergil::launcher::QueryTrustedSystemDirectories(sys32, winDir, pf, pf86, progData, err),
            "QueryTrustedSystemDirectories succeeds via Windows APIs");

        std::vector<wchar_t> block = vergil::launcher::BuildCleanEnvironmentBlock(sys32, winDir, pf, pf86, progData);
        Expect(block.size() >= 2 && block[block.size() - 1] == L'\0' && block[block.size() - 2] == L'\0',
            "Environment block is double-NUL terminated");

        std::vector<std::wstring> keys;
        size_t idx = 0;
        while (idx < block.size() && block[idx] != L'\0')
        {
            std::wstring entry(&block[idx]);
            idx += entry.size() + 1;
            keys.push_back(entry.substr(0, entry.find(L'=')));
        }
        bool sorted = true;
        for (size_t k = 1; k < keys.size(); ++k)
        {
            if (_wcsicmp(keys[k - 1].c_str(), keys[k].c_str()) > 0)
            {
                sorted = false;
                break;
            }
        }
        Expect(sorted, "Environment block entries are sorted case-insensitively");

        auto env = ParseEnvironmentBlock(block);
        Expect(env.find(L"DOTNET_ROOT") == env.end(), "DOTNET_ROOT excluded from child environment");
        Expect(env.find(L"DOTNET_STARTUP_HOOKS") == env.end(), "DOTNET_STARTUP_HOOKS excluded from child environment");
        Expect(env.find(L"DOTNET_ADDITIONAL_DEPS") == env.end(), "DOTNET_ADDITIONAL_DEPS excluded from child environment");
        Expect(env.find(L"DOTNET_SHARED_STORE") == env.end(), "DOTNET_SHARED_STORE excluded from child environment");
        Expect(env.find(L"CORECLR_PROFILER_PATH") == env.end(), "CORECLR_PROFILER_PATH excluded from child environment");
        Expect(env.find(L"DOTNET_JitName") == env.end(), "DOTNET_JitName excluded from child environment");
        Expect(env.find(L"DOTNET_GCName") == env.end(), "DOTNET_GCName excluded from child environment");
        Expect(env.find(L"DOTNET_DiagnosticPorts") == env.end(), "DOTNET_DiagnosticPorts excluded from child environment");
        Expect(env.find(L"COMPlus_StartupHooks") == env.end(), "COMPlus_StartupHooks excluded from child environment");

        Expect(env[L"CORECLR_ENABLE_PROFILING"] == L"0", "CORECLR_ENABLE_PROFILING forced to 0");
        Expect(env[L"DOTNET_ENABLE_PROFILING"] == L"0", "DOTNET_ENABLE_PROFILING forced to 0");
        Expect(env[L"DOTNET_EnableDiagnostics"] == L"0", "DOTNET_EnableDiagnostics forced to 0");
        Expect(env[L"DOTNET_MULTILEVEL_LOOKUP"] == L"0", "DOTNET_MULTILEVEL_LOOKUP forced to 0");
        Expect(env[L"COMPlus_EnableDiagnostics"] == L"0", "COMPlus_EnableDiagnostics forced to 0");
        Expect(env[L"PATH"] == sys32 + L";" + winDir + L";" + sys32 + L"\\Wbem", "PATH locked strictly to System32/Windows/Wbem");
        Expect(env[L"TEMP"] == winDir + L"\\Temp", "TEMP uses system Windows\\Temp");
    }

    void TestArgumentAndScopeValidation()
    {
        const std::wstring worker = L"C:\\Program Files\\VERGIL\\Elevated\\Vergil.Elevated.exe";
        std::wstring err;
        vergil::launcher::ValidatedWorkerArgs out{};

        const wchar_t* validArgv[] = {
            L"Vergil.Launcher.exe",
            L"--pipe", L"vergil-elevated-0123456789abcdef0123456789abcdef",
            L"--caller-pid", L"4242",
            L"--caller-sid", L"S-1-5-21-3623811015-3361044348-30300820-1013",
            L"--token-file", L"C:\\Users\\demo\\AppData\\Local\\VERGIL\\ipc\\token-abcdef123456.tmp",
            L"--scope", L"readonly"
        };
        Expect(vergil::launcher::ValidateAndFormatWorkerArguments(11, validArgv, worker, out, err),
            "Valid 5-pair IPC arguments with --scope readonly accepted");
        Expect(out.commandLine.find(L"\"" + worker + L"\"") == 0,
            "Rebuilt command line always targets fixed worker executable");
        Expect(out.scope == L"readonly", "Parsed scope matches readonly");

        // Scoped maintenance tokens accepted
        const wchar_t* validMaintArgv[] = {
            L"Vergil.Launcher.exe",
            L"--pipe", L"vergil-elevated-0123456789abcdef0123456789abcdef",
            L"--caller-pid", L"4242",
            L"--caller-sid", L"S-1-5-21-3623811015-3361044348-30300820-1013",
            L"--token-file", L"C:\\Users\\demo\\AppData\\Local\\VERGIL\\ipc\\token-abcdef123456.tmp",
            L"--scope", L"maint-sfc-scannow"
        };
        Expect(vergil::launcher::ValidateAndFormatWorkerArguments(11, validMaintArgv, worker, out, err),
            "Valid scoped maintenance argument maint-sfc-scannow accepted");

        // Reject invalid scope
        const wchar_t* badScopeArgv[] = {
            L"Vergil.Launcher.exe",
            L"--pipe", L"vergil-elevated-0123456789abcdef0123456789abcdef",
            L"--caller-pid", L"4242",
            L"--caller-sid", L"S-1-5-21-3623811015-3361044348-30300820-1013",
            L"--token-file", L"C:\\Users\\demo\\AppData\\Local\\VERGIL\\ipc\\token-abcdef123456.tmp",
            L"--scope", L"full-admin-shell"
        };
        Expect(!vergil::launcher::ValidateAndFormatWorkerArguments(11, badScopeArgv, worker, out, err),
            "Unauthorized --scope value rejected");

        // Reject missing --scope (legacy 9-arg call)
        Expect(!vergil::launcher::ValidateAndFormatWorkerArguments(9, validArgv, worker, out, err),
            "Missing --scope parameter rejected");

        // Reject arbitrary executable flag
        const wchar_t* badFlagArgv[] = {
            L"Vergil.Launcher.exe",
            L"--exe", L"C:\\Windows\\System32\\cmd.exe",
            L"--caller-pid", L"4242",
            L"--caller-sid", L"S-1-5-21-3623811015-3361044348-30300820-1013",
            L"--token-file", L"C:\\Users\\demo\\AppData\\Local\\VERGIL\\ipc\\token-abcdef123456.tmp",
            L"--scope", L"readonly"
        };
        Expect(!vergil::launcher::ValidateAndFormatWorkerArguments(11, badFlagArgv, worker, out, err),
            "Unknown --exe flag rejected");

        // Reject path traversal in token-file
        const wchar_t* traversalArgv[] = {
            L"Vergil.Launcher.exe",
            L"--pipe", L"vergil-elevated-0123456789abcdef0123456789abcdef",
            L"--caller-pid", L"4242",
            L"--caller-sid", L"S-1-5-21-3623811015-3361044348-30300820-1013",
            L"--token-file", L"C:\\Users\\demo\\AppData\\Local\\VERGIL\\ipc\\..\\token-abcdef123456.tmp",
            L"--scope", L"readonly"
        };
        Expect(!vergil::launcher::ValidateAndFormatWorkerArguments(11, traversalArgv, worker, out, err),
            "Path traversal in --token-file rejected");

        // Reject bad pipe prefix
        const wchar_t* badPipeArgv[] = {
            L"Vergil.Launcher.exe",
            L"--pipe", L"evil-pipe-12345678",
            L"--caller-pid", L"4242",
            L"--caller-sid", L"S-1-5-21-3623811015-3361044348-30300820-1013",
            L"--token-file", L"C:\\Users\\demo\\AppData\\Local\\VERGIL\\ipc\\token-abcdef123456.tmp",
            L"--scope", L"readonly"
        };
        Expect(!vergil::launcher::ValidateAndFormatWorkerArguments(11, badPipeArgv, worker, out, err),
            "Invalid --pipe prefix rejected");

        // Reject malformed SID
        const wchar_t* badSidArgv[] = {
            L"Vergil.Launcher.exe",
            L"--pipe", L"vergil-elevated-0123456789abcdef0123456789abcdef",
            L"--caller-pid", L"4242",
            L"--caller-sid", L"S-1-5-INVALID;calc",
            L"--token-file", L"C:\\Users\\demo\\AppData\\Local\\VERGIL\\ipc\\token-abcdef123456.tmp",
            L"--scope", L"readonly"
        };
        Expect(!vergil::launcher::ValidateAndFormatWorkerArguments(11, badSidArgv, worker, out, err),
            "Malformed --caller-sid rejected");
    }

    void TestUntrustedPathAndV03SecurityDescriptorPolicy()
    {
        wchar_t tempDir[MAX_PATH]{};
        GetTempPathW(MAX_PATH, tempDir);
        std::wstring tempPath(tempDir);

        vergil::launcher::ProtectedPaths paths{};
        std::wstring err;
        vergil::launcher::ResolveFixedProtectedPaths(paths, err);

        Expect(!vergil::launcher::VerifyCanonicalPathMatches(tempPath, paths.installDir, true, err),
            "Untrusted temp directory rejected by canonical path check");
        Expect(vergil::launcher::HasReparsePointInPath(L"C:\\NonExistentVergilDir_9999\\file.exe"),
            "Non-existent path fails closed in reparse-point check");

        // Build real Win32 SIDs and DACLs to test unified V-03 policy directly!
        PSID adminSid = nullptr;
        PSID systemSid = nullptr;
        PSID usersSid = nullptr;
        PSID creatorOwnerSid = nullptr;
        PSID unrelatedUserSid = nullptr;
        PSID customGroupSid = nullptr;

        ConvertStringSidToSidW(L"S-1-5-32-544", &adminSid);
        ConvertStringSidToSidW(L"S-1-5-18", &systemSid);
        ConvertStringSidToSidW(L"S-1-5-32-545", &usersSid);
        ConvertStringSidToSidW(L"S-1-3-0", &creatorOwnerSid);
        ConvertStringSidToSidW(L"S-1-5-21-1111111111-2222222222-3333333333-1009", &unrelatedUserSid);
        ConvertStringSidToSidW(L"S-1-5-21-1111111111-2222222222-3333333333-2501", &customGroupSid);

        // 1. Clean DACL: Admins Full, SYSTEM Full, Users Read+Execute
        EXPLICIT_ACCESSW cleanEa[3]{};
        InitSidExplicitAccess(cleanEa[0], adminSid, FILE_ALL_ACCESS, GRANT_ACCESS, NO_INHERITANCE);
        InitSidExplicitAccess(cleanEa[1], systemSid, FILE_ALL_ACCESS, GRANT_ACCESS, NO_INHERITANCE);
        InitSidExplicitAccess(cleanEa[2], usersSid, FILE_GENERIC_READ | FILE_GENERIC_EXECUTE, GRANT_ACCESS, NO_INHERITANCE);

        PACL cleanDacl = nullptr;
        Expect(SetEntriesInAclW(3, cleanEa, nullptr, &cleanDacl) == ERROR_SUCCESS && cleanDacl != nullptr,
            "V-03: Construct clean synthetic DACL");

        // Trusted owner + clean DACL -> PASS
        Expect(vergil::launcher::EvaluateSecurityDescriptorPolicy(
            adminSid, cleanDacl, vergil::launcher::SecurityDescriptorScope::ApplicationOwned, L"test", err),
            "V-03: Trusted owner (Administrators) + clean DACL accepted");

        // Untrusted owner + clean DACL -> REJECTED!
        Expect(!vergil::launcher::EvaluateSecurityDescriptorPolicy(
            unrelatedUserSid, cleanDacl, vergil::launcher::SecurityDescriptorScope::ApplicationOwned, L"test", err),
            "V-03: Untrusted individual owner rejected even with clean DACL");

        // NULL DACL -> REJECTED!
        Expect(!vergil::launcher::EvaluateSecurityDescriptorPolicy(
            adminSid, nullptr, vergil::launcher::SecurityDescriptorScope::ApplicationOwned, L"test", err),
            "V-03: NULL DACL rejected");

        // 2. Unrelated individual user write grant -> REJECTED!
        EXPLICIT_ACCESSW userWriteEa[2]{};
        InitSidExplicitAccess(userWriteEa[0], adminSid, FILE_ALL_ACCESS, GRANT_ACCESS, NO_INHERITANCE);
        InitSidExplicitAccess(userWriteEa[1], unrelatedUserSid, FILE_WRITE_DATA, GRANT_ACCESS, NO_INHERITANCE);
        PACL userWriteDacl = nullptr;
        SetEntriesInAclW(2, userWriteEa, nullptr, &userWriteDacl);
        Expect(!vergil::launcher::EvaluateSecurityDescriptorPolicy(
            adminSid, userWriteDacl, vergil::launcher::SecurityDescriptorScope::ApplicationOwned, L"test", err),
            "V-03: Explicit write permission for unrelated user SID rejected");

        // 3. Custom-group delete/write grant -> REJECTED!
        EXPLICIT_ACCESSW groupWriteEa[2]{};
        InitSidExplicitAccess(groupWriteEa[0], adminSid, FILE_ALL_ACCESS, GRANT_ACCESS, NO_INHERITANCE);
        InitSidExplicitAccess(groupWriteEa[1], customGroupSid, DELETE | FILE_DELETE_CHILD, GRANT_ACCESS, NO_INHERITANCE);
        PACL groupWriteDacl = nullptr;
        SetEntriesInAclW(2, groupWriteEa, nullptr, &groupWriteDacl);
        Expect(!vergil::launcher::EvaluateSecurityDescriptorPolicy(
            adminSid, groupWriteDacl, vergil::launcher::SecurityDescriptorScope::ApplicationOwned, L"test", err),
            "V-03: Custom-group delete/delete-child permission rejected");

        // 4. CREATOR OWNER InheritOnly: allowed on WindowsProgramFilesRoot, REJECTED on ApplicationOwned!
        EXPLICIT_ACCESSW coEa[2]{};
        InitSidExplicitAccess(coEa[0], adminSid, FILE_ALL_ACCESS, GRANT_ACCESS, NO_INHERITANCE);
        InitSidExplicitAccess(coEa[1], creatorOwnerSid, GENERIC_ALL, GRANT_ACCESS, SUB_CONTAINERS_AND_OBJECTS_INHERIT | INHERIT_ONLY_ACE);
        PACL coDacl = nullptr;
        SetEntriesInAclW(2, coEa, nullptr, &coDacl);
        Expect(vergil::launcher::EvaluateSecurityDescriptorPolicy(
            adminSid, coDacl, vergil::launcher::SecurityDescriptorScope::WindowsProgramFilesRoot, L"C:\\Program Files", err),
            "V-03: Windows Program Files root CREATOR OWNER InheritOnly accepted");
        Expect(!vergil::launcher::EvaluateSecurityDescriptorPolicy(
            adminSid, coDacl, vergil::launcher::SecurityDescriptorScope::ApplicationOwned, L"C:\\Program Files\\VERGIL\\Elevated", err),
            "V-03: CREATOR OWNER write grant rejected on ApplicationOwned path");

        // 5. Real Windows Program Files root passes WindowsProgramFilesRoot check on live host!
        Expect(vergil::launcher::VerifySecurityDescriptor(
            paths.programFilesDir, vergil::launcher::SecurityDescriptorScope::WindowsProgramFilesRoot, err),
            "V-03: Live Windows Program Files root passes unified ancestor policy");

        if (cleanDacl) LocalFree(cleanDacl);
        if (userWriteDacl) LocalFree(userWriteDacl);
        if (groupWriteDacl) LocalFree(groupWriteDacl);
        if (coDacl) LocalFree(coDacl);
        LocalFree(adminSid);
        LocalFree(systemSid);
        LocalFree(usersSid);
        LocalFree(creatorOwnerSid);
        LocalFree(unrelatedUserSid);
        LocalFree(customGroupSid);
    }

    void TestV04NativeBootstrapTokenValidation()
    {
        wchar_t tempDir[MAX_PATH]{};
        GetTempPathW(MAX_PATH, tempDir);
        std::wstring sandbox = std::wstring(tempDir) + L"vergil-native-v04-" + std::to_wstring(GetCurrentProcessId());
        std::wstring vergilDir = sandbox + L"\\VERGIL";
        std::wstring ipcDir = vergilDir + L"\\ipc";
        CreateDirectoryW(sandbox.c_str(), nullptr);
        CreateDirectoryW(vergilDir.c_str(), nullptr);
        CreateDirectoryW(ipcDir.c_str(), nullptr);

        std::wstring mySid;
        Expect(GetCurrentUserSidString(mySid), "V-04: Query current user SID for native token test");

        std::wstring validTokenFile = ipcDir + L"\\token-0123456789abcdef.tmp";
        std::wstring oversizedTokenFile = ipcDir + L"\\token-oversized000001.tmp";

        // Lock ipcDir strictly to currentUser + Admins + SYSTEM so created files inherit clean token ACL
        PSID userSid = nullptr, adminSid = nullptr, systemSid = nullptr;
        ConvertStringSidToSidW(mySid.c_str(), &userSid);
        ConvertStringSidToSidW(L"S-1-5-32-544", &adminSid);
        ConvertStringSidToSidW(L"S-1-5-18", &systemSid);
        EXPLICIT_ACCESSW ea[3]{};
        InitSidExplicitAccess(ea[0], userSid, FILE_ALL_ACCESS, GRANT_ACCESS, SUB_CONTAINERS_AND_OBJECTS_INHERIT);
        InitSidExplicitAccess(ea[1], adminSid, FILE_ALL_ACCESS, GRANT_ACCESS, SUB_CONTAINERS_AND_OBJECTS_INHERIT);
        InitSidExplicitAccess(ea[2], systemSid, FILE_ALL_ACCESS, GRANT_ACCESS, SUB_CONTAINERS_AND_OBJECTS_INHERIT);
        PACL lockedDacl = nullptr;
        SetEntriesInAclW(3, ea, nullptr, &lockedDacl);
        SetNamedSecurityInfoW(
            const_cast<LPWSTR>(ipcDir.c_str()),
            SE_FILE_OBJECT,
            DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION,
            nullptr, nullptr, lockedDacl, nullptr);

        // 1. Valid 64-byte token file -> passes handle-bound check and outputs <vol:idx> WITHOUT deleting file!
        {
            std::ofstream ofs(validTokenFile, std::ios::binary);
            ofs << "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        }
        std::wstring tokenId, err;
        Expect(vergil::launcher::VerifyAndIdentifyBootstrapTokenFile(validTokenFile, mySid, tokenId, err),
            "V-04: Native handle-bound token verification accepts valid protected token");
        Expect(tokenId.size() == 25 && tokenId[8] == L':',
            "V-04: Native token identity formatted as <volSerial8>:<fileIndex16>");
        Expect(GetFileAttributesW(validTokenFile.c_str()) != INVALID_FILE_ATTRIBUTES,
            "V-04: Native launcher does NOT delete token file");

        // 2. Oversized token file (>128 bytes) -> rejected WITHOUT deleting!
        {
            std::ofstream ofs(oversizedTokenFile, std::ios::binary);
            ofs << std::string(512, 'A');
        }
        Expect(!vergil::launcher::VerifyAndIdentifyBootstrapTokenFile(oversizedTokenFile, mySid, tokenId, err),
            "V-04: Native token verification rejects oversized token file");
        Expect(GetFileAttributesW(oversizedTokenFile.c_str()) != INVALID_FILE_ATTRIBUTES,
            "V-04: Native token verification does not delete rejected oversized file");

        // 3. Unauthorized principal (Everyone read) on token file -> rejected!
        PSID worldSid = nullptr;
        ConvertStringSidToSidW(L"S-1-1-0", &worldSid);
        EXPLICIT_ACCESSW badEa[2]{};
        InitSidExplicitAccess(badEa[0], userSid, FILE_ALL_ACCESS, GRANT_ACCESS, NO_INHERITANCE);
        InitSidExplicitAccess(badEa[1], worldSid, FILE_GENERIC_READ, GRANT_ACCESS, NO_INHERITANCE);
        PACL badDacl = nullptr;
        SetEntriesInAclW(2, badEa, nullptr, &badDacl);
        SetNamedSecurityInfoW(
            const_cast<LPWSTR>(validTokenFile.c_str()),
            SE_FILE_OBJECT,
            DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION,
            nullptr, nullptr, badDacl, nullptr);
        Expect(!vergil::launcher::VerifyAndIdentifyBootstrapTokenFile(validTokenFile, mySid, tokenId, err),
            "V-04: Native token verification rejects token readable by Everyone");

        if (badDacl) LocalFree(badDacl);
        if (lockedDacl) LocalFree(lockedDacl);
        if (worldSid) LocalFree(worldSid);
        LocalFree(userSid);
        LocalFree(adminSid);
        LocalFree(systemSid);

        DeleteFileW(validTokenFile.c_str());
        DeleteFileW(oversizedTokenFile.c_str());
        RemoveDirectoryW(ipcDir.c_str());
        RemoveDirectoryW(vergilDir.c_str());
        RemoveDirectoryW(sandbox.c_str());
    }

    void TestV13CallerProcessIdentityVerification()
    {
        wchar_t selfBuf[1024]{};
        DWORD len = GetModuleFileNameW(nullptr, selfBuf, static_cast<DWORD>(std::size(selfBuf)));
        std::wstring selfPath(selfBuf, len);
        std::wstring mySid, err;
        GetCurrentUserSidString(mySid);

        // Verify current non-elevated test process against its own image path and SID (skipping Program Files ACL check for temp test binary)
        uint64_t ctime = 0;
        bool okSelf = vergil::launcher::VerifyCallerProcessIdentity(
            GetCurrentProcessId(), mySid, selfPath, false, ctime, err);
        Expect(okSelf && ctime > 0, "V-13: VerifyCallerProcessIdentity succeeds for matching non-elevated process & SID");

        // Mismatched expected desktop image path -> REJECTED!
        Expect(!vergil::launcher::VerifyCallerProcessIdentity(
            GetCurrentProcessId(), mySid, L"C:\\Program Files\\VERGIL\\Vergil.Desktop.exe", false, ctime, err),
            "V-13: VerifyCallerProcessIdentity rejects unexpected caller executable image");

        // Mismatched SID -> REJECTED!
        Expect(!vergil::launcher::VerifyCallerProcessIdentity(
            GetCurrentProcessId(), L"S-1-5-21-1111111111-2222222222-3333333333-1009", selfPath, false, ctime, err),
            "V-13: VerifyCallerProcessIdentity rejects mismatched caller SID");
    }

    void TestV15FailClosedProcessContainment()
    {
        std::vector<wchar_t> emptyEnv;
        const std::wstring dummyWorker = L"C:\\Program Files\\VERGIL\\Elevated\\Vergil.Elevated.exe";
        const std::wstring dummyCmd = L"\"C:\\Program Files\\VERGIL\\Elevated\\Vergil.Elevated.exe\"";
        const std::wstring dummyCwd = L"C:\\Program Files\\VERGIL\\Elevated";

        // 1. Job Object creation failure -> CreateProcessW MUST NOT be called, exit 110
        {
            bool createProcCalled = false;
            vergil::launcher::WorkerContainmentOps ops{};
            ops.createJobObject = []() -> HANDLE { return nullptr; };
            ops.createSuspendedProcess = [&](const wchar_t*, wchar_t*, void*, const wchar_t*, STARTUPINFOW*, PROCESS_INFORMATION*) -> BOOL {
                createProcCalled = true;
                return TRUE;
            };
            ops.closeHandle = [](HANDLE) -> BOOL { return TRUE; };

            auto res = vergil::launcher::LaunchContainedWorker(dummyWorker, dummyCmd, dummyCwd, emptyEnv, ops);
            Expect(!res.succeeded && res.exitCode == 110 && !createProcCalled,
                "V-15: Job Object creation failure fails closed (exit 110) before CreateProcessW");
        }

        // 2. Job Object configuration failure -> Job closed, CreateProcessW MUST NOT be called, exit 111
        {
            bool createProcCalled = false;
            int closedHandles = 0;
            vergil::launcher::WorkerContainmentOps ops{};
            ops.createJobObject = []() -> HANDLE { return reinterpret_cast<HANDLE>(static_cast<uintptr_t>(0x1001)); };
            ops.configureJobObject = [](HANDLE, JOBOBJECT_EXTENDED_LIMIT_INFORMATION*) -> BOOL { return FALSE; };
            ops.createSuspendedProcess = [&](const wchar_t*, wchar_t*, void*, const wchar_t*, STARTUPINFOW*, PROCESS_INFORMATION*) -> BOOL {
                createProcCalled = true;
                return TRUE;
            };
            ops.closeHandle = [&](HANDLE) -> BOOL { ++closedHandles; return TRUE; };

            auto res = vergil::launcher::LaunchContainedWorker(dummyWorker, dummyCmd, dummyCwd, emptyEnv, ops);
            Expect(!res.succeeded && res.exitCode == 111 && !createProcCalled && closedHandles == 1,
                "V-15: Job Object configuration failure closes job and fails closed (exit 111)");
        }

        // 3. Process assignment failure -> MUST NEVER call ResumeThread, MUST terminate & close all 3 handles, exit 112
        {
            bool resumeCalled = false;
            bool terminateCalled = false;
            int closedHandles = 0;
            vergil::launcher::WorkerContainmentOps ops{};
            ops.createJobObject = []() -> HANDLE { return reinterpret_cast<HANDLE>(static_cast<uintptr_t>(0x1001)); };
            ops.configureJobObject = [](HANDLE, JOBOBJECT_EXTENDED_LIMIT_INFORMATION*) -> BOOL { return TRUE; };
            ops.createSuspendedProcess = [](const wchar_t*, wchar_t*, void*, const wchar_t*, STARTUPINFOW*, PROCESS_INFORMATION* pi) -> BOOL {
                pi->hProcess = reinterpret_cast<HANDLE>(static_cast<uintptr_t>(0x2002));
                pi->hThread = reinterpret_cast<HANDLE>(static_cast<uintptr_t>(0x3003));
                return TRUE;
            };
            ops.assignProcessToJob = [](HANDLE, HANDLE) -> BOOL { return FALSE; };
            ops.resumeMainThread = [&](HANDLE) -> DWORD { resumeCalled = true; return 1; };
            ops.terminateProcess = [&](HANDLE, UINT) -> BOOL { terminateCalled = true; return TRUE; };
            ops.waitForSingleObject = [](HANDLE, DWORD) -> DWORD { return WAIT_OBJECT_0; };
            ops.closeHandle = [&](HANDLE) -> BOOL { ++closedHandles; return TRUE; };

            auto res = vergil::launcher::LaunchContainedWorker(dummyWorker, dummyCmd, dummyCwd, emptyEnv, ops);
            Expect(!res.succeeded && res.exitCode == 112 && !resumeCalled && terminateCalled && closedHandles == 3,
                "V-15: Process assignment failure NEVER resumes worker, terminates process, and closes all handles (exit 112)");
        }

        // 4. Thread resumption failure -> MUST terminate & close all 3 handles, exit 113
        {
            bool terminateCalled = false;
            int closedHandles = 0;
            vergil::launcher::WorkerContainmentOps ops{};
            ops.createJobObject = []() -> HANDLE { return reinterpret_cast<HANDLE>(static_cast<uintptr_t>(0x1001)); };
            ops.configureJobObject = [](HANDLE, JOBOBJECT_EXTENDED_LIMIT_INFORMATION*) -> BOOL { return TRUE; };
            ops.createSuspendedProcess = [](const wchar_t*, wchar_t*, void*, const wchar_t*, STARTUPINFOW*, PROCESS_INFORMATION* pi) -> BOOL {
                pi->hProcess = reinterpret_cast<HANDLE>(static_cast<uintptr_t>(0x2002));
                pi->hThread = reinterpret_cast<HANDLE>(static_cast<uintptr_t>(0x3003));
                return TRUE;
            };
            ops.assignProcessToJob = [](HANDLE, HANDLE) -> BOOL { return TRUE; };
            ops.resumeMainThread = [](HANDLE) -> DWORD { return static_cast<DWORD>(-1); };
            ops.terminateProcess = [&](HANDLE, UINT) -> BOOL { terminateCalled = true; return TRUE; };
            ops.waitForSingleObject = [](HANDLE, DWORD) -> DWORD { return WAIT_OBJECT_0; };
            ops.closeHandle = [&](HANDLE) -> BOOL { ++closedHandles; return TRUE; };

            auto res = vergil::launcher::LaunchContainedWorker(dummyWorker, dummyCmd, dummyCwd, emptyEnv, ops);
            Expect(!res.succeeded && res.exitCode == 113 && terminateCalled && closedHandles == 3,
                "V-15: Thread resumption failure terminates worker and cleans up all handles (exit 113)");
        }

        // 5. Real Win32 contained worker lifecycle with harmless inert child (System32\cmd.exe /c exit 0)
        {
            std::wstring sys32, winDir, pf, pf86, progData, err;
            vergil::launcher::QueryTrustedSystemDirectories(sys32, winDir, pf, pf86, progData, err);
            std::vector<wchar_t> cleanEnv = vergil::launcher::BuildCleanEnvironmentBlock(sys32, winDir, pf, pf86, progData);
            std::wstring cmdExe = sys32 + L"\\cmd.exe";
            std::wstring cmdLine = L"\"" + cmdExe + L"\" /c exit 0";

            auto realOps = vergil::launcher::WorkerContainmentOps::CreateDefaultWin32();
            auto res = vergil::launcher::LaunchContainedWorker(cmdExe, cmdLine, sys32, cleanEnv, realOps);
            Expect(res.succeeded && res.exitCode == 0,
                "V-15: Real Win32 LaunchContainedWorker succeeds with inert child process (exit 0)");
        }
    }

    void TestAclBitmaskRegression()
    {
        Expect(!vergil::launcher::HasForbiddenUnprivilegedWriteMask(FILE_GENERIC_READ | FILE_GENERIC_EXECUTE),
            "FILE_GENERIC_READ | FILE_GENERIC_EXECUTE (0x001200A9) accepted");
        Expect(!vergil::launcher::HasForbiddenUnprivilegedWriteMask(FILE_GENERIC_READ),
            "FILE_GENERIC_READ accepted");
        Expect(!vergil::launcher::HasForbiddenUnprivilegedWriteMask(SYNCHRONIZE | READ_CONTROL),
            "SYNCHRONIZE | READ_CONTROL accepted");
        Expect(!vergil::launcher::HasForbiddenUnprivilegedWriteMask(GENERIC_READ | GENERIC_EXECUTE),
            "GENERIC_READ | GENERIC_EXECUTE accepted");

        Expect(vergil::launcher::HasForbiddenUnprivilegedWriteMask(FILE_WRITE_DATA), "FILE_WRITE_DATA rejected");
        Expect(vergil::launcher::HasForbiddenUnprivilegedWriteMask(FILE_APPEND_DATA), "FILE_APPEND_DATA rejected");
        Expect(vergil::launcher::HasForbiddenUnprivilegedWriteMask(FILE_WRITE_EA), "FILE_WRITE_EA rejected");
        Expect(vergil::launcher::HasForbiddenUnprivilegedWriteMask(FILE_WRITE_ATTRIBUTES), "FILE_WRITE_ATTRIBUTES rejected");
        Expect(vergil::launcher::HasForbiddenUnprivilegedWriteMask(FILE_DELETE_CHILD), "FILE_DELETE_CHILD rejected");
        Expect(vergil::launcher::HasForbiddenUnprivilegedWriteMask(DELETE), "DELETE rejected");
        Expect(vergil::launcher::HasForbiddenUnprivilegedWriteMask(WRITE_DAC), "WRITE_DAC rejected");
        Expect(vergil::launcher::HasForbiddenUnprivilegedWriteMask(WRITE_OWNER), "WRITE_OWNER rejected");
        Expect(vergil::launcher::HasForbiddenUnprivilegedWriteMask(FILE_GENERIC_WRITE), "FILE_GENERIC_WRITE rejected");
        Expect(vergil::launcher::HasForbiddenUnprivilegedWriteMask(FILE_ALL_ACCESS), "FILE_ALL_ACCESS rejected");
        Expect(vergil::launcher::HasForbiddenUnprivilegedWriteMask(GENERIC_WRITE), "GENERIC_WRITE rejected");
        Expect(vergil::launcher::HasForbiddenUnprivilegedWriteMask(GENERIC_ALL), "GENERIC_ALL rejected");

        vergil::launcher::ProtectedPaths paths{};
        std::wstring err;
        if (vergil::launcher::ResolveFixedProtectedPaths(paths, err)
            && GetFileAttributesW(paths.launcherExe.c_str()) != INVALID_FILE_ATTRIBUTES)
        {
            Expect(vergil::launcher::VerifyProtectedDeployment(paths, paths.launcherExe, err),
                "VerifyProtectedDeployment accepts deployed Program Files\\VERGIL\\Elevated ACLs");
        }
        else
        {
            std::printf("[SKIP] Live Program Files\\VERGIL\\Elevated deployment check skipped (not installed on host).\n");
        }
    }

    std::wstring Utf8ToWide(const std::string& input)
    {
        if (input.empty())
        {
            return {};
        }
        int needed = MultiByteToWideChar(CP_UTF8, 0, input.c_str(), static_cast<int>(input.size()), nullptr, 0);
        if (needed <= 0)
        {
            return {};
        }
        std::wstring result(static_cast<size_t>(needed), L'\0');
        MultiByteToWideChar(CP_UTF8, 0, input.c_str(), static_cast<int>(input.size()), result.data(), needed);
        return result;
    }

    std::filesystem::path FindSharedAclMatrixPath()
    {
        std::vector<std::filesystem::path> roots;
        roots.push_back(std::filesystem::current_path());

        wchar_t exeBuf[MAX_PATH]{};
        if (GetModuleFileNameW(nullptr, exeBuf, MAX_PATH) > 0)
        {
            roots.push_back(std::filesystem::path(exeBuf).parent_path());
        }

        for (auto root : roots)
        {
            for (int depth = 0; depth < 8; ++depth)
            {
                auto candidate = root / "tests" / "Fixtures" / "acl_policy_matrix.tsv";
                if (std::filesystem::exists(candidate))
                {
                    return candidate;
                }
                if (!root.has_parent_path() || root.parent_path() == root)
                {
                    break;
                }
                root = root.parent_path();
            }
        }
        return {};
    }

    bool TryParseScope(const std::string& name, vergil::launcher::SecurityDescriptorScope& out)
    {
        if (name == "ApplicationOwned") { out = vergil::launcher::SecurityDescriptorScope::ApplicationOwned; return true; }
        if (name == "WindowsProgramFilesRoot") { out = vergil::launcher::SecurityDescriptorScope::WindowsProgramFilesRoot; return true; }
        if (name == "WindowsProgramDataRoot") { out = vergil::launcher::SecurityDescriptorScope::WindowsProgramDataRoot; return true; }
        if (name == "WindowsDriveRoot") { out = vergil::launcher::SecurityDescriptorScope::WindowsDriveRoot; return true; }
        return false;
    }

    void TestR011A04SharedAclPolicyMatrix()
    {
        std::filesystem::path matrixPath = FindSharedAclMatrixPath();
        Expect(!matrixPath.empty(), "R-011A-04: Located version-controlled tests/Fixtures/acl_policy_matrix.tsv");
        if (matrixPath.empty())
        {
            return;
        }

        std::ifstream in(matrixPath);
        Expect(in.is_open(), "R-011A-04: Opened shared ACL policy matrix file");

        int rows = 0;
        std::string rawLine;
        while (std::getline(in, rawLine))
        {
            if (!rawLine.empty() && rawLine.back() == '\r')
            {
                rawLine.pop_back();
            }
            size_t first = rawLine.find_first_not_of(" \t");
            if (first == std::string::npos || rawLine[first] == '#')
            {
                continue;
            }

            std::vector<std::string> cols;
            std::stringstream ss(rawLine);
            std::string item;
            while (std::getline(ss, item, '\t'))
            {
                cols.push_back(item);
            }
            if (cols.size() < 5)
            {
                Expect(false, "R-011A-04: Malformed matrix row (fewer than 5 columns)");
                continue;
            }

            const std::string& id = cols[0];
            const std::string& scopeStr = cols[1];
            const std::string& expectedStr = cols[2];
            const std::string& sddl = cols[3];

            vergil::launcher::SecurityDescriptorScope scope{};
            bool scopeOk = TryParseScope(scopeStr, scope);
            bool expectedAllow = (expectedStr == "ALLOW");
            bool expectedValid = (expectedStr == "ALLOW" || expectedStr == "REJECT");

            std::wstring err;
            bool actualAllow = scopeOk && expectedValid
                && vergil::launcher::EvaluateSddlSecurityDescriptorPolicy(Utf8ToWide(sddl), scope, Utf8ToWide(id), err);

            bool parseFailed = err.find(L"ConvertStringSecurityDescriptorToSecurityDescriptorW failed") != std::wstring::npos;
            std::string label = "R-011A-04 matrix [" + id + "] (" + scopeStr + ", expected=" + expectedStr + ")";
            Expect(scopeOk && expectedValid && !parseFailed && actualAllow == expectedAllow, label.c_str());
            ++rows;
        }

        Expect(rows >= 35, "R-011A-04: Native suite evaluated at least 35 shared ACL policy matrix rows");
    }
}

int main()
{
    TestFixedExecutableSelection();
    TestCleanChildEnvironment();
    TestArgumentAndScopeValidation();
    TestUntrustedPathAndV03SecurityDescriptorPolicy();
    TestV04NativeBootstrapTokenValidation();
    TestV13CallerProcessIdentityVerification();
    TestV15FailClosedProcessContainment();
    TestAclBitmaskRegression();
    TestR011A04SharedAclPolicyMatrix();

    std::printf("Native Vergil.Launcher security tests finished. Passed: %d, Failures: %d\n", g_passed, g_failures);
    return g_failures == 0 ? 0 : 1;
}
