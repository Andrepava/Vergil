using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Vergil.Core.Diagnostics;
using Vergil.Core.Messaging;

namespace Vergil.Desktop.Services;

/// <summary>
/// Opens strictly allowlisted native Windows diagnostic/management interfaces using documented
/// Win32 Shell APIs or fixed System32 executables without executing repairs or arbitrary commands.
/// </summary>
public sealed class WindowsNativeToolLauncher : INativeWindowsToolLauncher
{
    private const uint ShopFilePath = 0x00000002u;

    private readonly Func<string, bool>? _openPropertiesOverride;
    private readonly Func<string, IReadOnlyList<string>, bool>? _launchProcessOverride;
    private readonly Func<string, bool>? _localVolumeExistsCheck;

    public WindowsNativeToolLauncher(
        Func<string, bool>? openPropertiesOverride = null,
        Func<string, IReadOnlyList<string>, bool>? launchProcessOverride = null,
        Func<string, bool>? localVolumeExistsCheck = null)
    {
        _openPropertiesOverride = openPropertiesOverride;
        _launchProcessOverride = launchProcessOverride;
        _localVolumeExistsCheck = localVolumeExistsCheck;
    }

    public NativeWindowsToolOpenResult OpenTool(string toolTarget, string? volumeLetter = null)
    {
        if (string.IsNullOrWhiteSpace(toolTarget) || !HostBridgeActions.AllowedNativeWindowsTools.Contains(toolTarget))
        {
            return new NativeWindowsToolOpenResult(
                Opened: false,
                ToolTarget: toolTarget ?? string.Empty,
                VolumeLetter: null,
                UsedFallback: false,
                Message: "Native Windows tool request rejected: target is not in the VERGIL allowlist.");
        }

        return toolTarget switch
        {
            NativeWindowsToolTargets.VolumeProperties => OpenVolumeProperties(volumeLetter),
            NativeWindowsToolTargets.EventViewer => LaunchFixedTool(
                NativeWindowsToolTargets.EventViewer,
                Path.Combine(Environment.SystemDirectory, "mmc.exe"),
                [Path.Combine(Environment.SystemDirectory, "eventvwr.msc")],
                "Opened Windows Event Viewer.",
                "Inspect Windows Logs -> System and Application for recent Critical or Error entries."),
            NativeWindowsToolTargets.TaskManagerStartup => LaunchFixedTool(
                NativeWindowsToolTargets.TaskManagerStartup,
                Path.Combine(Environment.SystemDirectory, "Taskmgr.exe"),
                ["/0", "/startup"],
                "Opened Windows Task Manager (Startup apps).",
                "Review startup entries directly in Windows Task Manager without automatic modifications."),
            NativeWindowsToolTargets.WindowsUpdate => LaunchFixedTool(
                NativeWindowsToolTargets.WindowsUpdate,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                ["ms-settings:windowsupdate"],
                "Opened Windows Update Settings.",
                "Review pending Windows updates or restart prompts directly in Windows Settings."),
            NativeWindowsToolTargets.RecycleBin => LaunchFixedTool(
                NativeWindowsToolTargets.RecycleBin,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                ["shell:RecycleBinFolder"],
                "Opened the native Windows Recycle Bin interface. VERGIL did not delete or empty any items.",
                "Review the live Recycle Bin contents directly in Windows File Explorer and empty them manually if desired."),
            NativeWindowsToolTargets.WindowsSecurity => LaunchFixedTool(
                NativeWindowsToolTargets.WindowsSecurity,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                ["windowsdefender:"],
                "Opened the native Windows Security interface.",
                "Review antivirus status, run manual scans, or update protection definitions directly in Windows Security."),
            NativeWindowsToolTargets.StorageSettings => LaunchFixedTool(
                NativeWindowsToolTargets.StorageSettings,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                ["ms-settings:storagesense"],
                "Opened Windows Storage Settings. VERGIL did not delete any temporary files.",
                "Use Windows Storage -> Temporary files directly in Windows Settings to review and remove temporary files safely."),
            NativeWindowsToolTargets.MicrosoftStoreUpdates => LaunchFixedTool(
                NativeWindowsToolTargets.MicrosoftStoreUpdates,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                ["ms-windows-store://downloadsandupdates"],
                "Opened Microsoft Store Downloads and Updates. VERGIL did not start any package updates.",
                "Update applications manually in Microsoft Store or run the exact winget upgrade command shown in VERGIL from your own terminal."),
            _ => new NativeWindowsToolOpenResult(
                Opened: false,
                ToolTarget: toolTarget,
                VolumeLetter: null,
                UsedFallback: false,
                Message: "Native Windows tool request rejected.")
        };
    }

    private NativeWindowsToolOpenResult OpenVolumeProperties(string? rawVolumeLetter)
    {
        if (!DiagnosticCatalog.TryNormalizeVolumeLetter(rawVolumeLetter, out string normalizedDrive))
        {
            return new NativeWindowsToolOpenResult(
                Opened: false,
                ToolTarget: NativeWindowsToolTargets.VolumeProperties,
                VolumeLetter: null,
                UsedFallback: false,
                Message: "Volume navigation rejected: provide a single valid local drive letter (for example 'C:').");
        }

        string rootPath = normalizedDrive + @"\";
        bool isValidLocalVolume = _localVolumeExistsCheck is not null
            ? _localVolumeExistsCheck(rootPath)
            : IsExistingLocalVolume(rootPath);

        if (!isValidLocalVolume)
        {
            return new NativeWindowsToolOpenResult(
                Opened: false,
                ToolTarget: NativeWindowsToolTargets.VolumeProperties,
                VolumeLetter: normalizedDrive,
                UsedFallback: false,
                Message: $"Volume '{normalizedDrive}' is not an available local fixed or removable disk.");
        }

        const string instructions =
            "In the Windows Properties dialog, open the Tools tab and choose Error checking -> Check. Back up important files first; VERGIL never runs automatic disk repairs.";

        bool openedProperties = _openPropertiesOverride is not null
            ? _openPropertiesOverride(rootPath)
            : TryOpenVolumePropertiesViaShell(rootPath);

        if (openedProperties)
        {
            return new NativeWindowsToolOpenResult(
                Opened: true,
                ToolTarget: NativeWindowsToolTargets.VolumeProperties,
                VolumeLetter: normalizedDrive,
                UsedFallback: false,
                Message: $"Opened Windows Volume Properties for {normalizedDrive}.",
                FollowUpInstructions: instructions);
        }

        string explorerExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        bool openedExplorer = _launchProcessOverride is not null
            ? _launchProcessOverride(explorerExe, [rootPath])
            : TryStartFixedProcess(explorerExe, [rootPath]);

        if (openedExplorer)
        {
            return new NativeWindowsToolOpenResult(
                Opened: true,
                ToolTarget: NativeWindowsToolTargets.VolumeProperties,
                VolumeLetter: normalizedDrive,
                UsedFallback: true,
                Message: $"Opened File Explorer for {normalizedDrive} (direct Properties sheet was unavailable).",
                FollowUpInstructions: $"Right-click local drive {normalizedDrive} in File Explorer -> Properties -> Tools -> Error checking. Back up important files before running any disk repair.");
        }

        return new NativeWindowsToolOpenResult(
            Opened: false,
            ToolTarget: NativeWindowsToolTargets.VolumeProperties,
            VolumeLetter: normalizedDrive,
            UsedFallback: true,
            Message: $"Unable to open Windows Properties or File Explorer for {normalizedDrive}.",
            FollowUpInstructions: $"Open File Explorer manually, right-click {normalizedDrive} -> Properties -> Tools -> Error checking.");
    }

    private NativeWindowsToolOpenResult LaunchFixedTool(
        string target,
        string executablePath,
        IReadOnlyList<string> fixedArguments,
        string successMessage,
        string followUpInstructions)
    {
        bool started = _launchProcessOverride is not null
            ? _launchProcessOverride(executablePath, fixedArguments)
            : TryStartFixedProcess(executablePath, fixedArguments);

        return new NativeWindowsToolOpenResult(
            Opened: started,
            ToolTarget: target,
            VolumeLetter: null,
            UsedFallback: false,
            Message: started ? successMessage : $"Unable to open native Windows tool ({Path.GetFileName(executablePath)}).",
            FollowUpInstructions: followUpInstructions);
    }

    private static bool IsExistingLocalVolume(string rootPath)
    {
        try
        {
            var info = new DriveInfo(rootPath);
            return info.IsReady && info.DriveType is DriveType.Fixed or DriveType.Removable;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryOpenVolumePropertiesViaShell(string rootPath)
    {
        try
        {
            bool succeeded = false;
            using var done = new ManualResetEventSlim(false);
            var staThread = new Thread(() =>
            {
                try
                {
                    // SHObjectProperties opens the native shell Properties sheet; passes "Tools" as requested page
                    // and gracefully opens the default Properties sheet on localized Windows if the tab title differs.
                    succeeded = SHObjectProperties(IntPtr.Zero, ShopFilePath, rootPath, "Tools");
                }
                catch
                {
                    succeeded = false;
                }
                finally
                {
                    done.Set();
                }
            })
            {
                IsBackground = true,
                Name = "VergilShellProperties"
            };
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            done.Wait(TimeSpan.FromMilliseconds(1500));
            return succeeded;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryStartFixedProcess(string executablePath, IReadOnlyList<string> args)
    {
        try
        {
            if (!File.Exists(executablePath))
            {
                return false;
            }

            var psi = new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false
            };
            foreach (string arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = Process.Start(psi);
            return proc is not null;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHObjectProperties(
        IntPtr hwnd,
        uint shopObjectType,
        string pszObjectName,
        string? pszPropertyPage);
}
