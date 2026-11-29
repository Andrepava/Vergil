#include "LauncherSecurity.h"

#include <aclapi.h>
#include <sddl.h>
#include <shlobj.h>
#include <algorithm>
#include <cwctype>
#include <utility>

namespace vergil::launcher
{
    namespace
    {
        bool GetKnownFolderString(REFKNOWNFOLDERID folderId, std::wstring& out)
        {
            PWSTR raw = nullptr;
            HRESULT hr = SHGetKnownFolderPath(folderId, KF_FLAG_DONT_VERIFY | KF_FLAG_NO_ALIAS, nullptr, &raw);
            if (FAILED(hr) || raw == nullptr || raw[0] == L'\0')
            {
                if (raw != nullptr)
                {
                    CoTaskMemFree(raw);
                }
                return false;
            }

            out.assign(raw);
            CoTaskMemFree(raw);

            while (out.size() > 3 && (out.back() == L'\\' || out.back() == L'/'))
            {
                out.pop_back();
            }
            return true;
        }

        bool EqualsIgnoreCase(const std::wstring& a, const std::wstring& b)
        {
            return a.size() == b.size() && _wcsicmp(a.c_str(), b.c_str()) == 0;
        }

        bool ContainsIgnoreCase(const std::wstring& haystack, const std::wstring& needle)
        {
            if (needle.empty() || needle.size() > haystack.size())
            {
                return false;
            }

            auto it = std::search(
                haystack.begin(), haystack.end(),
                needle.begin(), needle.end(),
                [](wchar_t c1, wchar_t c2) { return std::towlower(c1) == std::towlower(c2); });
            return it != haystack.end();
        }

        bool EndsWithIgnoreCase(const std::wstring& value, const std::wstring& suffix)
        {
            if (suffix.size() > value.size())
            {
                return false;
            }
            return _wcsicmp(value.c_str() + (value.size() - suffix.size()), suffix.c_str()) == 0;
        }

        bool StartsWithExact(const std::wstring& value, const std::wstring& prefix)
        {
            return value.size() >= prefix.size() && value.compare(0, prefix.size(), prefix) == 0;
        }

        std::wstring StripExtendedPrefix(std::wstring path)
        {
            if (StartsWithExact(path, L"\\\\?\\UNC\\"))
            {
                return L"\\\\" + path.substr(8);
            }
            if (StartsWithExact(path, L"\\\\?\\"))
            {
                return path.substr(4);
            }
            return path;
        }

        bool HasForbiddenControlOrQuoteChars(const std::wstring& s)
        {
            for (wchar_t c : s)
            {
                if (c < 0x20 || c == L'"' || c == L'\'' || c == L'`' || c == L'&' || c == L'|' || c == L';' || c == L'<' || c == L'>')
                {
                    return true;
                }
            }
            return false;
        }

        bool IsValidPipeName(const std::wstring& pipeName)
        {
            const std::wstring prefix = L"vergil-elevated-";
            if (!StartsWithExact(pipeName, prefix))
            {
                return false;
            }
            if (pipeName.size() < prefix.size() + 8 || pipeName.size() > 80)
            {
                return false;
            }
            for (size_t i = prefix.size(); i < pipeName.size(); ++i)
            {
                wchar_t c = pipeName[i];
                bool ok = (c >= L'0' && c <= L'9') || (c >= L'a' && c <= L'z') || (c >= L'A' && c <= L'Z') || c == L'-';
                if (!ok)
                {
                    return false;
                }
            }
            return true;
        }

        bool IsValidCallerPid(const std::wstring& pidStr)
        {
            if (pidStr.empty() || pidStr.size() > 10)
            {
                return false;
            }
            unsigned long long value = 0;
            for (wchar_t c : pidStr)
            {
                if (c < L'0' || c > L'9')
                {
                    return false;
                }
                value = (value * 10) + static_cast<unsigned long long>(c - L'0');
                if (value > 4194304ULL)
                {
                    return false;
                }
            }
            return value >= 1ULL;
        }

        bool IsValidCallerSid(const std::wstring& sidStr)
        {
            if (sidStr.size() < 10 || sidStr.size() > 96 || !StartsWithExact(sidStr, L"S-1-5-"))
            {
                return false;
            }
            for (wchar_t c : sidStr)
            {
                bool ok = (c >= L'0' && c <= L'9') || c == L'S' || c == L'-';
                if (!ok)
                {
                    return false;
                }
            }
            PSID parsedSid = nullptr;
            if (!ConvertStringSidToSidW(sidStr.c_str(), &parsedSid))
            {
                return false;
            }
            LocalFree(parsedSid);
            return true;
        }

        bool IsValidTokenFilePath(const std::wstring& path)
        {
            if (path.size() < 24 || path.size() > 260)
            {
                return false;
            }
            if (HasForbiddenControlOrQuoteChars(path))
            {
                return false;
            }
            // Require drive-letter absolute path (no UNC, no device paths, no relative paths).
            if (!((path[0] >= L'A' && path[0] <= L'Z') || (path[0] >= L'a' && path[0] <= L'z'))
                || path[1] != L':'
                || path[2] != L'\\')
            {
                return false;
            }
            if (path.find(L'/') != std::wstring::npos || path.find(L"..") != std::wstring::npos)
            {
                return false;
            }
            if (!ContainsIgnoreCase(path, L"\\VERGIL\\ipc\\token-"))
            {
                return false;
            }
            if (!EndsWithIgnoreCase(path, L".tmp"))
            {
                return false;
            }
            return true;
        }
    }

    bool ResolveFixedProtectedPaths(ProtectedPaths& out, std::wstring& error)
    {
        std::wstring pf;
        if (!GetKnownFolderString(FOLDERID_ProgramFiles, pf))
        {
            error = L"Unable to resolve Windows Program Files Known Folder.";
            return false;
        }

        out.programFilesDir = pf;
        out.installDir = pf + L"\\VERGIL\\Elevated";
        out.launcherExe = out.installDir + L"\\Vergil.Launcher.exe";
        out.workerExe = out.installDir + L"\\Vergil.Elevated.exe";
        return true;
    }

    bool HasReparsePointInPath(const std::wstring& path)
    {
        if (path.empty())
        {
            return true;
        }

        std::wstring current = StripExtendedPrefix(path);
        while (current.size() > 3 && current.back() == L'\\')
        {
            current.pop_back();
        }

        for (;;)
        {
            DWORD attrs = GetFileAttributesW(current.c_str());
            if (attrs == INVALID_FILE_ATTRIBUTES)
            {
                return true; // Fail closed.
            }
            if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            {
                return true;
            }

            if (current.size() <= 3 && current[1] == L':')
            {
                break;
            }

            size_t slash = current.find_last_of(L'\\');
            if (slash == std::wstring::npos)
            {
                break;
            }
            if (slash == 2 && current[1] == L':')
            {
                current = current.substr(0, 3);
            }
            else
            {
                current = current.substr(0, slash);
            }
        }

        return false;
    }

    bool VerifyCanonicalPathMatches(const std::wstring& existingPath, const std::wstring& expectedPath, bool isDirectory, std::wstring& error)
    {
        if (HasReparsePointInPath(existingPath))
        {
            error = L"Path contains a symbolic link, junction, or reparse point: " + existingPath;
            return false;
        }

        DWORD flags = isDirectory ? FILE_FLAG_BACKUP_SEMANTICS : FILE_ATTRIBUTE_NORMAL;
        HANDLE h = CreateFileW(
            existingPath.c_str(),
            FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr,
            OPEN_EXISTING,
            flags,
            nullptr);

        if (h == INVALID_HANDLE_VALUE)
        {
            error = L"Unable to open protected path: " + existingPath;
            return false;
        }

        BY_HANDLE_FILE_INFORMATION info{};
        bool infoOk = GetFileInformationByHandle(h, &info) != FALSE;
        bool isDirAttr = infoOk && ((info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0);
        if (!infoOk || isDirAttr != isDirectory)
        {
            CloseHandle(h);
            error = L"Protected path type mismatch: " + existingPath;
            return false;
        }

        wchar_t finalBuf[1024]{};
        DWORD len = GetFinalPathNameByHandleW(h, finalBuf, static_cast<DWORD>(std::size(finalBuf)), FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
        CloseHandle(h);

        if (len == 0 || len >= std::size(finalBuf))
        {
            error = L"Unable to resolve canonical final path: " + existingPath;
            return false;
        }

        std::wstring canonical = StripExtendedPrefix(std::wstring(finalBuf, len));
        while (canonical.size() > 3 && canonical.back() == L'\\')
        {
            canonical.pop_back();
        }

        std::wstring normalizedExpected = StripExtendedPrefix(expectedPath);
        while (normalizedExpected.size() > 3 && normalizedExpected.back() == L'\\')
        {
            normalizedExpected.pop_back();
        }

        if (!EqualsIgnoreCase(canonical, normalizedExpected))
        {
            error = L"Canonical path does not match fixed protected installation path.";
            return false;
        }

        return true;
    }

    bool HasForbiddenUnprivilegedWriteMask(ACCESS_MASK mask)
    {
        // Atomic write/delete/ACL/ownership + generic write/all bits ONLY (0x500D0156).
        // Deliberately excludes composite FILE_GENERIC_WRITE (which includes READ_CONTROL and SYNCHRONIZE),
        // FILE_GENERIC_READ, FILE_GENERIC_EXECUTE, READ_CONTROL, and SYNCHRONIZE.
        constexpr ACCESS_MASK kForbiddenWriteMask =
            FILE_WRITE_DATA
            | FILE_APPEND_DATA
            | FILE_WRITE_EA
            | FILE_WRITE_ATTRIBUTES
            | FILE_DELETE_CHILD
            | DELETE
            | WRITE_DAC
            | WRITE_OWNER
            | GENERIC_WRITE
            | GENERIC_ALL;

        return (mask & kForbiddenWriteMask) != 0;
    }

    bool VerifyRestrictiveAcl(const std::wstring& path, std::wstring& error)
    {
        PACL dacl = nullptr;
        PSECURITY_DESCRIPTOR sd = nullptr;
        DWORD res = GetNamedSecurityInfoW(
            path.c_str(),
            SE_FILE_OBJECT,
            DACL_SECURITY_INFORMATION,
            nullptr,
            nullptr,
            &dacl,
            nullptr,
            &sd);

        if (res != ERROR_SUCCESS || sd == nullptr || dacl == nullptr)
        {
            if (sd != nullptr)
            {
                LocalFree(sd);
            }
            error = L"Unable to read NTFS DACL for protected path: " + path;
            return false;
        }

        const WELL_KNOWN_SID_TYPE disallowedTypes[] = {
            WinWorldSid,
            WinAuthenticatedUserSid,
            WinBuiltinUsersSid,
            WinInteractiveSid
        };

        std::vector<std::vector<BYTE>> disallowedSids;
        for (WELL_KNOWN_SID_TYPE sidType : disallowedTypes)
        {
            DWORD sidSize = SECURITY_MAX_SID_SIZE;
            std::vector<BYTE> buf(sidSize);
            if (!CreateWellKnownSid(sidType, nullptr, buf.data(), &sidSize))
            {
                LocalFree(sd);
                error = L"Failed to construct well-known SID for ACL validation.";
                return false;
            }
            buf.resize(sidSize);
            disallowedSids.push_back(std::move(buf));
        }

        ACL_SIZE_INFORMATION aclInfo{};
        if (!GetAclInformation(dacl, &aclInfo, sizeof(aclInfo), AclSizeInformation))
        {
            LocalFree(sd);
            error = L"Failed to inspect NTFS DACL entries: " + path;
            return false;
        }

        for (DWORD i = 0; i < aclInfo.AceCount; ++i)
        {
            LPVOID acePtr = nullptr;
            if (!GetAce(dacl, i, &acePtr) || acePtr == nullptr)
            {
                LocalFree(sd);
                error = L"Failed to read NTFS ACE entry: " + path;
                return false;
            }

            auto* header = static_cast<PACE_HEADER>(acePtr);
            if (header->AceType != ACCESS_ALLOWED_ACE_TYPE)
            {
                continue;
            }

            auto* allowAce = static_cast<PACCESS_ALLOWED_ACE>(acePtr);
            PSID aceSid = reinterpret_cast<PSID>(&allowAce->SidStart);

            for (const auto& disallowed : disallowedSids)
            {
                if (EqualSid(aceSid, const_cast<BYTE*>(disallowed.data())))
                {
                    if (HasForbiddenUnprivilegedWriteMask(allowAce->Mask))
                    {
                        LocalFree(sd);
                        error = L"NTFS ACL permits non-administrator write access on: " + path;
                        return false;
                    }
                }
            }
        }

        LocalFree(sd);
        return true;
    }

    bool VerifyProtectedDeployment(const ProtectedPaths& paths, const std::wstring& currentExePath, std::wstring& error)
    {
        // Also verify parent VERGIL directory inside Program Files so unprivileged users cannot rename Elevated.
        std::wstring parentVergilDir = paths.programFilesDir + L"\\VERGIL";
        if (!VerifyCanonicalPathMatches(parentVergilDir, parentVergilDir, true, error))
        {
            return false;
        }
        if (!VerifyRestrictiveAcl(parentVergilDir, error))
        {
            return false;
        }
        if (!VerifyCanonicalPathMatches(paths.installDir, paths.installDir, true, error))
        {
            return false;
        }
        if (!VerifyRestrictiveAcl(paths.installDir, error))
        {
            return false;
        }
        if (!VerifyCanonicalPathMatches(currentExePath, paths.launcherExe, false, error))
        {
            return false;
        }
        if (!VerifyRestrictiveAcl(paths.launcherExe, error))
        {
            return false;
        }

        const wchar_t* requiredFiles[] = {
            L"Vergil.Elevated.exe",
            L"hostfxr.dll",
            L"hostpolicy.dll",
            L"coreclr.dll",
            L"Vergil.Elevated.deps.json",
            L"Vergil.Elevated.runtimeconfig.json"
        };

        for (const wchar_t* fileName : requiredFiles)
        {
            std::wstring full = paths.installDir + L"\\" + fileName;
            if (!VerifyCanonicalPathMatches(full, full, false, error))
            {
                return false;
            }
            if (!VerifyRestrictiveAcl(full, error))
            {
                return false;
            }
        }

        return true;
    }

    bool ValidateAndFormatWorkerArguments(
        int argc,
        const wchar_t* const* argv,
        const std::wstring& fixedWorkerExe,
        ValidatedWorkerArgs& out,
        std::wstring& error)
    {
        // Expect exact argv layout: argv[0] + 4 key-value pairs = 9 entries.
        if (argc != 9 || argv == nullptr)
        {
            error = L"Invalid argument count: expected exact 4 IPC bootstrap parameters.";
            return false;
        }

        bool hasPipe = false;
        bool hasPid = false;
        bool hasSid = false;
        bool hasToken = false;

        for (int i = 1; i < argc; i += 2)
        {
            if (argv[i] == nullptr || argv[i + 1] == nullptr)
            {
                error = L"Null command-line argument encountered.";
                return false;
            }

            std::wstring flag(argv[i]);
            std::wstring value(argv[i + 1]);

            if (flag == L"--pipe")
            {
                if (hasPipe || !IsValidPipeName(value))
                {
                    error = L"Invalid or duplicate --pipe argument.";
                    return false;
                }
                out.pipeName = value;
                hasPipe = true;
            }
            else if (flag == L"--caller-pid")
            {
                if (hasPid || !IsValidCallerPid(value))
                {
                    error = L"Invalid or duplicate --caller-pid argument.";
                    return false;
                }
                out.callerPid = value;
                hasPid = true;
            }
            else if (flag == L"--caller-sid")
            {
                if (hasSid || !IsValidCallerSid(value))
                {
                    error = L"Invalid or duplicate --caller-sid argument.";
                    return false;
                }
                out.callerSid = value;
                hasSid = true;
            }
            else if (flag == L"--token-file")
            {
                if (hasToken || !IsValidTokenFilePath(value))
                {
                    error = L"Invalid or duplicate --token-file argument.";
                    return false;
                }
                out.tokenFilePath = value;
                hasToken = true;
            }
            else
            {
                error = L"Unrecognized command-line flag rejected: " + flag;
                return false;
            }
        }

        if (!hasPipe || !hasPid || !hasSid || !hasToken)
        {
            error = L"Missing required IPC bootstrap arguments.";
            return false;
        }

        out.commandLine =
            L"\"" + fixedWorkerExe + L"\" "
            + L"--pipe " + out.pipeName
            + L" --caller-pid " + out.callerPid
            + L" --caller-sid " + out.callerSid
            + L" --token-file \"" + out.tokenFilePath + L"\"";

        return true;
    }

    std::vector<wchar_t> BuildCleanEnvironmentBlock(
        const std::wstring& system32Dir,
        const std::wstring& windowsDir,
        const std::wstring& programFilesDir,
        const std::wstring& programFilesX86Dir,
        const std::wstring& programDataDir)
    {
        std::wstring systemDrive = windowsDir.size() >= 2 ? windowsDir.substr(0, 2) : L"C:";
        std::wstring systemTemp = windowsDir + L"\\Temp";
        std::wstring trustedPath = system32Dir + L";" + windowsDir + L";" + system32Dir + L"\\Wbem";

        std::vector<std::pair<std::wstring, std::wstring>> entries = {
            { L"ALLUSERSPROFILE", programDataDir },
            { L"COMPlus_EnableDiagnostics", L"0" },
            { L"CORECLR_ENABLE_PROFILING", L"0" },
            { L"ComSpec", system32Dir + L"\\cmd.exe" },
            { L"DOTNET_ENABLE_PROFILING", L"0" },
            { L"DOTNET_EnableDiagnostics", L"0" },
            { L"DOTNET_MULTILEVEL_LOOKUP", L"0" },
            { L"PATH", trustedPath },
            { L"PATHEXT", L".EXE" },
            { L"PROCESSOR_ARCHITECTURE", L"AMD64" },
            { L"ProgramData", programDataDir },
            { L"ProgramFiles", programFilesDir },
            { L"ProgramFiles(x86)", programFilesX86Dir },
            { L"SystemDrive", systemDrive },
            { L"SystemRoot", windowsDir },
            { L"TEMP", systemTemp },
            { L"TMP", systemTemp },
            { L"WINDIR", windowsDir }
        };

        // Windows CreateProcessW requires Unicode environment blocks sorted case-insensitively by variable name.
        std::sort(entries.begin(), entries.end(), [](const auto& a, const auto& b) {
            return _wcsicmp(a.first.c_str(), b.first.c_str()) < 0;
        });

        std::vector<wchar_t> block;
        for (const auto& [k, v] : entries)
        {
            if (k.empty() || v.empty())
            {
                continue;
            }
            block.insert(block.end(), k.begin(), k.end());
            block.push_back(L'=');
            block.insert(block.end(), v.begin(), v.end());
            block.push_back(L'\0');
        }
        block.push_back(L'\0');
        return block;
    }

    bool QueryTrustedSystemDirectories(
        std::wstring& system32Dir,
        std::wstring& windowsDir,
        std::wstring& programFilesDir,
        std::wstring& programFilesX86Dir,
        std::wstring& programDataDir,
        std::wstring& error)
    {
        wchar_t sysBuf[MAX_PATH]{};
        UINT sysLen = GetSystemDirectoryW(sysBuf, MAX_PATH);
        if (sysLen == 0 || sysLen >= MAX_PATH)
        {
            error = L"GetSystemDirectoryW failed.";
            return false;
        }
        system32Dir.assign(sysBuf, sysLen);

        wchar_t winBuf[MAX_PATH]{};
        UINT winLen = GetSystemWindowsDirectoryW(winBuf, MAX_PATH);
        if (winLen == 0 || winLen >= MAX_PATH)
        {
            error = L"GetSystemWindowsDirectoryW failed.";
            return false;
        }
        windowsDir.assign(winBuf, winLen);

        if (!GetKnownFolderString(FOLDERID_ProgramFiles, programFilesDir)
            || !GetKnownFolderString(FOLDERID_ProgramFilesX86, programFilesX86Dir)
            || !GetKnownFolderString(FOLDERID_ProgramData, programDataDir))
        {
            error = L"SHGetKnownFolderPath failed for system directories.";
            return false;
        }

        return true;
    }
}
