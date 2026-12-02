using System.Runtime.InteropServices;
using System.Security.Principal;
using Vergil.Core.Privilege;

namespace Vergil.Infrastructure.Privilege;

public interface ISecurityDescriptorReader
{
    SecurityDescriptorSnapshot ReadNamedFileSecurityDescriptor(string path);
    SecurityDescriptorSnapshot ReadHandleSecurityDescriptor(IntPtr handle);
}

/// <summary>
/// Reads raw Win32 OWNER + DACL security descriptors via Advapi32 GetNamedSecurityInfoW / GetSecurityInfo,
/// preserving exact ACE types, INHERIT_ONLY_ACE flags, access masks, and NULL DACL detection.
/// Fails closed on any Win32 or parsing error.
/// </summary>
public sealed class WindowsSecurityDescriptorReader : ISecurityDescriptorReader
{
    private const uint SeFileObject = 1;
    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint DaclSecurityInformation = 0x00000004;

    private const byte AccessAllowedAceType = 0x00;
    private const byte AccessDeniedAceType = 0x01;
    private const byte SystemAuditAceType = 0x02;
    private const byte SystemAlarmAceType = 0x03;
    private const byte AccessAllowedCompoundAceType = 0x04;
    private const byte AccessAllowedObjectAceType = 0x05;
    private const byte AccessAllowedCallbackAceType = 0x09;
    private const byte AccessAllowedCallbackObjectAceType = 0x0B;

    private const byte InheritOnlyAceFlag = 0x08;
    private const int AclSizeInformationClass = 2;
    private const uint SddlRevision1 = 1;

    /// <summary>
    /// Parses a raw Windows SDDL string through ConvertStringSecurityDescriptorToSecurityDescriptorW
    /// and feeds the resulting binary OWNER + DACL pointers into the exact same raw ACE parser used
    /// for live filesystem objects. Used by cross-layer ACL policy equivalence tests (R-011A-04).
    /// </summary>
    public SecurityDescriptorSnapshot ReadSddlSecurityDescriptor(string sddl)
    {
        if (string.IsNullOrWhiteSpace(sddl))
        {
            return new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), "SDDL is empty.");
        }

        IntPtr sd = IntPtr.Zero;
        try
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SddlRevision1, out sd, out _) || sd == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                return new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), $"ConvertStringSecurityDescriptorToSecurityDescriptorW failed (Win32 error {err}).");
            }

            if (!GetSecurityDescriptorOwner(sd, out IntPtr ownerSidPtr, out _))
            {
                int err = Marshal.GetLastWin32Error();
                return new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), $"GetSecurityDescriptorOwner failed (Win32 error {err}).");
            }

            if (!GetSecurityDescriptorDacl(sd, out bool daclPresent, out IntPtr daclPtr, out _))
            {
                int err = Marshal.GetLastWin32Error();
                return new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), $"GetSecurityDescriptorDacl failed (Win32 error {err}).");
            }

            return ParseDescriptor(ownerSidPtr, daclPresent ? daclPtr : IntPtr.Zero);
        }
        catch (Exception ex)
        {
            return new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), ex.Message);
        }
        finally
        {
            if (sd != IntPtr.Zero)
            {
                LocalFree(sd);
            }
        }
    }

    public SecurityDescriptorSnapshot ReadNamedFileSecurityDescriptor(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), "Path is empty.");
        }

        IntPtr sd = IntPtr.Zero;
        try
        {
            uint status = GetNamedSecurityInfoW(
                path,
                SeFileObject,
                OwnerSecurityInformation | DaclSecurityInformation,
                out IntPtr ownerSidPtr,
                out _,
                out IntPtr daclPtr,
                out _,
                out sd);

            if (status != 0 || sd == IntPtr.Zero)
            {
                return new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), $"GetNamedSecurityInfoW failed (Win32 error {status}).");
            }

            return ParseDescriptor(ownerSidPtr, daclPtr);
        }
        catch (Exception ex)
        {
            return new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), ex.Message);
        }
        finally
        {
            if (sd != IntPtr.Zero)
            {
                LocalFree(sd);
            }
        }
    }

    public SecurityDescriptorSnapshot ReadHandleSecurityDescriptor(IntPtr handle)
    {
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            return new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), "Invalid handle.");
        }

        IntPtr sd = IntPtr.Zero;
        try
        {
            uint status = GetSecurityInfo(
                handle,
                SeFileObject,
                OwnerSecurityInformation | DaclSecurityInformation,
                out IntPtr ownerSidPtr,
                out _,
                out IntPtr daclPtr,
                out _,
                out sd);

            if (status != 0 || sd == IntPtr.Zero)
            {
                return new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), $"GetSecurityInfo failed (Win32 error {status}).");
            }

            return ParseDescriptor(ownerSidPtr, daclPtr);
        }
        catch (Exception ex)
        {
            return new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), ex.Message);
        }
        finally
        {
            if (sd != IntPtr.Zero)
            {
                LocalFree(sd);
            }
        }
    }

    private static SecurityDescriptorSnapshot ParseDescriptor(IntPtr ownerSidPtr, IntPtr daclPtr)
    {
        string? ownerSid = TrySidPointerToString(ownerSidPtr);
        if (string.IsNullOrWhiteSpace(ownerSid))
        {
            return new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), "Owner SID could not be resolved.");
        }

        if (daclPtr == IntPtr.Zero)
        {
            // NULL DACL grants Everyone full access -> fail closed.
            return new SecurityDescriptorSnapshot(true, ownerSid, HasDacl: false, Array.Empty<SecurityDescriptorAce>(), "NULL DACL detected.");
        }

        var aclInfo = new AclSizeInformation();
        if (!GetAclInformation(daclPtr, ref aclInfo, (uint)Marshal.SizeOf<AclSizeInformation>(), AclSizeInformationClass))
        {
            int err = Marshal.GetLastWin32Error();
            return new SecurityDescriptorSnapshot(false, ownerSid, false, Array.Empty<SecurityDescriptorAce>(), $"GetAclInformation failed (Win32 error {err}).");
        }

        var aces = new List<SecurityDescriptorAce>(checked((int)aclInfo.AceCount));
        for (uint i = 0; i < aclInfo.AceCount; i++)
        {
            if (!GetAce(daclPtr, i, out IntPtr acePtr) || acePtr == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                return new SecurityDescriptorSnapshot(false, ownerSid, false, Array.Empty<SecurityDescriptorAce>(), $"GetAce({i}) failed (Win32 error {err}).");
            }

            AceHeader header = Marshal.PtrToStructure<AceHeader>(acePtr);
            bool isInheritOnly = (header.AceFlags & InheritOnlyAceFlag) != 0;

            if (header.AceType == AccessAllowedAceType)
            {
                // ACCESS_ALLOWED_ACE: ACE_HEADER (4 bytes) + ACCESS_MASK (4 bytes) + SID (variable)
                uint mask = unchecked((uint)Marshal.ReadInt32(acePtr, 4));
                IntPtr sidPtr = IntPtr.Add(acePtr, 8);
                string? sid = TrySidPointerToString(sidPtr);
                aces.Add(new SecurityDescriptorAce(sid, mask, IsAllowAce: true, IsInheritOnly: isInheritOnly));
            }
            else if (header.AceType is AccessAllowedCompoundAceType
                     or AccessAllowedObjectAceType
                     or AccessAllowedCallbackAceType
                     or AccessAllowedCallbackObjectAceType)
            {
                aces.Add(new SecurityDescriptorAce(null, 0, IsAllowAce: true, IsInheritOnly: isInheritOnly, IsUnsupportedAllowAceType: true));
            }
            else if (header.AceType is AccessDeniedAceType or SystemAuditAceType or SystemAlarmAceType)
            {
                aces.Add(new SecurityDescriptorAce(null, 0, IsAllowAce: false, IsInheritOnly: isInheritOnly));
            }
            else
            {
                // Any unknown future/custom ACE type fails closed as unsupported.
                aces.Add(new SecurityDescriptorAce(null, 0, IsAllowAce: true, IsInheritOnly: isInheritOnly, IsUnsupportedAllowAceType: true));
            }
        }

        return new SecurityDescriptorSnapshot(true, ownerSid, HasDacl: true, aces);
    }

    private static string? TrySidPointerToString(IntPtr sidPtr)
    {
        if (sidPtr == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return new SecurityIdentifier(sidPtr).Value;
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AclSizeInformation
    {
        public uint AceCount;
        public uint AclBytesInUse;
        public uint AclBytesFree;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AceHeader
    {
        public byte AceType;
        public byte AceFlags;
        public ushort AceSize;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetNamedSecurityInfoW(
        string pObjectName,
        uint objectType,
        uint securityInfo,
        out IntPtr ppsidOwner,
        out IntPtr ppsidGroup,
        out IntPtr ppDacl,
        out IntPtr ppSacl,
        out IntPtr ppSecurityDescriptor);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetSecurityInfo(
        IntPtr handle,
        uint objectType,
        uint securityInfo,
        out IntPtr ppsidOwner,
        out IntPtr ppsidGroup,
        out IntPtr ppDacl,
        out IntPtr ppSacl,
        out IntPtr ppSecurityDescriptor);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAclInformation(
        IntPtr pAcl,
        ref AclSizeInformation pAclInformation,
        uint nAclInformationLength,
        int dwAclInformationClass);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAce(IntPtr pAcl, uint dwAceIndex, out IntPtr pAce);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorOwner(
        IntPtr pSecurityDescriptor,
        out IntPtr pOwner,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbOwnerDefaulted);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorDacl(
        IntPtr pSecurityDescriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbDaclPresent,
        out IntPtr pDacl,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbDaclDefaulted);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
