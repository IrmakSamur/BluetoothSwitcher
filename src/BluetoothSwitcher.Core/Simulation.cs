namespace BluetoothSwitcher.Core;

public enum SimulationMode
{
    /// <summary>Switches succeed.</summary>
    Normal,

    /// <summary>The target fails to start; the engine rolls back.</summary>
    FailAndRollBack,

    /// <summary>The engine dies after disabling the active adapter; Bluetooth ends up off.</summary>
    DieMidSwitch,

    /// <summary>The UAC prompt is declined.</summary>
    DeclineApproval,

    /// <summary>The engine logs success but the adapters do not change.</summary>
    LieAboutSuccess,

    /// <summary>
    /// The disable is vetoed because a program has a Bluetooth device open, as Steam
    /// did on 2026-11-11: the adapter keeps running but is flagged as needing a restart.
    /// </summary>
    VetoedNeedsRestart,

    /// <summary>
    /// The two-phase engine's stop request is refused: nothing is written, the adapter
    /// keeps running, no restart flag, exit code 6.
    /// </summary>
    BlockedCleanly,

    /// <summary>
    /// Like <see cref="BlockedCleanly"/>, but the blocker is the Windows Device Association
    /// Service and the engine has already retried, as on 2026-11-16 21:47.
    /// </summary>
    BlockedByWindows,

    /// <summary>
    /// Steam is holding a controller on the active adapter. The pre-check finds it and the
    /// engine is never started.
    /// </summary>
    SteamHoldsController,

    /// <summary>
    /// After a cold boot the dongle is switched on but did not start (Windows problem code 10),
    /// as on 2026-12-13 and 2026-12-17. A restart brings it up unless <c>RestartFixes</c> is false.
    /// </summary>
    FailedToStart,
}

/// <summary>
/// In-memory stand-in for both adapters and the switch engine. Used by "--demo" and by
/// the tests. Touches no real device.
/// </summary>
public sealed class SimulatedHardware : IDeviceStateReader, ISwitchRunner, IBlockerProbe
{
    public Task<IReadOnlyList<string>> FindKnownBlockersAsync(BluetoothSnapshot snapshot, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>(Mode == SimulationMode.SteamHoldsController ? ["Steam"] : []);

    private const string InternalId = @"USB\VID_0489&PID_E139&MI_00\SIM&INTERNAL";
    private const string ExternalId = @"USB\VID_33FA&PID_0012\SIM&EXTERNAL";

    private readonly object _gate = new();
    private string _internalStatus = "Disabled";
    private string _externalStatus = "Started";
    private bool _enumerator = true;
    private AdapterRole? _needsRestart;

    /// <summary>Flags one adapter as needing a system restart, or clears the flag.</summary>
    public void SetRestartPending(AdapterRole? role) { lock (_gate) { _needsRestart = role; } }

    private SimulationMode _mode = SimulationMode.Normal;

    public SimulationMode Mode
    {
        get => _mode;
        set
        {
            _mode = value;
            // Starting state of a cold boot where the dongle failed to start (2026-12-13/17).
            if (value == SimulationMode.FailedToStart)
                Set("Disabled", "Problem", enumerator: false);
        }
    }

    /// <summary>In <see cref="SimulationMode.FailedToStart"/>: whether a restart brings the adapter up.</summary>
    public bool RestartFixes { get; set; } = true;

    /// <summary>Scales every simulated wait. Tests use 0.</summary>
    public double Speed { get; set; } = 1.0;

    public int RunCount { get; private set; }

    public void Set(string internalStatus, string externalStatus, bool enumerator)
    {
        lock (_gate)
        {
            _internalStatus = internalStatus;
            _externalStatus = externalStatus;
            _enumerator = enumerator;
        }
    }

    public Task<BluetoothSnapshot> ReadAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var devices = new List<PnpDevice>
            {
                new(InternalId, "MediaTek Bluetooth Adapter", _internalStatus),
                new(ExternalId, "BARROT Bluetooth 6.0 Adapter", _externalStatus),
            };
            if (_enumerator)
                devices.Add(new(AdapterCatalog.EnumeratorPrefix + "SIM&0&1", "Microsoft Bluetooth Enumerator", "Started"));
            var flagged = _needsRestart switch
            {
                AdapterRole.Internal => InternalId,
                AdapterRole.External => ExternalId,
                _ => null,
            };
            return Task.FromResult(PnpUtilParser.ToSnapshot(devices, id => id == flagged));
        }
    }

    public async Task<ScriptRunResult> RunAsync(AdapterRole target, Action<int>? onStarted, CancellationToken cancellationToken,
        EngineAction action = EngineAction.Switch)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RunCount++;
        var lines = new List<string>();

        void Log(string level, string message)
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level,-5}] {message}";
            lines.Add(line);
        }
        Task Wait(int milliseconds) => Task.Delay(TimeSpan.FromMilliseconds(milliseconds * Speed), CancellationToken.None);
        void SetStatus(AdapterRole role, string status)
        {
            lock (_gate)
            {
                if (role == AdapterRole.Internal) _internalStatus = status; else _externalStatus = status;
            }
        }
        void SetEnumerator(bool up) { lock (_gate) { _enumerator = up; } }
        ScriptRunResult Exit(int? code)
        {
            if (code is { } c) Log("INFO", $"Exit code: {c}.");
            return new(ScriptRunStatus.Exited, code ?? -1, code, "(simulated)", lines, null);
        }

        await Wait(1200); // the UAC prompt
        if (Mode == SimulationMode.DeclineApproval)
            return new(ScriptRunStatus.Declined, null, null, null, [], null);

        onStarted?.Invoke(0);

        if (action == EngineAction.Restart)
        {
            Log("INFO", $"Plan: restart {AdapterCatalog.Location(target)}.");
            await Wait(1800);
            if (RestartFixes)
            {
                SetStatus(target, "Started");
                await Wait(300);
                SetEnumerator(true);
                Log("INFO", "SUCCESS: running again.");
                return Exit(0);
            }
            Log("ERROR", "still did not start.");
            return Exit(2);
        }

        var source = AdapterCatalog.Other(target);
        Log("INFO", $"BluetoothSwitcher engine (simulated). Requested target: {AdapterCatalog.Location(target)}.");
        await Wait(1600); // adapter detection

        if (Mode == SimulationMode.LieAboutSuccess)
        {
            Log("INFO", "SUCCESS: (simulated lie)");
            return Exit(0);
        }

        Log("INFO", "Step 1/4: disable the active adapter.");
        await Wait(300);

        if (Mode is SimulationMode.BlockedCleanly or SimulationMode.BlockedByWindows)
        {
            // Same lines as poc/Switch-Adapter-Next.ps1 writes: one attempt plus 3 retries.
            var blocker = Mode == SimulationMode.BlockedCleanly
                ? "steam.exe (pid 1234)"
                : "svchost.exe (pid 4224) services: DeviceAssociationService";
            for (var attempt = 1; attempt <= 4; attempt++)
            {
                Log("INFO", "  stop request returned 0x17");
                Log("WARN", $"  BLOCKER: {blocker}");
                if (attempt < 4)
                    await Wait(1000);
            }
            Log("ERROR", "Windows refused to stop the adapter 4 times. Nothing was written.");
            Log("WARN", "Blocked. No restart is needed.");
            return Exit(6);
        }

        if (Mode == SimulationMode.VetoedNeedsRestart)
        {
            // Exactly what pnputil reported on the real machine.
            SetRestartPending(source);
            Log("INFO", "  pnputil> System reboot is needed to complete configuration operations!");
            Log("INFO", "  pnputil exit code: 3010");
            Log("ERROR", "Disable returned exit code 3010 (3010 means a reboot is required).");
            Log("WARN", "ROLLBACK: restoring the original adapter.");
            await Wait(5000);
            Log("WARN", "Rolled back.");
            return Exit(2);
        }

        SetStatus(source, "Disabled");
        SetEnumerator(false);

        if (Mode == SimulationMode.DieMidSwitch)
            return Exit(null);

        Log("INFO", "Step 2/4: wait up to 15s for it to stop.");
        await Wait(2000); // settle pause

        Log("INFO", "Step 3/4: enable the target adapter.");
        await Wait(1000);

        Log("INFO", "Step 4/4: wait up to 30s for it to start.");
        if (Mode == SimulationMode.FailAndRollBack)
        {
            SetStatus(target, "Problem");
            await Wait(2500);
            Log("ERROR", "The target adapter did not start.");
            Log("WARN", "ROLLBACK: restoring the original adapter.");
            SetStatus(target, "Disabled");
            await Wait(1500);
            SetStatus(source, "Started");
            SetEnumerator(true);
            Log("WARN", "Rolled back.");
            return Exit(2);
        }

        SetStatus(target, "Started");
        await Wait(300);
        SetEnumerator(true);
        Log("INFO", $"SUCCESS: now on {AdapterCatalog.Location(target)}.");
        return Exit(0);
    }
}
