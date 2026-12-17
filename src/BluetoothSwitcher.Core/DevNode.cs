using System.Runtime.InteropServices;

namespace BluetoothSwitcher.Core;

/// <summary>
/// Read-only queries against the Windows Configuration Manager. Needs no administrator
/// rights and changes nothing.
/// </summary>
public static class DevNode
{
    private const uint CrSuccess = 0;
    private const uint DnNeedRestart = 0x00000100;

    /// <summary>
    /// True when Windows has flagged the device as needing a system restart. Returns
    /// null when the device cannot be found or queried, so the caller can tell "not
    /// flagged" apart from "unknown".
    /// </summary>
    public static bool? NeedsRestart(string instanceId)
    {
        try
        {
            if (CM_Locate_DevNodeW(out var devInst, instanceId, 0) != CrSuccess)
                return null;
            if (CM_Get_DevNode_Status(out var status, out _, devInst, 0) != CrSuccess)
                return null;
            return (status & DnNeedRestart) != 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Kernel object names (for example "\Device\0000008a") of a device and everything
    /// below it. Read-only. Returns an empty list if the device cannot be found.
    /// </summary>
    public static IReadOnlyList<string> SubtreeObjectNames(string instanceId)
    {
        var names = new List<string>();
        try
        {
            if (CM_Locate_DevNodeW(out var root, instanceId, 0) == CrSuccess)
                Collect(root, names, depth: 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        return names;
    }

    /// <summary>
    /// Paired Bluetooth devices under an adapter (BTHENUM\DEV_* and BTHLE\DEV_*), with their
    /// name and whether they are connected right now. Read-only.
    /// </summary>
    public static IReadOnlyList<BluetoothPeripheral> PairedDevices(string adapterInstanceId)
    {
        var found = new List<BluetoothPeripheral>();
        try
        {
            if (CM_Locate_DevNodeW(out var root, adapterInstanceId, 0) == CrSuccess)
                CollectPeripherals(root, found, depth: 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        return found;
    }

    private static void CollectPeripherals(uint devInst, List<BluetoothPeripheral> found, int depth)
    {
        if (depth > 8 || found.Count > 64)
            return;
        var id = InstanceIdOf(devInst);
        if (id is not null && (id.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase) ||
                               id.StartsWith(@"BTHLE\DEV_", StringComparison.OrdinalIgnoreCase)))
        {
            var name = StringProperty(devInst, FriendlyNameKey) ?? StringProperty(devInst, DeviceDescKey) ?? "Bluetooth device";
            found.Add(new BluetoothPeripheral(name, BoolProperty(devInst, ConnectedKey) == true));
            return;   // its children are services of the same device
        }
        if (CM_Get_Child(out var child, devInst, 0) != CrSuccess)
            return;
        do
        {
            CollectPeripherals(child, found, depth + 1);
        }
        while (CM_Get_Sibling(out child, child, 0) == CrSuccess);
    }

    private static string? InstanceIdOf(uint devInst)
    {
        var buffer = new char[400];
        return CM_Get_Device_IDW(devInst, buffer, buffer.Length, 0) == CrSuccess
            ? new string(buffer).TrimEnd('\0')
            : null;
    }

    private static string? StringProperty(uint devInst, DevPropKey key)
    {
        var buffer = new byte[1024];
        var size = (uint)buffer.Length;
        if (CM_Get_DevNode_PropertyW(devInst, ref key, out _, buffer, ref size, 0) != CrSuccess || size < 2)
            return null;
        var text = System.Text.Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0').Trim();
        return text.Length == 0 ? null : text;
    }

    private static bool? BoolProperty(uint devInst, DevPropKey key)
    {
        var buffer = new byte[4];
        var size = (uint)buffer.Length;
        if (CM_Get_DevNode_PropertyW(devInst, ref key, out _, buffer, ref size, 0) != CrSuccess || size < 1)
            return null;
        return buffer[0] != 0;   // DEVPROP_TRUE is 0xFF
    }

    // DEVPKEY_Device_FriendlyName, DEVPKEY_Device_DeviceDesc, DEVPKEY_Bluetooth "connected".
    private static readonly DevPropKey FriendlyNameKey = new()
    {
        FmtId = new Guid(0xa45c254e, 0xdf1c, 0x4efd, 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0),
        Pid = 14,
    };

    private static readonly DevPropKey DeviceDescKey = new()
    {
        FmtId = new Guid(0xa45c254e, 0xdf1c, 0x4efd, 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0),
        Pid = 2,
    };

    private static readonly DevPropKey ConnectedKey = new()
    {
        FmtId = new Guid(0x83da6326, 0x97a6, 0x4088, 0x94, 0x53, 0xa1, 0x92, 0x3f, 0x57, 0x3b, 0x29),
        Pid = 15,
    };

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_IDW(uint devInst, char[] buffer, int length, uint flags);

    private static void Collect(uint devInst, List<string> names, int depth)
    {
        if (depth > 16 || names.Count > 512)
            return;   // a device tree this deep or wide is not a Bluetooth adapter
        if (ObjectNameOf(devInst) is { Length: > 0 } name)
            names.Add(name);
        if (CM_Get_Child(out var child, devInst, 0) != CrSuccess)
            return;
        do
        {
            Collect(child, names, depth + 1);
        }
        while (CM_Get_Sibling(out child, child, 0) == CrSuccess);
    }

    private static string? ObjectNameOf(uint devInst)
    {
        var key = PdoNameKey;
        var buffer = new byte[1024];
        var size = (uint)buffer.Length;
        if (CM_Get_DevNode_PropertyW(devInst, ref key, out _, buffer, ref size, 0) != CrSuccess || size < 2)
            return null;
        return System.Text.Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
    }

    // DEVPKEY_Device_PDOName
    private static readonly DevPropKey PdoNameKey = new()
    {
        FmtId = new Guid(0xa45c254e, 0xdf1c, 0x4efd, 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0),
        Pid = 16,
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid FmtId;
        public uint Pid;
    }

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_Child(out uint child, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_Sibling(out uint sibling, uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_PropertyW(uint devInst, ref DevPropKey key, out uint type, byte[] buffer, ref uint size, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);
}
