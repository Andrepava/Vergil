using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using Vergil.Core.Privilege;
using Vergil.Core.Settings;
using WinForms = System.Windows.Forms;

namespace Vergil.Desktop.Services;

/// <summary>
/// Native Windows system tray integration using VERGIL's dark-graphite and accent-blue emblem.
/// Provides Open, read-only monitoring mode indicator, Show notifications, and graceful Exit actions.
/// </summary>
public sealed class SystemTrayController : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly WinForms.ToolStripMenuItem _openItem;
    private readonly WinForms.ToolStripMenuItem _modeItem;
    private readonly WinForms.ToolStripMenuItem _notificationsItem;
    private readonly WinForms.ToolStripMenuItem _exitItem;
    private readonly Icon _trayIcon;
    private readonly IntPtr _iconHandle;

    private string _language;
    private MonitoringMode _mode = MonitoringMode.Standard;
    private int _unreadCount;
    private bool _disposed;

    public SystemTrayController(string initialLanguage = SupportedLanguages.English)
    {
        _language = SupportedLanguages.Normalize(initialLanguage);
        (_trayIcon, _iconHandle) = CreateVergilTrayIcon();

        _menu = new WinForms.ContextMenuStrip();
        _openItem = new WinForms.ToolStripMenuItem();
        _openItem.Font = new Font(_openItem.Font, FontStyle.Bold);
        _openItem.Click += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);

        _modeItem = new WinForms.ToolStripMenuItem
        {
            Enabled = false
        };

        _notificationsItem = new WinForms.ToolStripMenuItem();
        _notificationsItem.Click += (_, _) => ShowNotificationsRequested?.Invoke(this, EventArgs.Empty);

        _exitItem = new WinForms.ToolStripMenuItem();
        _exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        _menu.Items.Add(_openItem);
        _menu.Items.Add(_modeItem);
        _menu.Items.Add(_notificationsItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(_exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _trayIcon,
            ContextMenuStrip = _menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);

        RefreshLabels();
    }

    public event EventHandler? OpenRequested;
    public event EventHandler? ShowNotificationsRequested;
    public event EventHandler? ExitRequested;

    public bool IsVisible => !_disposed && _notifyIcon.Visible;

    public void UpdateLanguage(string language)
    {
        if (_disposed) return;
        _language = SupportedLanguages.Normalize(language);
        RefreshLabels();
    }

    public void UpdateMonitoringMode(MonitoringMode mode)
    {
        if (_disposed) return;
        _mode = mode;
        RefreshLabels();
    }

    public void UpdateUnreadNotifications(int unreadCount)
    {
        if (_disposed) return;
        _unreadCount = Math.Max(0, unreadCount);
        RefreshLabels();
    }

    private void RefreshLabels()
    {
        bool it = string.Equals(_language, SupportedLanguages.Italian, StringComparison.OrdinalIgnoreCase);

        _openItem.Text = it ? "Apri VERGIL" : "Open VERGIL";

        string modeLabel = _mode == MonitoringMode.Advanced
            ? (it ? "Modalità: Monitoraggio Avanzato" : "Mode: Advanced Monitoring")
            : (it ? "Modalità: Monitoraggio Standard" : "Mode: Standard Monitoring");
        _modeItem.Text = modeLabel;

        _notificationsItem.Text = _unreadCount > 0
            ? (it ? $"Mostra notifiche ({_unreadCount})" : $"Show notifications ({_unreadCount})")
            : (it ? "Mostra notifiche" : "Show notifications");

        _exitItem.Text = it ? "Esci da VERGIL" : "Exit VERGIL";

        string tooltip = _unreadCount > 0
            ? $"VERGIL — {(_mode == MonitoringMode.Advanced ? (it ? "Avanzato" : "Advanced") : "Standard")} ({_unreadCount})"
            : $"VERGIL — {(_mode == MonitoringMode.Advanced ? (it ? "Avanzato" : "Advanced") : "Standard")}";

        // NotifyIcon.Text is capped at 63 characters in WinForms.
        _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
    }

    /// <summary>
    /// Loads the bundled VERGIL application icon (Assets\vergil.ico) so the executable, taskbar,
    /// native window, and system tray share one identical visual emblem, falling back to an
    /// identical programmatic render if the asset is absent during unit testing.
    /// </summary>
    private static (Icon Icon, IntPtr Handle) CreateVergilTrayIcon()
    {
        try
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "vergil.ico");
            if (File.Exists(icoPath))
            {
                using var loaded = new Icon(icoPath, new Size(32, 32));
                return ((Icon)loaded.Clone(), IntPtr.Zero);
            }
        }
        catch
        {
            // Fall back to identical programmatic icon render.
        }

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(Color.FromArgb(255, 13, 17, 23));
            using var borderPen = new Pen(Color.FromArgb(255, 48, 54, 61), 1.5f);
            using var path = CreateRoundedRect(new RectangleF(1.5f, 1.5f, 29f, 29f), 6.5f);
            g.FillPath(bgBrush, path);
            g.DrawPath(borderPen, path);

            // Exact VergilLogo double-V chevron (#58A6FF)
            using var vPen = new Pen(Color.FromArgb(255, 88, 166, 255), 2.5f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            g.DrawLines(vPen,
            [
                new PointF(8.6f, 8.6f),
                new PointF(16.0f, 23.4f),
                new PointF(23.4f, 8.6f)
            ]);
            g.DrawLines(vPen,
            [
                new PointF(12.8f, 15.5f),
                new PointF(16.0f, 20.1f),
                new PointF(19.2f, 15.5f)
            ]);
        }

        IntPtr hIcon = bmp.GetHicon();
        Icon icon = (Icon)Icon.FromHandle(hIcon).Clone();
        _ = DestroyIcon(hIcon);
        return (icon, IntPtr.Zero);
    }

    private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
        catch { }

        try { _menu.Dispose(); } catch { }
        try { _trayIcon.Dispose(); } catch { }
        if (_iconHandle != IntPtr.Zero)
        {
            _ = DestroyIcon(_iconHandle);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
