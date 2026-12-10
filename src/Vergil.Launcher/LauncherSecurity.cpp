#include "LauncherSecurity.h"

#include <aclapi.h>
#include <sddl.h>
#include <shlobj.h>
#include <algorithm>
#include <cstdio>
#include <cwctype>
#include <stack>
#include <utility>

namespace vergil::launcher
{
    namespace
    {
        constexpr wchar_t kAdministratorsSid[] = L"S-1-5-32-544";
        constexpr wchar_t kLocalSystemSid[] = L"S-1-5-18";
        constexpr wchar_t kTrustedInstallerSid[] = L"S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        constexpr wchar_t kCreatorOwnerSid[] = L"S-1-3-0";
        constexpr wchar_t kBuiltinUsersSid[] = L"S-1-5-32-545";
        constexpr wchar_t kAuthenticatedUsersSid[] = L"S-1-5-11";

        constexpr ACCESS_MASK kProgramDataForbiddenMask =
            FILE_DELETE_CHILD
            | DELETE
            | WRITE_DAC
            | WRITE_OWNER
            | GENERIC_WRITE
            | GENERIC_ALL;

        constexpr ACCESS_MASK kWindowsProgramDataUsersCreateMask =
            FILE_WRITE_DATA
            | FILE_APPEND_DATA
            | FILE_WRITE_EA
            | FILE_WRITE_ATTRIBUTES; // 0x00000116

        constexpr ACCESS_MASK kDriveRootForbiddenMask =
            FILE_DELETE_CHILD
            | DELETE
            | WRITE_DAC
            | WRITE_OWNER
            | GENERIC_WRITE
            | GENERIC_ALL;

        constexpr DWORD kMaxBootstrapTokenFileBytes = 128;

        bool GetKnownFolderString(REFKNOWNFOLDERID folderId, std::wstring& out, HANDLE userToken = nullptr)
        {
            PWSTR raw = nullptr;
            HRESULT hr = SHGetKnownFolderPath(folderId, KF_FLAG_DONT_VERIFY | KF_FLAG_NO_ALIAS, userToken, &raw);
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

        bool SidToString(PSID sid, std::wstring& out)
        {
            if (sid == nullptr || !IsValidSid(sid))
            {
                return false;
            }
            LPWSTR raw = nullptr;
            if (!ConvertSidToStringSidW(sid, &raw) || raw == nullptr)
            {
                return false;
            }
            out.assign(raw);
            LocalFree(raw);
            return true;
        }

        bool IsTrustedPrincipalSidString(const std::wstring& sidStr)
        {
            return EqualsIgnoreCase(sidStr, kAdministratorsSid)
                || EqualsIgnoreCase(sidStr, kLocalSystemSid)
                || EqualsIgnoreCase(sidStr, kTrustedInstallerSid);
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

        bool IsValidCallerPid(const std::wstring& pidStr, DWORD& outPid)
        {
            outPid = 0;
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
            if (value < 1ULL)
            {
                return false;
            }
            outPid = static_cast<DWORD>(value);
            return true;
        }

        bool IsValidCallerSid(const std::wstring& sidStr)
        {
            PSID parsedSid = nullptr;
            if (!ConvertStringSidToSidW(sidStr.c_str(), &parsedSid))
            {
                return false;
            }
            // The desktop sends WindowsIdentity.User.Value. Require that canonical form,
            // excluding aliases and any trailing text before forwarding the argument.
            std::wstring canonical;
            bool valid = SidToString(parsedSid, canonical) && canonical == sidStr;
            LocalFree(parsedSid);
            return valid;
        }

        bool IsValidTokenFilePath(const std::wstring& path)
        {
            if (path.size() < 24 || path.size() > 260)
            {
                return false;
            }
            if (!((path[0] >= L'A' && path[0] <= L'Z') || (path[0] >= L'a' && path[0] <= L'z'))
                || path[1] != L':'
                || path[2] != L'\\')
            {
                return false;
            }
            // Validate DOS path components before any API can normalize traversal or aliases.
            for (size_t start = 3; start < path.size(); )
            {
                size_t end = path.find(L'\\', start);
                std::wstring component = path.substr(start, end - start);
                if (component.empty() || component.back() == L'.' || component.back() == L' '
                    || component.find_first_of(L":/\"<>|?*") != std::wstring::npos
                    || std::any_of(component.begin(), component.end(), [](wchar_t c) { return c < 32; }))
                    return false;
                if (end == std::wstring::npos)
                {
                    return EndsWithIgnoreCase(path.substr(0, start), L"\\VERGIL\\ipc\\")
                        && _wcsnicmp(component.c_str(), L"token-", 6) == 0 && EndsWithIgnoreCase(component, L".tmp");
                }
                start = end + 1;
            }
            return false;
        }

        bool IsValidSessionScope(const std::wstring& scope)
        {
            return scope == L"readonly"
                || scope == L"maint-dism-cleanup"
                || scope == L"maint-dism-restore"
                || scope == L"maint-sfc-scannow"
                || scope == L"defender-quick-scan"
                || scope == L"defender-signature-update";
        }

        bool VerifyRecursiveSubtreeDeployment(const std::wstring& rootDir, std::wstring& error)
        {
            std::stack<std::wstring> pending;
            pending.push(rootDir);

            while (!pending.empty())
            {
                std::wstring currentDir = std::move(pending.top());
                pending.pop();

                std::wstring pattern = currentDir + L"\\*";
                WIN32_FIND_DATAW fd{};
                HANDLE hFind = FindFirstFileExW(
                    pattern.c_str(),
                    FindExInfoBasic,
                    &fd,
                    FindExSearchNameMatch,
                    nullptr,
                    0);

                if (hFind == INVALID_HANDLE_VALUE)
                {
                    error = L"Unable to enumerate protected deployment directory: " + currentDir;
                    return false;
                }

                do
                {
                    if (wcscmp(fd.cFileName, L".") == 0 || wcscmp(fd.cFileName, L"..") == 0)
                    {
                        continue;
                    }

                    std::wstring entryPath = currentDir + L"\\" + fd.cFileName;
                    if ((fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                    {
                        FindClose(hFind);
                        error = L"Unexpected reparse point detected inside protected deployment directory: " + entryPath;
                        return false;
                    }

                    bool isSubDir = (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
                    if (!VerifyCanonicalPathMatches(entryPath, entryPath, isSubDir, error))
                    {
                        FindClose(hFind);
                        return false;
                    }

                    if (!VerifySecurityDescriptor(entryPath, SecurityDescriptorScope::ApplicationOwned, error))
                    {
                        FindClose(hFind);
                        return false;
                    }

                    if (isSubDir)
                    {
                        pending.push(std::move(entryPath));
                    }
                } while (FindNextFileW(hFind, &fd) != FALSE);

                DWORD findErr = GetLastError();
                FindClose(hFind);
                if (findErr != ERROR_NO_MORE_FILES)
                {
                    error = L"Incomplete enumeration of protected deployment directory: " + currentDir;
                    return false;
                }
            }

            return true;
        }
    }

    WorkerContainmentOps WorkerContainmentOps::CreateDefaultWin32()
    {
        WorkerContainmentOps ops{};
        ops.createJobObject = []() -> HANDLE {
            return CreateJobObjectW(nullptr, nullptr);
        };
        ops.configureJobObject = [](HANDLE job, JOBOBJECT_EXTENDED_LIMIT_INFORMATION* info) -> BOOL {
            return SetInformationJobObject(job, JobObjectExtendedLimitInformation, info, sizeof(*info));
        };
        ops.createSuspendedProcess = [](
            const wchar_t* app,
            wchar_t* cmdLine,
            void* env,
            const wchar_t* cwd,
            STARTUPINFOW* si,
            PROCESS_INFORMATION* pi) -> BOOL {
            return CreateProcessW(
                app,
                cmdLine,
                nullptr,
                nullptr,
                FALSE, // bInheritHandles = FALSE
                CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW | CREATE_SUSPENDED,
                env,
                cwd,
                si,
                pi);
        };
        ops.assignProcessToJob = [](HANDLE job, HANDLE process) -> BOOL {
            return AssignProcessToJobObject(job, process);
        };
        ops.resumeMainThread = [](HANDLE thread) -> DWORD {
            return ResumeThread(thread);
        };
        ops.terminateProcess = [](HANDLE process, UINT code) -> BOOL {
            return TerminateProcess(process, code);
        };
        ops.waitForSingleObject = [](HANDLE handle, DWORD timeoutMs) -> DWORD {
            return WaitForSingleObject(handle, timeoutMs);
        };
        ops.getExitCodeProcess = [](HANDLE process, DWORD* exitCode) -> BOOL {
            return GetExitCodeProcess(process, exitCode);
        };
        ops.closeHandle = [](HANDLE handle) -> BOOL {
            return CloseHandle(handle);
        };
        return ops;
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
        out.vergilDir = pf + L"\\VERGIL";
        out.desktopExe = out.vergilDir + L"\\Vergil.Desktop.exe";
        out.installDir = out.vergilDir + L"\\Elevated";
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

        DWORD flags = isDirectory
            ? (FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
            : (FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT);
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
        bool isReparse = infoOk && ((info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0);
        bool isDirAttr = infoOk && ((info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0);
        if (!infoOk || isReparse || isDirAttr != isDirectory)
        {
            CloseHandle(h);
            error = L"Protected path type or reparse mismatch: " + existingPath;
            return false;
        }

        if (!isDirectory && info.nNumberOfLinks != 1)
        {
            CloseHandle(h);
            error = L"Protected file must have exactly one hard link: " + existingPath;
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
        // Matches TrustedPrincipalPolicy.ForbiddenUnprivilegedWriteMask and Install-Vergil.ps1.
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

    bool EvaluateSecurityDescriptorPolicy(
        PSID ownerSid,
        PACL dacl,
        SecurityDescriptorScope scope,
        const std::wstring& pathLabel,
        std::wstring& error)
    {
        std::wstring ownerSidStr;
        if (!SidToString(ownerSid, ownerSidStr))
        {
            error = L"Unable to resolve owner SID for: " + pathLabel;
            return false;
        }

        if (!IsTrustedPrincipalSidString(ownerSidStr))
        {
            error = L"Untrusted owner SID '" + ownerSidStr + L"' on: " + pathLabel;
            return false;
        }

        if (dacl == nullptr)
        {
            error = L"NULL DACL rejected on: " + pathLabel;
            return false;
        }

        ACL_SIZE_INFORMATION aclInfo{};
        if (!GetAclInformation(dacl, &aclInfo, sizeof(aclInfo), AclSizeInformation))
        {
            error = L"Failed to inspect NTFS DACL entries: " + pathLabel;
            return false;
        }

        if (aclInfo.AceCount == 0)
        {
            error = L"Empty DACL (0 ACEs) rejected on: " + pathLabel;
            return false;
        }

        for (DWORD i = 0; i < aclInfo.AceCount; ++i)
        {
            LPVOID acePtr = nullptr;
            if (!GetAce(dacl, i, &acePtr) || acePtr == nullptr)
            {
                error = L"Failed to read NTFS ACE entry: " + pathLabel;
                return false;
            }

            auto* header = static_cast<PACE_HEADER>(acePtr);
            if (header->AceType == ACCESS_DENIED_ACE_TYPE
                || header->AceType == SYSTEM_AUDIT_ACE_TYPE
                || header->AceType == SYSTEM_ALARM_ACE_TYPE)
            {
                continue;
            }

            if (header->AceType != ACCESS_ALLOWED_ACE_TYPE)
            {
                // Fail closed on object, callback, compound, or unknown allow ACE types.
                error = L"Unsupported or ambiguous ACE type rejected on: " + pathLabel;
                return false;
            }

            auto* allowAce = static_cast<PACCESS_ALLOWED_ACE>(acePtr);
            PSID aceSid = reinterpret_cast<PSID>(&allowAce->SidStart);

            std::wstring aceSidStr;
            if (!SidToString(aceSid, aceSidStr))
            {
                error = L"Unresolvable principal SID in ACE on: " + pathLabel;
                return false;
            }

            if (IsTrustedPrincipalSidString(aceSidStr))
            {
                continue;
            }

            if (!HasForbiddenUnprivilegedWriteMask(allowAce->Mask))
            {
                continue;
            }

            bool isInheritOnly = (header->AceFlags & INHERIT_ONLY_ACE) != 0;

            if (scope == SecurityDescriptorScope::WindowsProgramFilesRoot)
            {
                if (isInheritOnly && EqualsIgnoreCase(aceSidStr, kCreatorOwnerSid))
                {
                    continue;
                }
            }
            else if (scope == SecurityDescriptorScope::WindowsProgramDataRoot)
            {
                if (isInheritOnly && EqualsIgnoreCase(aceSidStr, kCreatorOwnerSid))
                {
                    continue;
                }

                constexpr ACCESS_MASK kForbiddenWriteMask =
                    FILE_WRITE_DATA | FILE_APPEND_DATA | FILE_WRITE_EA | FILE_WRITE_ATTRIBUTES
                    | FILE_DELETE_CHILD | DELETE | WRITE_DAC | WRITE_OWNER | GENERIC_WRITE | GENERIC_ALL;
                if (EqualsIgnoreCase(aceSidStr, kBuiltinUsersSid)
                    && (allowAce->Mask & kProgramDataForbiddenMask) == 0
                    && ((allowAce->Mask & kForbiddenWriteMask) & ~kWindowsProgramDataUsersCreateMask) == 0)
                {
                    continue;
                }
            }
            else if (scope == SecurityDescriptorScope::WindowsDriveRoot)
            {
                if (isInheritOnly)
                {
                    continue;
                }

                constexpr ACCESS_MASK kForbiddenWriteMask =
                    FILE_WRITE_DATA | FILE_APPEND_DATA | FILE_WRITE_EA | FILE_WRITE_ATTRIBUTES
                    | FILE_DELETE_CHILD | DELETE | WRITE_DAC | WRITE_OWNER | GENERIC_WRITE | GENERIC_ALL;
                if (EqualsIgnoreCase(aceSidStr, kAuthenticatedUsersSid)
                    && (allowAce->Mask & kDriveRootForbiddenMask) == 0
                    && ((allowAce->Mask & kForbiddenWriteMask) & ~static_cast<ACCESS_MASK>(FILE_APPEND_DATA)) == 0)
                {
                    continue;
                }
            }

            error = L"Untrusted principal '" + aceSidStr + L"' holds forbidden write/delete/ACL rights on: " + pathLabel;
            return false;
        }

        return true;
    }

    bool EvaluateSddlSecurityDescriptorPolicy(
        const std::wstring& sddl,
        SecurityDescriptorScope scope,
        const std::wstring& pathLabel,
        std::wstring& error)
    {
        if (sddl.empty())
        {
            error = L"SDDL string is empty for: " + pathLabel;
            return false;
        }

        PSECURITY_DESCRIPTOR sd = nullptr;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl.c_str(), SDDL_REVISION_1, &sd, nullptr) || sd == nullptr)
        {
            error = L"ConvertStringSecurityDescriptorToSecurityDescriptorW failed for: " + pathLabel;
            return false;
        }

        PSID ownerSid = nullptr;
        BOOL ownerDefaulted = FALSE;
        if (!GetSecurityDescriptorOwner(sd, &ownerSid, &ownerDefaulted))
        {
            LocalFree(sd);
            error = L"GetSecurityDescriptorOwner failed for: " + pathLabel;
            return false;
        }

        BOOL daclPresent = FALSE;
        PACL dacl = nullptr;
        BOOL daclDefaulted = FALSE;
        if (!GetSecurityDescriptorDacl(sd, &daclPresent, &dacl, &daclDefaulted))
        {
            LocalFree(sd);
            error = L"GetSecurityDescriptorDacl failed for: " + pathLabel;
            return false;
        }

        bool ok = EvaluateSecurityDescriptorPolicy(ownerSid, daclPresent ? dacl : nullptr, scope, pathLabel, error);
        LocalFree(sd);
        return ok;
    }

    bool VerifySecurityDescriptor(
        const std::wstring& path,
        SecurityDescriptorScope scope,
        std::wstring& error)
    {
        PSID ownerSid = nullptr;
        PACL dacl = nullptr;
        PSECURITY_DESCRIPTOR sd = nullptr;
        DWORD res = GetNamedSecurityInfoW(
            path.c_str(),
            SE_FILE_OBJECT,
            OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
            &ownerSid,
            nullptr,
            &dacl,
            nullptr,
            &sd);

        if (res != ERROR_SUCCESS || sd == nullptr)
        {
            if (sd != nullptr)
            {
                LocalFree(sd);
            }
            error = L"Unable to read NTFS owner/DACL for protected path: " + path;
            return false;
        }

        bool ok = EvaluateSecurityDescriptorPolicy(ownerSid, dacl, scope, path, error);
        LocalFree(sd);
        return ok;
    }

    bool VerifyRestrictiveAcl(const std::wstring& path, std::wstring& error)
    {
        return VerifySecurityDescriptor(path, SecurityDescriptorScope::ApplicationOwned, error);
    }

    bool VerifyProtectedDeployment(const ProtectedPaths& paths, const std::wstring& currentExePath, std::wstring& error)
    {
        // 1. Validate Windows-managed drive root and Program Files root ancestors.
        if (paths.programFilesDir.size() >= 3 && paths.programFilesDir[1] == L':' && paths.programFilesDir[2] == L'\\')
        {
            std::wstring driveRoot = paths.programFilesDir.substr(0, 3);
            if (!VerifySecurityDescriptor(driveRoot, SecurityDescriptorScope::WindowsDriveRoot, error))
            {
                return false;
            }
        }

        if (!VerifyCanonicalPathMatches(paths.programFilesDir, paths.programFilesDir, true, error))
        {
            return false;
        }
        if (!VerifySecurityDescriptor(paths.programFilesDir, SecurityDescriptorScope::WindowsProgramFilesRoot, error))
        {
            return false;
        }

        // 2. Verify parent VERGIL directory inside Program Files (ApplicationOwned).
        std::wstring parentVergilDir = paths.vergilDir.empty() ? (paths.programFilesDir + L"\\VERGIL") : paths.vergilDir;
        if (!VerifyCanonicalPathMatches(parentVergilDir, parentVergilDir, true, error))
        {
            return false;
        }
        if (!VerifySecurityDescriptor(parentVergilDir, SecurityDescriptorScope::ApplicationOwned, error))
        {
            return false;
        }

        // 3. Verify Elevated directory and launcher self-location (ApplicationOwned).
        if (!VerifyCanonicalPathMatches(paths.installDir, paths.installDir, true, error))
        {
            return false;
        }
        if (!VerifySecurityDescriptor(paths.installDir, SecurityDescriptorScope::ApplicationOwned, error))
        {
            return false;
        }
        if (!VerifyCanonicalPathMatches(currentExePath, paths.launcherExe, false, error))
        {
            return false;
        }
        if (!VerifySecurityDescriptor(paths.launcherExe, SecurityDescriptorScope::ApplicationOwned, error))
        {
            return false;
        }

        // 4. Verify all required self-contained worker/runtime files exist.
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
        }

        // 5. V-03: Recursively verify EVERY subdirectory and EVERY file in Elevated
        //    (covering all managed assemblies, native runtime dependencies, and config files).
        if (!VerifyRecursiveSubtreeDeployment(paths.installDir, error))
        {
            return false;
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
        // Expect exact argv layout: argv[0] + 6 key-value pairs = 13 entries.
        if (argc != 13 || argv == nullptr)
        {
            error = L"Invalid argument count: expected exact 6 IPC bootstrap parameters.";
            return false;
        }

        bool hasPipe = false;
        bool hasPid = false;
        bool hasSid = false;
        bool hasToken = false;
        bool hasIdentity = false;
        bool hasScope = false;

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
                DWORD parsedPid = 0;
                if (hasPid || !IsValidCallerPid(value, parsedPid))
                {
                    error = L"Invalid or duplicate --caller-pid argument.";
                    return false;
                }
                out.callerPid = value;
                out.callerPidValue = parsedPid;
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
            else if (flag == L"--token-id")
            {
                if (hasIdentity || value.size() != 25 || value[8] != L':'
                    || value.substr(0, 8).find_first_not_of(L"0123456789abcdefABCDEF") != std::wstring::npos
                    || value.substr(9).find_first_not_of(L"0123456789abcdefABCDEF") != std::wstring::npos
                    || value == L"00000000:0000000000000000")
                {
                    error = L"Invalid or duplicate --token-id argument.";
                    return false;
                }
                out.tokenIdentity = value;
                hasIdentity = true;
            }
            else if (flag == L"--scope")
            {
                if (hasScope || !IsValidSessionScope(value))
                {
                    error = L"Invalid or duplicate --scope argument.";
                    return false;
                }
                out.scope = value;
                hasScope = true;
            }
            else
            {
                error = L"Unrecognized command-line flag rejected: " + flag;
                return false;
            }
        }

        if (!hasPipe || !hasPid || !hasSid || !hasToken || !hasIdentity || !hasScope)
        {
            error = L"Missing required IPC bootstrap arguments.";
            return false;
        }

        out.commandLine =
            L"\"" + fixedWorkerExe + L"\" "
            + L"--pipe " + out.pipeName
            + L" --caller-pid " + out.callerPid
            + L" --caller-sid " + out.callerSid
            + L" --token-file \"" + out.tokenFilePath + L"\""
            + L" --scope " + out.scope + L" --token-id " + out.tokenIdentity;

        return true;
    }

    std::wstring BuildFinalWorkerCommandLine(
        const ValidatedWorkerArgs& args,
        uint64_t callerCreationTime100ns)
    {
        return args.commandLine + L" --caller-ctime " + std::to_wstring(callerCreationTime100ns);
    }

    bool VerifyBootstrapTokenFile(
        const std::wstring& tokenFilePath,
        const std::wstring& expectedCallerSid,
        const std::wstring& expectedIdentity,
        const std::wstring& callerLocalAppData,
        std::wstring& error)
    {
        if (callerLocalAppData.empty() || !IsValidTokenFilePath(tokenFilePath))
        {
            error = L"Bootstrap token path failed shape validation.";
            return false;
        }

        size_t separator = tokenFilePath.find_last_of(L'\\');
        std::wstring directory = callerLocalAppData;
        if (directory.back() != L'\\') directory += L'\\';
        directory += L"VERGIL\\ipc";
        if (!EqualsIgnoreCase(tokenFilePath.substr(0, separator), directory))
        {
            error = L"Bootstrap token is outside the caller's IPC directory.";
            return false;
        }
        // Open through the authenticated directory spelling, including on case-sensitive directories.
        std::wstring scopedPath = directory + tokenFilePath.substr(separator);
        if (HasReparsePointInPath(scopedPath))
        {
            error = L"Bootstrap token path or parent directory contains a reparse point.";
            return false;
        }

        HANDLE h = CreateFileW(
            scopedPath.c_str(),
            FILE_READ_ATTRIBUTES | READ_CONTROL,
            FILE_SHARE_READ,
            nullptr,
            OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT,
            nullptr);

        if (h == INVALID_HANDLE_VALUE)
        {
            error = L"Unable to open bootstrap token file handle.";
            return false;
        }

        if (GetFileType(h) != FILE_TYPE_DISK)
        {
            CloseHandle(h);
            error = L"Bootstrap token object is not a regular disk file.";
            return false;
        }

        BY_HANDLE_FILE_INFORMATION info{};
        if (!GetFileInformationByHandle(h, &info))
        {
            CloseHandle(h);
            error = L"Unable to query bootstrap token file metadata.";
            return false;
        }

        if ((info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) != 0)
        {
            CloseHandle(h);
            error = L"Bootstrap token object is a reparse point or directory.";
            return false;
        }

        if (info.nNumberOfLinks != 1)
        {
            CloseHandle(h);
            error = L"Bootstrap token file has multiple hard links.";
            return false;
        }

        uint64_t fileSize = (static_cast<uint64_t>(info.nFileSizeHigh) << 32) | info.nFileSizeLow;
        if (fileSize == 0 || fileSize > kMaxBootstrapTokenFileBytes)
        {
            CloseHandle(h);
            error = L"Bootstrap token file is empty or exceeds maximum allowed size.";
            return false;
        }

        wchar_t finalBuf[1024]{};
        DWORD len = GetFinalPathNameByHandleW(h, finalBuf, static_cast<DWORD>(std::size(finalBuf)), FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
        if (len == 0 || len >= std::size(finalBuf))
        {
            CloseHandle(h);
            error = L"Unable to resolve canonical path for bootstrap token file.";
            return false;
        }

        std::wstring canonical = StripExtendedPrefix(std::wstring(finalBuf, len));
        if (!EqualsIgnoreCase(canonical, scopedPath))
        {
            CloseHandle(h);
            error = L"Bootstrap token handle canonical path mismatch.";
            return false;
        }

        PSID ownerSid = nullptr;
        PACL dacl = nullptr;
        PSECURITY_DESCRIPTOR sd = nullptr;
        DWORD secStatus = GetSecurityInfo(
            h,
            SE_FILE_OBJECT,
            OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
            &ownerSid,
            nullptr,
            &dacl,
            nullptr,
            &sd);
        CloseHandle(h);

        if (secStatus != ERROR_SUCCESS || sd == nullptr || dacl == nullptr)
        {
            if (sd != nullptr) LocalFree(sd);
            error = L"Unable to verify bootstrap token security descriptor (missing or null DACL).";
            return false;
        }

        std::wstring ownerSidStr;
        if (!SidToString(ownerSid, ownerSidStr)
            || !(EqualsIgnoreCase(ownerSidStr, expectedCallerSid)
                 || EqualsIgnoreCase(ownerSidStr, kAdministratorsSid)
                 || EqualsIgnoreCase(ownerSidStr, kLocalSystemSid)))
        {
            LocalFree(sd);
            error = L"Bootstrap token file has untrusted owner SID.";
            return false;
        }

        ACL_SIZE_INFORMATION aclInfo{};
        if (!GetAclInformation(dacl, &aclInfo, sizeof(aclInfo), AclSizeInformation))
        {
            LocalFree(sd);
            error = L"Unable to inspect bootstrap token DACL entries.";
            return false;
        }

        for (DWORD i = 0; i < aclInfo.AceCount; ++i)
        {
            LPVOID acePtr = nullptr;
            if (!GetAce(dacl, i, &acePtr) || acePtr == nullptr)
            {
                LocalFree(sd);
                error = L"Unable to read bootstrap token ACE.";
                return false;
            }

            auto* header = static_cast<PACE_HEADER>(acePtr);
            if (header->AceType == ACCESS_DENIED_ACE_TYPE
                || header->AceType == SYSTEM_AUDIT_ACE_TYPE
                || header->AceType == SYSTEM_ALARM_ACE_TYPE)
            {
                continue;
            }
            if (header->AceType != ACCESS_ALLOWED_ACE_TYPE)
            {
                LocalFree(sd);
                error = L"Unsupported ACE type on bootstrap token file.";
                return false;
            }

            auto* allowAce = static_cast<PACCESS_ALLOWED_ACE>(acePtr);
            std::wstring aceSidStr;
            if (!SidToString(reinterpret_cast<PSID>(&allowAce->SidStart), aceSidStr))
            {
                LocalFree(sd);
                error = L"Unresolvable principal SID on bootstrap token file.";
                return false;
            }

            bool principalAllowed = EqualsIgnoreCase(aceSidStr, expectedCallerSid)
                || EqualsIgnoreCase(aceSidStr, kAdministratorsSid)
                || EqualsIgnoreCase(aceSidStr, kLocalSystemSid);
            if (!principalAllowed)
            {
                LocalFree(sd);
                error = L"Bootstrap token file grants access to unauthorized principal: " + aceSidStr;
                return false;
            }
        }

        LocalFree(sd);

        uint64_t fileIndex = (static_cast<uint64_t>(info.nFileIndexHigh) << 32) | info.nFileIndexLow;
        wchar_t idBuf[32]{};
        swprintf_s(idBuf, std::size(idBuf), L"%08x:%016llx", info.dwVolumeSerialNumber, static_cast<unsigned long long>(fileIndex));
        if (!EqualsIgnoreCase(expectedIdentity, idBuf))
        {
            error = L"Bootstrap token filesystem identity changed since creation.";
            return false;
        }
        return true;
    }

    bool VerifyCallerProcessIdentity(
        DWORD callerPid,
        const std::wstring& expectedCallerSid,
        const std::wstring& expectedDesktopExePath,
        bool requireTrustedDesktopAcl,
        uint64_t& outCreationTime100ns,
        std::wstring& callerLocalAppData,
        std::wstring& error)
    {
        outCreationTime100ns = 0;
        if (callerPid == 0)
        {
            error = L"Invalid caller PID.";
            return false;
        }

        HANDLE hCaller = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, callerPid);
        if (hCaller == nullptr)
        {
            error = L"Unable to open launching caller process.";
            return false;
        }

        DWORD exitCode = 0;
        if (!GetExitCodeProcess(hCaller, &exitCode) || exitCode != STILL_ACTIVE)
        {
            CloseHandle(hCaller);
            error = L"Launching caller process is no longer active.";
            return false;
        }

        FILETIME creation{}, exitT{}, kernelT{}, userT{};
        if (!GetProcessTimes(hCaller, &creation, &exitT, &kernelT, &userT))
        {
            CloseHandle(hCaller);
            error = L"Unable to query caller process creation time.";
            return false;
        }

        uint64_t ctime = (static_cast<uint64_t>(creation.dwHighDateTime) << 32) | creation.dwLowDateTime;
        if (ctime == 0)
        {
            CloseHandle(hCaller);
            error = L"Caller process creation time was zero.";
            return false;
        }

        wchar_t imageBuf[1024]{};
        DWORD imageLen = static_cast<DWORD>(std::size(imageBuf));
        if (!QueryFullProcessImageNameW(hCaller, 0, imageBuf, &imageLen) || imageLen == 0)
        {
            CloseHandle(hCaller);
            error = L"Unable to query caller executable image path.";
            return false;
        }

        std::wstring actualImage(imageBuf, imageLen);
        if (!VerifyCanonicalPathMatches(actualImage, expectedDesktopExePath, false, error))
        {
            CloseHandle(hCaller);
            error = L"Caller process image does not match installed Vergil.Desktop.exe.";
            return false;
        }

        if (requireTrustedDesktopAcl
            && !VerifySecurityDescriptor(expectedDesktopExePath, SecurityDescriptorScope::ApplicationOwned, error))
        {
            CloseHandle(hCaller);
            return false;
        }

        HANDLE hToken = nullptr;
        if (!OpenProcessToken(hCaller, TOKEN_QUERY | TOKEN_IMPERSONATE | TOKEN_DUPLICATE, &hToken) || hToken == nullptr)
        {
            CloseHandle(hCaller);
            error = L"Unable to open caller process token.";
            return false;
        }

        // Verify caller process user SID matches --caller-sid.
        DWORD needed = 0;
        GetTokenInformation(hToken, TokenUser, nullptr, 0, &needed);
        if (needed == 0 || needed > 4096)
        {
            CloseHandle(hToken);
            CloseHandle(hCaller);
            error = L"Unable to query caller token user size.";
            return false;
        }

        std::vector<BYTE> userBuf(needed);
        if (!GetTokenInformation(hToken, TokenUser, userBuf.data(), needed, &needed))
        {
            CloseHandle(hToken);
            CloseHandle(hCaller);
            error = L"Unable to query caller token user SID.";
            return false;
        }

        auto* tokenUser = reinterpret_cast<PTOKEN_USER>(userBuf.data());
        std::wstring actualUserSid;
        if (!SidToString(tokenUser->User.Sid, actualUserSid) || !EqualsIgnoreCase(actualUserSid, expectedCallerSid))
        {
            CloseHandle(hToken);
            CloseHandle(hCaller);
            error = L"Caller process user SID does not match --caller-sid.";
            return false;
        }

        // Defense-in-depth with V-02: launching desktop process must be non-elevated.
        TOKEN_ELEVATION elevation{};
        DWORD elevLen = sizeof(elevation);
        if (!GetTokenInformation(hToken, TokenElevation, &elevation, sizeof(elevation), &elevLen)
            || elevation.TokenIsElevated != 0)
        {
            CloseHandle(hToken);
            CloseHandle(hCaller);
            error = L"Caller desktop process must be non-elevated.";
            return false;
        }

        bool resolved = GetKnownFolderString(FOLDERID_LocalAppData, callerLocalAppData, hToken);
        CloseHandle(hToken);
        CloseHandle(hCaller);
        if (!resolved)
        {
            error = L"Unable to resolve the authenticated caller's Local AppData directory.";
            return false;
        }
        outCreationTime100ns = ctime;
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

    ContainedLaunchResult LaunchContainedWorker(
        const std::wstring& workerExe,
        const std::wstring& commandLine,
        const std::wstring& workingDirectory,
        std::vector<wchar_t>& cleanEnvironment,
        const WorkerContainmentOps& ops)
    {
        ContainedLaunchResult res{};

        // 1. Fail closed if Job Object creation fails.
        HANDLE job = ops.createJobObject ? ops.createJobObject() : nullptr;
        if (job == nullptr || job == INVALID_HANDLE_VALUE)
        {
            res.succeeded = false;
            res.exitCode = 110;
            res.win32Error = GetLastError();
            res.error = L"Fail-closed: CreateJobObjectW failed.";
            return res;
        }

        // 2. Fail closed if Job Object configuration fails.
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limitInfo{};
        limitInfo.BasicLimitInformation.LimitFlags =
            JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_BREAKAWAY_OK;

        if (!ops.configureJobObject || !ops.configureJobObject(job, &limitInfo))
        {
            res.win32Error = GetLastError();
            ops.closeHandle(job);
            res.succeeded = false;
            res.exitCode = 111;
            res.error = L"Fail-closed: SetInformationJobObject failed.";
            return res;
        }

        // 3. Create worker strictly suspended so it CANNOT execute before job assignment succeeds.
        std::vector<wchar_t> mutableCmdLine(commandLine.begin(), commandLine.end());
        mutableCmdLine.push_back(L'\0');

        STARTUPINFOW si{};
        si.cb = sizeof(si);
        si.dwFlags = STARTF_USESHOWWINDOW;
        si.wShowWindow = SW_HIDE;

        PROCESS_INFORMATION pi{};
        if (!ops.createSuspendedProcess
            || !ops.createSuspendedProcess(
                workerExe.c_str(),
                mutableCmdLine.data(),
                cleanEnvironment.empty() ? nullptr : cleanEnvironment.data(),
                workingDirectory.c_str(),
                &si,
                &pi))
        {
            res.win32Error = GetLastError();
            ops.closeHandle(job);
            res.succeeded = false;
            res.exitCode = 109;
            res.error = L"Fail-closed: CreateProcessW(CREATE_SUSPENDED) failed.";
            return res;
        }

        auto abortStartup = [&](int failureCode, int unconfirmedCode, const wchar_t* failure) {
            res.win32Error = GetLastError();
            BOOL requested = ops.terminateProcess(pi.hProcess, failureCode);
            DWORD terminateError = requested ? ERROR_SUCCESS : GetLastError();
            // The request may fail if the process has already exited. Always check the handle.
            DWORD wait = ops.waitForSingleObject(pi.hProcess, 5000);
            DWORD waitError = wait == WAIT_FAILED ? GetLastError() : ERROR_SUCCESS;
            ops.closeHandle(pi.hThread);
            ops.closeHandle(pi.hProcess);
            ops.closeHandle(job);
            res.exitCode = wait == WAIT_OBJECT_0 ? failureCode : unconfirmedCode;
            res.error = failure;
            if (!requested)
                res.error += L" TerminateProcess failed with error " + std::to_wstring(terminateError) + L".";
            if (wait == WAIT_OBJECT_0)
                res.error += L" Worker exit confirmed.";
            else
                res.error += L" Worker termination unconfirmed (wait result " + std::to_wstring(wait)
                    + L", error " + std::to_wstring(waitError) + L").";
            return res;
        };

        if (!ops.assignProcessToJob || !ops.assignProcessToJob(job, pi.hProcess))
            return abortStartup(112, 117, L"Job assignment failed. Worker never resumed.");

        DWORD prevSuspendCount = ops.resumeMainThread ? ops.resumeMainThread(pi.hThread) : static_cast<DWORD>(-1);
        if (prevSuspendCount == static_cast<DWORD>(-1))
            return abortStartup(113, 118, L"Worker thread resumption failed.");

        ops.closeHandle(pi.hThread);

        // 6. Validate process wait and exit code retrieval.
        DWORD waitResult = ops.waitForSingleObject(pi.hProcess, INFINITE);
        if (waitResult != WAIT_OBJECT_0)
        {
            res.win32Error = GetLastError();
            ops.closeHandle(pi.hProcess);
            ops.closeHandle(job);
            res.succeeded = false;
            res.exitCode = 114;
            res.error = L"WaitForSingleObject on worker process did not return WAIT_OBJECT_0.";
            return res;
        }

        DWORD childExitCode = 0;
        if (!ops.getExitCodeProcess(pi.hProcess, &childExitCode))
        {
            res.win32Error = GetLastError();
            ops.closeHandle(pi.hProcess);
            ops.closeHandle(job);
            res.succeeded = false;
            res.exitCode = 115;
            res.error = L"GetExitCodeProcess failed for worker process.";
            return res;
        }

        ops.closeHandle(pi.hProcess);
        ops.closeHandle(job);

        res.succeeded = true;
        res.exitCode = static_cast<int>(childExitCode);
        return res;
    }
}
