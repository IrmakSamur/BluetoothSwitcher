using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace BluetoothSwitcher.Core;

/// <summary>A Bluetooth device paired with an adapter, and whether it is connected right now.</summary>
public sealed record BluetoothPeripheral(string Name, bool Connected);

/// <summary>
/// Read-only facts about the gaming setup shown next to the displays. Nothing here needs
/// administrator rights or changes any setting.
/// </summary>
public static class SetupInfo
{
    // ------------------------------------------------------------ Game Mode and Auto HDR

    /// <summary>
    /// Windows Game Mode (Settings, Gaming, Game Mode). Windows leaves the value out until the
    /// toggle is first changed, and Game Mode is on by default, so a missing value means on.
    /// Returns null if the setting cannot be read.
    /// </summary>
    public static bool? GameModeEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\GameBar");
            return ParseGameMode(key?.GetValue("AutoGameModeEnabled"));
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    public static bool ParseGameMode(object? value) => value is not int i || i != 0;

    /// <summary>
    /// Auto HDR (Settings, Display, Graphics). Stored in the DirectX user settings as
    /// "AutoHDREnable=1". Returns null if the setting cannot be read.
    /// </summary>
    public static bool? AutoHdrEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
            return ParseAutoHdr(key?.GetValue("DirectXUserGlobalSettings") as string);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>Reads "AutoHDREnable" from a "Name=value;Name=value;" settings string. Missing means off.</summary>
    public static bool ParseAutoHdr(string? settings)
    {
        if (string.IsNullOrEmpty(settings))
            return false;
        foreach (var part in settings.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && part[..eq].Equals("AutoHDREnable", StringComparison.OrdinalIgnoreCase))
                return part[(eq + 1)..].Trim() == "1";
        }
        return false;
    }

    // ------------------------------------------------------------ sound output

    /// <summary>The name of the device Windows plays sound on by default, or null.</summary>
    public static string? DefaultSoundOutput()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IPropertyStore? store = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (enumerator.GetDefaultAudioEndpoint(DataFlowRender, RoleConsole, out device) != 0 || device is null)
                return null;
            if (device.OpenPropertyStore(StgmRead, out store) != 0 || store is null)
                return null;
            var key = FriendlyNameKey;
            if (store.GetValue(ref key, out var value) != 0)
                return null;
            try
            {
                return value.Type == VtLpwstr && value.Pointer != IntPtr.Zero ? Marshal.PtrToStringUni(value.Pointer) : null;
            }
            finally
            {
                PropVariantClear(ref value);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            return null;
        }
        finally
        {
            if (store is not null) Marshal.ReleaseComObject(store);
            if (device is not null) Marshal.ReleaseComObject(device);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }
    }

    private const int DataFlowRender = 0;
    private const int RoleConsole = 0;
    private const int StgmRead = 0;
    private const ushort VtLpwstr = 31;

    private static readonly PropertyKey FriendlyNameKey = new()
    {
        FmtId = new Guid(0xa45c254e, 0xdf1c, 0x4efd, 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0),
        Pid = 14,
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FmtId;
        public uint Pid;
    }

    // PROPVARIANT: 8-byte header, then the value. 24 bytes on 64-bit Windows.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, out IntPtr result);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
}
