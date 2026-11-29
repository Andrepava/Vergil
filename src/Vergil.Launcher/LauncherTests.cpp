#include "LauncherSecurity.h"

#include <cstdio>
#include <map>
#include <string>
#include <vector>

namespace
{
    int g_failures = 0;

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

    void TestFixedExecutableSelection()
    {
        // Even if caller poisons ProgramFiles env var, ResolveFixedProtectedPaths must use Windows Known Folder API.
        SetEnvironmentVariableW(L"ProgramFiles", L"C:\\Users\\attacker\\FakeProgramFiles");

        vergil::launcher::ProtectedPaths paths{};
        std::wstring err;
        bool ok = vergil::launcher::ResolveFixedProtectedPaths(paths, err);
        Expect(ok, "ResolveFixedProtectedPaths succeeds via SHGetKnownFolderPath");
        Expect(paths.programFilesDir.find(L"attacker") == std::wstring::npos, "ProgramFiles ignores poisoned env var");
        Expect(paths.workerExe == paths.installDir + L"\\Vergil.Elevated.exe", "Worker executable is fixed to Vergil.Elevated.exe");
        Expect(paths.launcherExe == paths.installDir + L"\\Vergil.Launcher.exe", "Launcher executable is fixed to Vergil.Launcher.exe");
    }

    void TestCleanChildEnvironment()
    {
        // Poison current process environment with every pre-Main CLR/loader vector.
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

        // Verify case-insensitive alphabetical ordering required by CreateProcessW(CREATE_UNICODE_ENVIRONMENT).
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

    void TestArgumentValidation()
    {
        const std::wstring worker = L"C:\\Program Files\\VERGIL\\Elevated\\Vergil.Elevated.exe";
        std::wstring err;
        vergil::launcher::ValidatedWorkerArgs out{};

        const wchar_t* validArgv[] = {
            L"Vergil.Launcher.exe",
            L"--pipe", L"vergil-elevated-0123456789abcdef0123456789abcdef",
            L"--caller-pid", L"4242",
            L"--caller-sid", L"S-1-5-21-3623811015-3361044348-30300820-1013",
            L"--token-file", L"C:\\Users\\demo\\AppData\\Local\\VERGIL\\ipc\\token-abcdef123456.tmp"
        };
        Expect(vergil::launcher::ValidateAndFormatWorkerArguments(9, validArgv, worker, out, err),
            "Valid 4-pair IPC arguments accepted");
        Expect(out.commandLine.find(L"\"" + worker + L"\"") == 0,
            "Rebuilt command line always targets fixed worker executable");

        // Reject arbitrary executable flag
        const wchar_t* badFlagArgv[] = {
            L"Vergil.Launcher.exe",
            L"--exe", L"C:\\Windows\\System32\\cmd.exe",
            L"--caller-pid", L"4242",
            L"--caller-sid", L"S-1-5-21-3623811015-3361044348-30300820-1013",
            L"--token-file", L"C:\\Users\\demo\\AppData\\Local\\VERGIL\\ipc\\token-abcdef123456.tmp"
        };
        Expect(!vergil::launcher::ValidateAndFormatWorkerArguments(9, badFlagArgv, worker, out, err),
            "Unknown --exe flag rejected");

        // Reject extra arguments
        const wchar_t* extraArgv[] = {
            L"Vergil.Launcher.exe",
            L"--pipe", L"vergil-elevated-0123456789abcdef0123456789abcdef",
            L"--caller-pid", L"4242",
            L"--caller-sid", L"S-1-5-21-3623811015-3361044348-30300820-1013",
            L"--token-file", L"C:\\Users\\demo\\AppData\\Local\\VERGIL\\ipc\\token-abcdef123456.tmp",
            L"--shell"
        };
        Expect(!vergil::launcher::ValidateAndFormatWorkerArguments(10, extraArgv, worker, out, err),
            "Extra trailing arguments rejected");

        // Reject path traversal in token-file
        const wchar_t* traversalArgv[] = {
            L"Vergil.Launcher.exe",
            L"--pipe", L"vergil-elevated-0123456789abcdef0123456789abcdef",
            L"--caller-pid", L"4242",
            L"--caller-sid", L"S-1-5-21-3623811015-3361044348-30300820-1013",
            L"--token-file", L"C:\\Users\\demo\\AppData\\Local\\VERGIL\\ipc\\..\\token-abcdef123456.tmp"
        };
        Expect(!vergil::launcher::ValidateAndFormatWorkerArguments(9, traversalArgv, worker, out, err),
            "Path traversal in --token-file rejected");

        // Reject bad pipe prefix
        const wchar_t* badPipeArgv[] = {
            L"Vergil.Launcher.exe",
            L"--pipe", L"evil-pipe-12345678",
            L"--caller-pid", L"4242",
            L"--caller-sid", L"S-1-5-21-3623811015-3361044348-30300820-1013",
            L"--token-file", L"C:\\Users\\demo\\AppData\\Local\\VERGIL\\ipc\\token-abcdef123456.tmp"
        };
        Expect(!vergil::launcher::ValidateAndFormatWorkerArguments(9, badPipeArgv, worker, out, err),
            "Invalid --pipe prefix rejected");

        // Reject malformed SID
        const wchar_t* badSidArgv[] = {
            L"Vergil.Launcher.exe",
            L"--pipe", L"vergil-elevated-0123456789abcdef0123456789abcdef",
            L"--caller-pid", L"4242",
            L"--caller-sid", L"S-1-5-INVALID;calc",
            L"--token-file", L"C:\\Users\\demo\\AppData\\Local\\VERGIL\\ipc\\token-abcdef123456.tmp"
        };
        Expect(!vergil::launcher::ValidateAndFormatWorkerArguments(9, badSidArgv, worker, out, err),
            "Malformed --caller-sid rejected");
    }

    void TestUntrustedPathRejection()
    {
        wchar_t tempDir[MAX_PATH]{};
        GetTempPathW(MAX_PATH, tempDir);
        std::wstring tempPath(tempDir);

        vergil::launcher::ProtectedPaths paths{};
        std::wstring err;
        vergil::launcher::ResolveFixedProtectedPaths(paths, err);

        // Launcher outside Program Files must be rejected by canonical check.
        Expect(!vergil::launcher::VerifyCanonicalPathMatches(tempPath, paths.installDir, true, err),
            "Untrusted temp directory rejected by canonical path check");

        // Non-existent path fails closed in HasReparsePointInPath.
        Expect(vergil::launcher::HasReparsePointInPath(L"C:\\NonExistentVergilDir_9999\\file.exe"),
            "Non-existent path fails closed in reparse-point check");
    }

    void TestAclBitmaskRegression()
    {
        // Legitimate read/execute/synchronize masks MUST NOT trigger write rejection.
        Expect(!vergil::launcher::HasForbiddenUnprivilegedWriteMask(FILE_GENERIC_READ | FILE_GENERIC_EXECUTE),
            "FILE_GENERIC_READ | FILE_GENERIC_EXECUTE (0x001200A9) accepted");
        Expect(!vergil::launcher::HasForbiddenUnprivilegedWriteMask(FILE_GENERIC_READ),
            "FILE_GENERIC_READ accepted");
        Expect(!vergil::launcher::HasForbiddenUnprivilegedWriteMask(SYNCHRONIZE | READ_CONTROL),
            "SYNCHRONIZE | READ_CONTROL accepted");
        Expect(!vergil::launcher::HasForbiddenUnprivilegedWriteMask(GENERIC_READ | GENERIC_EXECUTE),
            "GENERIC_READ | GENERIC_EXECUTE accepted");

        // Actual write, delete, ACL-modification, ownership, and generic write/all rights MUST be rejected.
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

        // Verify actual deployed Program Files\VERGIL\Elevated ACL passes when present on disk.
        vergil::launcher::ProtectedPaths paths{};
        std::wstring err;
        if (vergil::launcher::ResolveFixedProtectedPaths(paths, err)
            && GetFileAttributesW(paths.launcherExe.c_str()) != INVALID_FILE_ATTRIBUTES)
        {
            Expect(vergil::launcher::VerifyProtectedDeployment(paths, paths.launcherExe, err),
                "VerifyProtectedDeployment accepts deployed Program Files\\VERGIL\\Elevated ACLs");
        }
    }
}

int main()
{
    TestFixedExecutableSelection();
    TestCleanChildEnvironment();
    TestArgumentValidation();
    TestUntrustedPathRejection();
    TestAclBitmaskRegression();

    std::printf("Native Vergil.Launcher security tests finished. Failures: %d\n", g_failures);
    return g_failures == 0 ? 0 : 1;
}
