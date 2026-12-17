using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BluetoothSwitcher.Core;

/// <summary>A program that has a device of the adapter's tree open.</summary>
public sealed record HandleHolder(int ProcessId, string ProcessName, string DeviceObjectName);

/// <summary>
/// Read-only: finds which programs hold an open handle on given kernel device objects.
/// Needs no administrator rights, but can then only inspect the user's own unelevated
/// programs (Steam is one). Services cannot be inspected, so an empty result never
/// proves that a device is free.
///
/// To read a handle's name a temporary copy is made in this process and closed again;
/// the inspected program is not affected.
/// </summary>
public static class HandleHolderScanner
{
    private const int SystemExtendedHandleInformation = 64;
    private const int ObjectNameInformation = 1;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const uint ProcessDupHandle = 0x0040;
    private const uint DuplicateSameAccess = 0x2;
    private const int EntrySize = 40;   // SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX on 64-bit Windows
    private static readonly TimeSpan NameQueryTimeout = TimeSpan.FromMilliseconds(200);

    public static IReadOnlyList<HandleHolder> Find(IReadOnlyCollection<string> deviceObjectNames)
    {
        var hits = new List<HandleHolder>();
        if (deviceObjectNames.Count == 0 || IntPtr.Size != 8)
            return hits;

        var me = Environment.ProcessId;
        using var probe = File.OpenRead(Path.Combine(Environment.SystemDirectory, "ntdll.dll"));
        var probeHandle = probe.SafeFileHandle.DangerousGetHandle().ToInt64();

        var size = 1 << 22;
        var table = Marshal.AllocHGlobal(size);
        var processes = new Dictionary<int, IntPtr>();
        try
        {
            int status;
            while ((status = NtQuerySystemInformation(SystemExtendedHandleInformation, table, size, out var needed)) == StatusInfoLengthMismatch)
            {
                Marshal.FreeHGlobal(table);
                size = Math.Max(size * 2, needed + (1 << 20));
                table = Marshal.AllocHGlobal(size);
            }
            if (status != 0)
                throw new InvalidOperationException($"NtQuerySystemInformation failed: 0x{status:X8}");

            var count = Marshal.ReadInt64(table);
            var first = IntPtr.Add(table, 16);

            // Which object type number means "File"? Look up our own known file handle.
            var fileType = -1;
            for (long i = 0; i < count; i++)
            {
                var entry = IntPtr.Add(first, checked((int)(i * EntrySize)));
                if (Marshal.ReadInt64(entry, 8) == me && Marshal.ReadInt64(entry, 16) == probeHandle)
                {
                    fileType = (ushort)Marshal.ReadInt16(entry, 30);
                    break;
                }
            }
            if (fileType < 0)
                throw new InvalidOperationException("Could not determine the File object type.");

            for (long i = 0; i < count; i++)
            {
                var entry = IntPtr.Add(first, checked((int)(i * EntrySize)));
                if ((ushort)Marshal.ReadInt16(entry, 30) != fileType)
                    continue;
                var pid = (int)Marshal.ReadInt64(entry, 8);
                if (pid == me || pid <= 4)
                    continue;

                if (!processes.TryGetValue(pid, out var process))
                {
                    process = OpenProcess(ProcessDupHandle, false, pid);
                    processes[pid] = process;
                }
                if (process == IntPtr.Zero)
                    continue;   // elevated or system process: not inspectable from here

                if (!DuplicateHandle(process, new IntPtr(Marshal.ReadInt64(entry, 16)), GetCurrentProcess(), out var copy, 0, false, DuplicateSameAccess))
                    continue;

                // A name query can block on some handles (pipes); give up on those.
                var query = Task.Run(() => QueryName(copy));
                if (!query.Wait(NameQueryTimeout))
                    continue;
                CloseHandle(copy);
                var name = query.Result;
                if (name is null)
                    continue;

                foreach (var device in deviceObjectNames)
                {
                    if (name.Equals(device, StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith(device + @"\", StringComparison.OrdinalIgnoreCase))
                    {
                        hits.Add(new HandleHolder(pid, ProcessNameOf(pid), device));
                        break;
                    }
                }
            }
        }
        finally
        {
            foreach (var p in processes.Values)
                if (p != IntPtr.Zero) CloseHandle(p);
            Marshal.FreeHGlobal(table);
        }
        return hits;
    }

    private static string? QueryName(IntPtr handle)
    {
        // Disk files (1) and pipes (3) are never Bluetooth devices, and pipes can block.
        var type = GetFileType(handle);
        if (type is 1 or 3)
            return null;
        var buffer = Marshal.AllocHGlobal(2048);
        try
        {
            if (NtQueryObject(handle, ObjectNameInformation, buffer, 2048, out _) != 0)
                return null;
            int length = Marshal.ReadInt16(buffer);
            var text = Marshal.ReadIntPtr(buffer, 8);
            return length <= 0 || text == IntPtr.Zero ? null : Marshal.PtrToStringUni(text, length / 2);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string ProcessNameOf(int pid)
    {
        try { return Process.GetProcessById(pid).ProcessName; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return "unknown"; }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returned);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryObject(IntPtr handle, int infoClass, IntPtr buffer, int length, out int returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr source, IntPtr targetProcess, out IntPtr target,
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr handle);
}

/// <summary>
/// Programs known to keep a Bluetooth device open and refuse to let go of it, so that
/// Windows will not stop the adapter. Checked before a switch is attempted.
/// </summary>
public interface IBlockerProbe
{
    /// <summary>Display names of known blockers currently holding the active adapter's devices.</summary>
    Task<IReadOnlyList<string>> FindKnownBlockersAsync(BluetoothSnapshot snapshot, CancellationToken cancellationToken = default);
}

/// <summary>Looks for known blockers among the programs holding the active adapter's device tree.</summary>
public sealed class HandleBlockerProbe : IBlockerProbe
{
    // Process name -> name shown to the user. Only programs seen to block persistently
    // belong here: on 2026-11-11/12 Steam kept a connected controller open and Windows
    // refused to stop the adapter until Steam was closed. XboxService and the Connected
    // Devices Platform service also hold these devices but were never seen to block.
    private static readonly Dictionary<string, string> KnownBlockers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["steam"] = "Steam",
    };

    public Task<IReadOnlyList<string>> FindKnownBlockersAsync(BluetoothSnapshot snapshot, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<string>>(() =>
        {
            if (snapshot.Running is not { } role || snapshot.Get(role) is not { } adapter)
                return [];
            var holders = HandleHolderScanner.Find(DevNode.SubtreeObjectNames(adapter.InstanceId));
            return holders
                .Select(h => KnownBlockers.TryGetValue(h.ProcessName, out var shown) ? shown : null)
                .Where(n => n is not null)
                .Select(n => n!)
                .Distinct()
                .ToList();
        }, cancellationToken);
}
