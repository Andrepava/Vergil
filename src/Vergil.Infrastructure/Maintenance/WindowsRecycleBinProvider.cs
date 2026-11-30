using System.Runtime.InteropServices;
using Vergil.Core.Maintenance;

namespace Vergil.Infrastructure.Maintenance;

public interface IRecycleBinProvider
{
    RecycleBinPreview QueryPreview();
    (bool Ok, bool WasAlreadyEmpty, int HResult, string Message) EmptyRecycleBin();
}

/// <summary>
/// Documented Windows Shell API provider for previewing and emptying the current standard user's Recycle Bin.
/// Uses SHQueryRecycleBinW and SHEmptyRecycleBinW strictly under the current standard-user identity.
/// </summary>
public sealed class WindowsRecycleBinProvider : IRecycleBinProvider
{
    private const uint SherbNoConfirmation = 0x00000001;
    private const uint SherbNoProgressUi = 0x00000002;
    private const uint SherbNoSound = 0x00000004;
    private const int HResultUnexpectedEmpty = unchecked((int)0x8000FFFF);

    public RecycleBinPreview QueryPreview()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var info = new ShQueryRbInfo { cbSize = (uint)Marshal.SizeOf<ShQueryRbInfo>() };
        int hr = SHQueryRecycleBinW(null, ref info);
        if (hr != 0)
        {
            return new RecycleBinPreview(
                PreviewId: Guid.NewGuid().ToString("N")[..12],
                CreatedAtUtc: now,
                ItemCount: 0,
                EstimatedRecoverableBytes: 0,
                IsAvailable: false,
                UnavailableReason: $"Unable to query Windows Recycle Bin (HRESULT 0x{hr:X8}).");
        }

        return new RecycleBinPreview(
            PreviewId: Guid.NewGuid().ToString("N")[..12],
            CreatedAtUtc: now,
            ItemCount: Math.Max(0, info.i64NumItems),
            EstimatedRecoverableBytes: Math.Max(0, info.i64Size),
            IsAvailable: true);
    }

    public (bool Ok, bool WasAlreadyEmpty, int HResult, string Message) EmptyRecycleBin()
    {
        int hr = SHEmptyRecycleBinW(
            IntPtr.Zero,
            null,
            SherbNoConfirmation | SherbNoProgressUi | SherbNoSound);

        if (hr == 0)
        {
            return (true, false, 0, "Windows Recycle Bin emptied permanently.");
        }

        if (hr == HResultUnexpectedEmpty)
        {
            return (true, true, hr, "Windows Recycle Bin is already empty.");
        }

        return (false, false, hr, $"Failed to empty Windows Recycle Bin (HRESULT 0x{hr:X8}).");
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct ShQueryRbInfo
    {
        public uint cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHQueryRecycleBinW(string? pszRootPath, ref ShQueryRbInfo pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);
}
