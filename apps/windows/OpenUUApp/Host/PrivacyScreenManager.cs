using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WpfHAlign = System.Windows.HorizontalAlignment;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Shapes.Rectangle;
using WpfVAlign = System.Windows.VerticalAlignment;
using WpfPath = System.Windows.Shapes.Path;

namespace OpenUU.Host;

using OpenUU.Shared;

/// <summary>Options supplied by the controlling client for one privacy-screen activation.</summary>
public sealed record PrivacyScreenOptions(
    bool AllowLocalUnlock = true,
    bool LockOnLocalUnlock = true,
    string Title = "",
    string Subtitle = "",
    byte[]? ImageBytes = null
);

/// <summary>Snapshot of the host privacy-screen state, mirrored to the controlling client.</summary>
/// <remarks>Defined in <c>OpenUU.Shared.OpenUUModels</c> so client and host share one wire model.</remarks>

/// <summary>
/// UU-Remote style privacy screen (防窥屏 / 隐私屏保) for the Windows host.
///
/// While active, one borderless topmost window covers every physical monitor and paints a lock skin.
/// Each overlay is flagged <c>WDA_EXCLUDEFROMCAPTURE</c>, so the capture pipeline used by
/// <see cref="ScreenCaptureEngine"/> (DXGI desktop duplication and PrintWindow) keeps seeing the real
/// desktop, while a person standing in front of the machine only sees the lock skin. Local hardware
/// input is swallowed by low-level hooks that pass injected (remote) input straight through — the
/// <c>LLKHF_INJECTED</c> / <c>LLMHF_INJECTED</c> flags are set by <see cref="InputInjector"/>'s
/// <c>SendInput</c> calls, so remote control stays fully functional.
///
/// All members marshal onto the construction dispatcher thread; create the instance on the host UI
/// dispatcher (the same dispatcher that pumps <see cref="ServiceHostWorker"/>).
/// </summary>
public sealed class PrivacyScreenManager : IDisposable
{
    public const string UnlockHotkeyLabel = "Ctrl+Alt+Shift+P";

    /// <summary><c>WDA_EXCLUDEFROMCAPTURE</c> requires Windows 10 2004 (build 19041) or newer.</summary>
    public static bool IsPlatformSupported
    {
        get
        {
            try
            {
                return Environment.OSVersion.Platform == PlatformID.Win32NT
                       && Environment.OSVersion.Version.Build >= 19041;
            }
            catch
            {
                return false;
            }
        }
    }

    private readonly Dispatcher _dispatcher;
    private readonly List<Window> _overlays = new();
    private readonly List<OverlaySlot> _slots = new();
    private DispatcherTimer? _reassertTimer;

    private IntPtr _kbdHook;
    private IntPtr _mouseHook;
    private Native.LowLevelKeyboardProc? _kbdProc;
    private Native.LowLevelMouseProc? _mouseProc;

    private bool _active;
    private bool _captureTransparent;
    private bool _customImageApplied;
    private byte[]? _customImageBytes;
    private string _imageHash = "";
    private string _customTitle = "";
    private string _customSubtitle = "";
    private string _statusHint = "idle";
    private bool _localUnlockEnabled = true;
    private bool _lockOnLocalUnlock = true;
    private bool _ctrlHeld;
    private bool _altHeld;
    private bool _shiftHeld;
    private bool _disposed;

    private sealed class OverlaySlot
    {
        public IntPtr Hwnd { get; init; }
        public Native.RECT Rect { get; init; }
    }

    public PrivacyScreenManager()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
    }

    /// <summary>Host-user consent flag ("允许被控时启用隐私屏").</summary>
    public bool AllowedByHost { get; set; } = true;

    public bool IsActive => _active;

    public event Action<PrivacyScreenSnapshot>? StateChanged;

    public Action<string>? OnLog { get; set; }

    public PrivacyScreenSnapshot Snapshot => new(
        Supported: IsPlatformSupported,
        Active: _active,
        AllowedByHost: AllowedByHost,
        CaptureTransparent: _captureTransparent,
        MonitorCount: (uint)_slots.Count,
        StatusHint: _statusHint,
        LocalUnlockEnabled: _localUnlockEnabled,
        UnlockHotkey: UnlockHotkeyLabel,
        CustomImageApplied: _customImageApplied,
        ImageHash: _imageHash
    );

    /// <summary>
    /// Applies a privacy-screen request. <paramref name="mode"/>: 0 = OFF, 1 = ON, 2 = TOGGLE.
    /// </summary>
    public PrivacyScreenSnapshot Apply(int mode, PrivacyScreenOptions options)
        => RunOnDispatcher(() => ApplyCore(mode, options));

    public PrivacyScreenSnapshot Disable(string reason = "client_off")
        => RunOnDispatcher(() => DisableCore(reason));

    public void Dispose()
        => RunOnDispatcher(() =>
        {
            if (_disposed) return Snapshot;
            DisableCore("dispose");
            _disposed = true;
            return Snapshot;
        });

    private PrivacyScreenSnapshot RunOnDispatcher(Func<PrivacyScreenSnapshot> action)
    {
        if (_dispatcher.CheckAccess())
            return action();
        try
        {
            return _dispatcher.Invoke(action);
        }
        catch (Exception ex)
        {
            Log($"dispatcher invoke failed: {ex.Message}");
            return Snapshot;
        }
    }

    private void Log(string message)
    {
        try { OnLog?.Invoke($"privacy: {message}"); } catch { }
        try { OpenUULogger.Shared.Info("PRIVACY", message); } catch { }
    }

    private PrivacyScreenSnapshot ApplyCore(int mode, PrivacyScreenOptions options)
    {
        if (!IsPlatformSupported)
        {
            _statusHint = "unsupported";
            Log("platform does not support WDA_EXCLUDEFROMCAPTURE (need Windows 10 2004+)");
            return Snapshot;
        }

        bool want = mode == 2 ? !_active : mode == 1;
        if (want && !AllowedByHost)
        {
            _statusHint = "disabled_on_host";
            Log("request denied: privacy screen is disabled by host settings");
            return Snapshot;
        }

        if (want && options.ImageBytes is { Length: > 0 } && TryLoadBitmap(options.ImageBytes) == null)
        {
            // The client shipped artwork we cannot decode (corrupt file, exotic codec, truncated
            // transfer). Refuse the whole activation instead of silently showing the default skin —
            // otherwise the operator believes their cover is in place while it is not.
            _statusHint = "image_rejected";
            Log("request denied: overlay image could not be decoded");
            return Snapshot;
        }

        _localUnlockEnabled = options.AllowLocalUnlock;
        _lockOnLocalUnlock = options.LockOnLocalUnlock;

        if (!want)
        {
            _statusHint = "ok";
            Teardown();
            Log("deactivated");
            return Snapshot;
        }

        if (_active)
        {
            // Refresh content + monitors without dropping the shield (avoids a visible gap).
            TearDownOverlays();
            CreateOverlays(options);
            if (_slots.Count == 0)
            {
                _statusHint = "no_monitor";
                Teardown();
                return Snapshot;
            }
            InstallShield();
            _statusHint = _captureTransparent ? "ok" : "capture_leak";
            Log("refreshed overlays");
            return Snapshot;
        }

        CreateOverlays(options);
        if (_slots.Count == 0)
        {
            _statusHint = "no_monitor";
            Teardown();
            Log("no monitor available to mask");
            return Snapshot;
        }

        InstallShield();
        _active = true;
        _statusHint = _captureTransparent ? "ok" : "capture_leak";
        StartReassertTimer();
        Log($"activated on {_slots.Count} monitor(s), capture_transparent={_captureTransparent}");
        return Snapshot;
    }

    private PrivacyScreenSnapshot DisableCore(string reason)
    {
        bool was = _active || _slots.Count > 0;
        Teardown();
        _statusHint = reason switch
        {
            "unlocked_by_local" => "local_unlock",
            "client_disconnected" => "client_disconnected",
            "host_policy_off" => "host_policy_off",
            "dispose" => "idle",
            _ => "ok",
        };
        if (was) Log($"deactivated ({reason})");
        // Every teardown path has to reach the controller, otherwise the operator keeps seeing
        // "privacy screen on" after the host revoked it.
        try { StateChanged?.Invoke(Snapshot); } catch { }
        return Snapshot;
    }

    private void Teardown()
    {
        TearDownOverlays();
        UninstallShield();
        StopReassertTimer();
        _active = false;
        _captureTransparent = false;
        _customImageApplied = false;
        _customImageBytes = null;
        _imageHash = "";
        _ctrlHeld = _altHeld = _shiftHeld = false;
    }

    // ---------------------------------------------------------------- overlays

    private void CreateOverlays(PrivacyScreenOptions options)
    {
        var monitors = Native.EnumerateMonitors();
        if (monitors.Count == 0)
            return;

        int covered = 0;
        bool allTransparent = true;
        foreach (var mon in monitors)
        {
            try
            {
                var win = BuildOverlayWindow(options);
                win.Show();
                var hwnd = new WindowInteropHelper(win).Handle;
                ApplyOverlayStyles(hwnd);

                if (Native.SetWindowDisplayAffinity(hwnd, Native.WDA_EXCLUDEFROMCAPTURE))
                {
                    if (!Native.GetWindowDisplayAffinity(hwnd, out uint aff) || aff != Native.WDA_EXCLUDEFROMCAPTURE)
                        allTransparent = false;
                }
                else
                {
                    allTransparent = false;
                    Log($"SetWindowDisplayAffinity failed (Win32={Marshal.GetLastWin32Error()})");
                }

                Native.SetWindowPos(
                    hwnd,
                    Native.HWND_TOPMOST,
                    mon.Rect.Left,
                    mon.Rect.Top,
                    Math.Max(1, mon.Rect.Right - mon.Rect.Left),
                    Math.Max(1, mon.Rect.Bottom - mon.Rect.Top),
                    Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW | Native.SWP_FRAMECHANGED
                );

                _overlays.Add(win);
                _slots.Add(new OverlaySlot { Hwnd = hwnd, Rect = mon.Rect });
                covered++;
            }
            catch (Exception ex)
            {
                allTransparent = false;
                Log($"overlay creation failed on monitor {mon.DeviceName}: {ex.Message}");
            }
        }

        if (covered == 0)
        {
            TearDownOverlays();
            return;
        }

        _captureTransparent = allTransparent && covered == monitors.Count;

        if (options.ImageBytes is { Length: > 0 })
        {
            _customImageApplied = true;
            _customImageBytes = options.ImageBytes;
            _imageHash = ShortHash(options.ImageBytes);
        }
        else
        {
            _customImageApplied = false;
            _customImageBytes = null;
            _imageHash = "";
        }

        _customTitle = options.Title?.Trim() ?? "";
        _customSubtitle = options.Subtitle?.Trim() ?? "";

        Log($"overlays={covered}/{monitors.Count} capture_transparent={_captureTransparent}");
    }

    private Window BuildOverlayWindow(PrivacyScreenOptions options)
    {
        var root = new Grid();

        // Base skin: deep navy gradient so the lock card reads on any wallpaper.
        var gradient = new System.Windows.Media.LinearGradientBrush
        {
            StartPoint = new WpfPoint(0, 0),
            EndPoint = new WpfPoint(1, 1),
        };
        gradient.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x08, 0x0D, 0x18), 0));
        gradient.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x13, 0x1F, 0x36), 0.55));
        gradient.GradientStops.Add(new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x07, 0x0A, 0x12), 1));
        root.Children.Add(new WpfRect { Fill = gradient });

        if (options.ImageBytes is { Length: > 0 })
        {
            var bitmap = TryLoadBitmap(options.ImageBytes);
            if (bitmap != null)
            {
                root.Children.Add(new WpfRect
                {
                    Fill = new System.Windows.Media.ImageBrush(bitmap)
                    {
                        Stretch = System.Windows.Media.Stretch.UniformToFill,
                        Opacity = 0.85,
                    },
                });
                // Scrim keeps the typography legible over arbitrary client artwork.
                root.Children.Add(new WpfRect
                {
                    Fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xAA, 0x00, 0x00, 0x00)),
                });
            }
        }

        root.Children.Add(BuildLockCard(options));

        var win = new Window
        {
            Title = "",
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            AllowsTransparency = false,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x08, 0x0D, 0x18)),
            Content = root,
            Left = -32000,
            Top = -32000,
            Width = 120,
            Height = 120,
            WindowStartupLocation = WindowStartupLocation.Manual,
            UseLayoutRounding = true,
        };
        win.Closing += (_, e) =>
        {
            // A stray WM_CLOSE (task manager, Alt+F4 from a rogue tool) must not unmask the screen.
            if (_active && !_disposed)
                e.Cancel = true;
        };
        return win;
    }

    private FrameworkElement BuildLockCard(PrivacyScreenOptions options)
    {
        string title = string.IsNullOrWhiteSpace(options.Title)
            ? L10n.T("privacy.overlay_title")
            : options.Title.Trim();
        string subtitle = string.IsNullOrWhiteSpace(options.Subtitle)
            ? L10n.T("privacy.overlay_subtitle")
            : options.Subtitle.Trim();

        var card = new StackPanel
        {
            HorizontalAlignment = WpfHAlign.Center,
            VerticalAlignment = WpfVAlign.Center,
            MaxWidth = 760,
        };

        card.Children.Add(new Viewbox
        {
            Width = 96,
            Height = 96,
            HorizontalAlignment = WpfHAlign.Center,
            Margin = new Thickness(0, 0, 0, 26),
            Child = BuildLockGlyph(),
        });

        card.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 34,
            FontWeight = FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF1, 0xF5, 0xF9)),
            HorizontalAlignment = WpfHAlign.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        });

        card.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 16,
            Margin = new Thickness(0, 14, 0, 0),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x94, 0xA3, 0xB8)),
            HorizontalAlignment = WpfHAlign.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 620,
        });

        var rule = new System.Windows.Controls.Border
        {
            Height = 1,
            Width = 220,
            Margin = new Thickness(0, 34, 0, 22),
            HorizontalAlignment = WpfHAlign.Center,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x55, 0x93, 0xC5, 0xFD)),
        };
        card.Children.Add(rule);

        string hint = _localUnlockEnabled
            ? L10n.F("privacy.overlay_unlock_hint", UnlockHotkeyLabel)
            : L10n.T("privacy.overlay_unlock_disabled");

        card.Children.Add(new TextBlock
        {
            Text = hint,
            FontSize = 13,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x64, 0x74, 0x8B)),
            HorizontalAlignment = WpfHAlign.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 600,
        });

        card.Children.Add(new TextBlock
        {
            Text = "OpenUU",
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Margin = new Thickness(0, 30, 0, 0),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3F, 0x4C, 0x5F)),
            HorizontalAlignment = WpfHAlign.Center,
        });

        return card;
    }

    private static FrameworkElement BuildLockGlyph()
    {
        var canvas = new Grid { Width = 24, Height = 26 };
        var stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x93, 0xC5, 0xFD));

        var shackle = new WpfPath
        {
            Data = System.Windows.Media.Geometry.Parse("M 6.5,12 V 8 A 5.5,5.5 0 0 1 17.5,8 V 12"),
            Stroke = stroke,
            StrokeThickness = 1.6,
            StrokeStartLineCap = System.Windows.Media.PenLineCap.Round,
            StrokeEndLineCap = System.Windows.Media.PenLineCap.Round,
            Fill = System.Windows.Media.Brushes.Transparent,
        };
        var body = new WpfPath
        {
            Data = System.Windows.Media.Geometry.Parse(
                "M 3,12 H 21 A 3,3 0 0 1 24,15 V 24 A 2,2 0 0 1 22,26 H 2 A 2,2 0 0 1 0,24 V 15 A 3,3 0 0 1 3,12 Z"),
            Fill = stroke,
        };
        var keyhole = new WpfPath
        {
            Data = System.Windows.Media.Geometry.Parse("M 12,16 A 2,2 0 1 1 11.99,16 Z M 11,18 H 13 V 22 H 11 Z"),
            Fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x08, 0x0D, 0x18)),
        };

        canvas.Children.Add(shackle);
        canvas.Children.Add(body);
        canvas.Children.Add(keyhole);
        return canvas;
    }

    private static BitmapImage? TryLoadBitmap(byte[] bytes)
    {
        try
        {
            using var stream = new System.IO.MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private static string ShortHash(byte[] bytes)
    {
        try
        {
            byte[] hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash).ToLowerInvariant()[..16];
        }
        catch
        {
            return "";
        }
    }

    private static void ApplyOverlayStyles(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            nint style = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE);
            nint next = style
                        | Native.WS_EX_TOOLWINDOW
                        | Native.WS_EX_NOACTIVATE
                        | Native.WS_EX_TRANSPARENT
                        | Native.WS_EX_TOPMOST;
            Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, next);
            // WS_EX_TRANSPARENT must be re-applied once the window has a hit-test region, otherwise
            // the first click after Show() still lands on the overlay and would steal remote input.
            Native.SetWindowPos(
                hwnd,
                Native.HWND_TOPMOST,
                0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED
            );
        }
        catch (Exception ex)
        {
            try { OpenUULogger.Shared.Warn("PRIVACY", $"apply overlay styles failed: {ex.Message}"); } catch { }
        }
    }

    private void TearDownOverlays()
    {
        foreach (var win in _overlays.ToArray())
        {
            try
            {
                win.Closing -= null;
                win.Close();
            }
            catch
            {
            }
        }
        _overlays.Clear();
        _slots.Clear();
        _captureTransparent = false;
    }

    private void StartReassertTimer()
    {
        StopReassertTimer();
        var timer = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => ReassertTopmost();
        timer.Start();
        _reassertTimer = timer;
    }

    private void StopReassertTimer()
    {
        if (_reassertTimer == null) return;
        try { _reassertTimer.Stop(); } catch { }
        _reassertTimer = null;
    }

    /// <summary>Keeps the overlays above any window the local user (or a remote app) raises.</summary>
    private void ReassertTopmost()
    {
        if (!_active) return;

        // Monitor count changed (docked/undocked, resolution switch): rebuild at the new geometry.
        var monitors = Native.EnumerateMonitors();
        if (monitors.Count != _slots.Count)
        {
            Log("monitor layout changed, rebuilding overlays");
            TearDownOverlays();
            CreateOverlays(new PrivacyScreenOptions(
                _localUnlockEnabled,
                _lockOnLocalUnlock,
                Title: _customTitle,
                Subtitle: _customSubtitle,
                ImageBytes: _customImageBytes));
            if (_slots.Count == 0) Teardown();
            return;
        }

        for (int i = 0; i < _slots.Count && i < monitors.Count; i++)
        {
            var slot = _slots[i];
            var mon = monitors[i];
            if (slot.Hwnd == IntPtr.Zero) continue;
            Native.SetWindowPos(
                slot.Hwnd,
                Native.HWND_TOPMOST,
                mon.Rect.Left,
                mon.Rect.Top,
                Math.Max(1, mon.Rect.Right - mon.Rect.Left),
                Math.Max(1, mon.Rect.Bottom - mon.Rect.Top),
                Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW
            );
        }
    }

    // ---------------------------------------------------------------- input shield

    private void InstallShield()
    {
        if (_kbdHook != IntPtr.Zero || _mouseHook != IntPtr.Zero)
            return;

        _kbdProc = KeyboardHookProc;
        _mouseProc = MouseHookProc;
        _kbdHook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _kbdProc, IntPtr.Zero, 0);
        _mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _mouseProc, IntPtr.Zero, 0);
        if (_kbdHook == IntPtr.Zero)
            Log($"keyboard hook install failed (Win32={Marshal.GetLastWin32Error()})");
        if (_mouseHook == IntPtr.Zero)
            Log($"mouse hook install failed (Win32={Marshal.GetLastWin32Error()})");
    }

    private void UninstallShield()
    {
        if (_kbdHook != IntPtr.Zero)
        {
            try { Native.UnhookWindowsHookEx(_kbdHook); } catch { }
            _kbdHook = IntPtr.Zero;
        }
        if (_mouseHook != IntPtr.Zero)
        {
            try { Native.UnhookWindowsHookEx(_mouseHook); } catch { }
            _mouseHook = IntPtr.Zero;
        }
        _kbdProc = null;
        _mouseProc = null;
    }

    /// <summary>
    /// Swallows every hardware keystroke while the screen is masked. Input injected by
    /// <see cref="InputInjector"/> (remote control) carries <c>LLKHF_INJECTED</c> and passes through,
    /// so the controlling client keeps working while the local user cannot type blindly.
    /// </summary>
    private IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || !_active)
            return Native.CallNextHookEx(_kbdHook, nCode, wParam, lParam);

        try
        {
            var info = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            bool injected = (info.flags & Native.LLKHF_INJECTED) != 0;
            int msg = (int)wParam;
            bool isDown = msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN;

            if (!injected)
            {
                TrackModifiers(info.vkCode, isDown);
                if (isDown && _localUnlockEnabled && IsUnlockCombo(info.vkCode))
                {
                    try { _dispatcher.BeginInvoke(new Action(HandleLocalUnlock), DispatcherPriority.Send); } catch { }
                    return (IntPtr)1;
                }
            }

            if (injected)
                return Native.CallNextHookEx(_kbdHook, nCode, wParam, lParam);

            return (IntPtr)1;
        }
        catch
        {
            return Native.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }
    }

    /// <summary>Swallows hardware mouse/touchpad input so the local user cannot blind-click the desktop.</summary>
    private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || !_active)
            return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);

        try
        {
            var info = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
            if ((info.flags & Native.LLMHF_INJECTED) != 0)
                return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
            return (IntPtr)1;
        }
        catch
        {
            return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }
    }

    private void TrackModifiers(uint vk, bool isDown)
    {
        switch (vk)
        {
            case Native.VK_CONTROL:
            case Native.VK_LCONTROL:
            case Native.VK_RCONTROL:
                _ctrlHeld = isDown;
                break;
            case Native.VK_MENU:
            case Native.VK_LMENU:
            case Native.VK_RMENU:
                _altHeld = isDown;
                break;
            case Native.VK_SHIFT:
            case Native.VK_LSHIFT:
            case Native.VK_RSHIFT:
                _shiftHeld = isDown;
                break;
        }
    }

    private bool IsUnlockCombo(uint vk)
        => vk == Native.VK_P && _ctrlHeld && _altHeld && _shiftHeld;

    private void HandleLocalUnlock()
    {
        if (!_active) return;
        Log("local unlock hotkey pressed");
        DisableCore("unlocked_by_local");
        if (_lockOnLocalUnlock)
        {
            try { Native.LockWorkStation(); } catch { }
        }
    }

    // ---------------------------------------------------------------- native interop

    private static class Native
    {
        public const uint WDA_NONE = 0x00000000;
        public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

        public const int GWL_EXSTYLE = -20;
        public const nint WS_EX_TRANSPARENT = 0x00000020;
        public const nint WS_EX_TOPMOST = 0x00000008;
        public const nint WS_EX_TOOLWINDOW = 0x00000080;
        public const nint WS_EX_NOACTIVATE = 0x08000000;

        public static readonly IntPtr HWND_TOPMOST = new(-1);

        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_FRAMECHANGED = 0x0020;
        public const uint SWP_SHOWWINDOW = 0x0040;

        public const int WH_KEYBOARD_LL = 13;
        public const int WH_MOUSE_LL = 14;
        public const uint LLKHF_INJECTED = 0x00000010;
        public const uint LLMHF_INJECTED = 0x00000001;

        public const int WM_KEYDOWN = 0x0100;
        public const int WM_KEYUP = 0x0101;
        public const int WM_SYSKEYDOWN = 0x0104;

        public const uint VK_SHIFT = 0x10;
        public const uint VK_CONTROL = 0x11;
        public const uint VK_MENU = 0x12;
        public const uint VK_LSHIFT = 0xA0;
        public const uint VK_RSHIFT = 0xA1;
        public const uint VK_LCONTROL = 0xA2;
        public const uint VK_RCONTROL = 0xA3;
        public const uint VK_LMENU = 0xA4;
        public const uint VK_RMENU = 0xA5;
        public const uint VK_P = 0x50;

        public const int CCHDEVICENAME = 32;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;

            public int Width => Right - Left;
            public int Height => Bottom - Top;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCHDEVICENAME)]
            public string szDevice;
        }

        public sealed class MonitorInfo
        {
            public RECT Rect { get; init; }
            public string DeviceName { get; init; } = "";
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT lprcMonitor, IntPtr dwData);

        public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint pdwAffinity);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        public static extern nint GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        public static extern nint SetWindowLongPtr(IntPtr hWnd, int nIndex, nint dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, Delegate lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool LockWorkStation();

        /// <summary>Enumerates physical monitors in physical pixel coordinates (process is PerMonitorV2).</summary>
        public static List<MonitorInfo> EnumerateMonitors()
        {
            var result = new List<MonitorInfo>();
            try
            {
                MonitorEnumProc proc = (IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data) =>
                {
                    string name = "";
                    var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                    if (GetMonitorInfo(hMonitor, ref info))
                        name = info.szDevice ?? "";
                    result.Add(new MonitorInfo { Rect = new RECT { Left = rect.Left, Top = rect.Top, Right = rect.Right, Bottom = rect.Bottom }, DeviceName = name });
                    return true;
                };
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
                GC.KeepAlive(proc);
            }
            catch
            {
            }
            return result;
        }
    }
}