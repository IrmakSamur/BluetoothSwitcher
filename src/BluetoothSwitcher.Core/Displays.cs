using System.Globalization;
using System.Runtime.InteropServices;

namespace BluetoothSwitcher.Core;

public enum HdrState
{
    /// <summary>Windows did not say (older Windows, or the query failed).</summary>
    Unknown,

    /// <summary>The display cannot show HDR.</summary>
    NotSupported,

    Off,
    On,
}

/// <summary>One active display, as Windows has it configured right now.</summary>
/// <param name="GdiName">Windows' name for the desktop source, e.g. \\.\DISPLAY1.</param>
public sealed record DisplayState(
    string Name,
    string GdiName,
    int Width,
    int Height,
    double RefreshHz,
    HdrState Hdr,
    bool IsPrimary,
    int BitsPerColor = 0)
{
    /// <summary>"10-bit", or empty when Windows did not say.</summary>
    public string BitDepthText => BitsPerColor > 0 ? $"{BitsPerColor}-bit" : string.Empty;

    public string Resolution => $"{Width} × {Height}";

    /// <summary>"144 Hz", or "59.94 Hz" when the rate is not a whole number.</summary>
    public string Refresh => FormatHz(RefreshHz);

    public string HdrText => Hdr switch
    {
        HdrState.On => "HDR on",
        HdrState.Off => "HDR off",
        HdrState.NotSupported => "No HDR",
        _ => "HDR unknown",
    };

    public static string FormatHz(double hz)
    {
        if (hz <= 0 || double.IsNaN(hz))
            return "? Hz";
        var rounded = Math.Round(hz);
        return Math.Abs(hz - rounded) < 0.05
            ? $"{rounded.ToString("0", CultureInfo.InvariantCulture)} Hz"
            : $"{hz.ToString("0.##", CultureInfo.InvariantCulture)} Hz";
    }
}

/// <summary>
/// Read-only: the active displays with resolution, refresh rate and HDR state, from the
/// Windows display configuration (QueryDisplayConfig). Needs no administrator rights and
/// changes nothing. The refresh rate is the display's signal rate, not a game's frame rate.
/// </summary>
public static class DisplayReader
{
    public static IReadOnlyList<DisplayState> ReadActive()
    {
        var result = new List<DisplayState>();
        if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount) != 0)
            return result;

        var paths = new DisplayConfigPathInfo[pathCount];
        var modes = new DisplayConfigModeInfo[modeCount];
        if (QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
            return result;

        for (var i = 0; i < pathCount; i++)
        {
            var path = paths[i];
            int width = 0, height = 0;
            var primary = false;
            var sourceIndex = path.SourceModeInfoIdx;
            if (sourceIndex < modeCount && modes[sourceIndex].InfoType == ModeInfoTypeSource)
            {
                var source = modes[sourceIndex].SourceMode;
                width = (int)source.Width;
                height = (int)source.Height;
                primary = source.PositionX == 0 && source.PositionY == 0;
            }

            var (hdr, bits) = ReadColor(path.TargetAdapterId, path.TargetId);
            var refresh = path.TargetRefreshDenominator == 0
                ? 0
                : (double)path.TargetRefreshNumerator / path.TargetRefreshDenominator;

            result.Add(new DisplayState(
                TargetName(path.TargetAdapterId, path.TargetId) ?? $"Display {i + 1}",
                SourceName(path.SourceAdapterId, path.SourceId) ?? string.Empty,
                width, height, refresh,
                hdr, primary, bits));
        }

        return result.OrderByDescending(d => d.IsPrimary).ToList();
    }

    /// <summary>The GDI name (\\.\DISPLAYn) of the monitor a window is on, or null.</summary>
    public static string? MonitorOfWindow(IntPtr hwnd)
    {
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
            return null;
        var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
        return GetMonitorInfoW(monitor, ref info) ? info.Device : null;
    }

    // ------------------------------------------------------------ device info queries

    private static (HdrState Hdr, int Bits) ReadColor(Luid adapter, uint target)
    {
        // Windows 11 24H2 and later: reports the active colour mode (SDR, WCG or HDR).
        var info2 = new AdvancedColorInfo2
        {
            Header = Header(DeviceInfoGetAdvancedColorInfo2, Marshal.SizeOf<AdvancedColorInfo2>(), adapter, target),
        };
        if (DisplayConfigGetDeviceInfo(ref info2) == 0)
        {
            var hdrSupported = (info2.Value & (1u << 4)) != 0;
            var bits2 = (int)info2.BitsPerColorChannel;
            if (info2.ActiveColorMode == ColorModeHdr)
                return (HdrState.On, bits2);
            return (hdrSupported ? HdrState.Off : HdrState.NotSupported, bits2);
        }

        // Older Windows: "advanced colour enabled" means HDR on.
        var info = new AdvancedColorInfo
        {
            Header = Header(DeviceInfoGetAdvancedColorInfo, Marshal.SizeOf<AdvancedColorInfo>(), adapter, target),
        };
        if (DisplayConfigGetDeviceInfo(ref info) != 0)
            return (HdrState.Unknown, 0);
        var supported = (info.Value & 1u) != 0;
        var enabled = (info.Value & 2u) != 0;
        return (!supported ? HdrState.NotSupported : enabled ? HdrState.On : HdrState.Off, (int)info.BitsPerColorChannel);
    }

    private static string? TargetName(Luid adapter, uint target)
    {
        var name = new TargetDeviceName
        {
            Header = Header(DeviceInfoGetTargetName, Marshal.SizeOf<TargetDeviceName>(), adapter, target),
        };
        if (DisplayConfigGetDeviceInfo(ref name) != 0)
            return null;
        var text = name.MonitorFriendlyDeviceName?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static string? SourceName(Luid adapter, uint source)
    {
        var name = new SourceDeviceName
        {
            Header = Header(DeviceInfoGetSourceName, Marshal.SizeOf<SourceDeviceName>(), adapter, source),
        };
        return DisplayConfigGetDeviceInfo(ref name) == 0 ? name.ViewGdiDeviceName : null;
    }

    private static DeviceInfoHeader Header(uint type, int size, Luid adapter, uint id) =>
        new() { Type = type, Size = (uint)size, AdapterId = adapter, Id = id };

    // ------------------------------------------------------------ interop

    private const uint QdcOnlyActivePaths = 0x2;
    private const uint ModeInfoTypeSource = 1;
    private const uint DeviceInfoGetSourceName = 1;
    private const uint DeviceInfoGetTargetName = 2;
    private const uint DeviceInfoGetAdvancedColorInfo = 9;
    private const uint DeviceInfoGetAdvancedColorInfo2 = 15;
    private const uint ColorModeHdr = 2;
    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    // DISPLAYCONFIG_PATH_INFO, flattened.
    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathInfo
    {
        public Luid SourceAdapterId;
        public uint SourceId;
        public uint SourceModeInfoIdx;
        public uint SourceStatusFlags;
        public Luid TargetAdapterId;
        public uint TargetId;
        public uint TargetModeInfoIdx;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public uint TargetRefreshNumerator;
        public uint TargetRefreshDenominator;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint TargetStatusFlags;
        public uint Flags;
    }

    // DISPLAYCONFIG_SOURCE_MODE
    [StructLayout(LayoutKind.Sequential)]
    private struct SourceModeInfo
    {
        public uint Width;
        public uint Height;
        public uint PixelFormat;
        public int PositionX;
        public int PositionY;
    }

    // DISPLAYCONFIG_MODE_INFO: 16-byte header, then a 48-byte union.
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct DisplayConfigModeInfo
    {
        [FieldOffset(0)] public uint InfoType;
        [FieldOffset(4)] public uint Id;
        [FieldOffset(8)] public Luid AdapterId;
        [FieldOffset(16)] public SourceModeInfo SourceMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfoHeader
    {
        public uint Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TargetDeviceName
    {
        public DeviceInfoHeader Header;
        public uint Flags;
        public uint OutputTechnology;
        public ushort EdidManufactureId;
        public ushort EdidProductCodeId;
        public uint ConnectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string MonitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string MonitorDevicePath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceDeviceName
    {
        public DeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string ViewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdvancedColorInfo
    {
        public DeviceInfoHeader Header;
        public uint Value;
        public uint ColorEncoding;
        public uint BitsPerColorChannel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdvancedColorInfo2
    {
        public DeviceInfoHeader Header;
        public uint Value;
        public uint ColorEncoding;
        public uint BitsPerColorChannel;
        public uint ActiveColorMode;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public int MonitorLeft, MonitorTop, MonitorRight, MonitorBottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out int pathCount, out int modeCount);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref int pathCount, [Out] DisplayConfigPathInfo[] paths,
        ref int modeCount, [Out] DisplayConfigModeInfo[] modes, IntPtr topologyId);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int DisplayConfigGetDeviceInfo(ref TargetDeviceName request);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName request);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int DisplayConfigGetDeviceInfo(ref AdvancedColorInfo request);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int DisplayConfigGetDeviceInfo(ref AdvancedColorInfo2 request);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfoEx info);
}
