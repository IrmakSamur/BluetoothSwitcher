using System.Runtime.InteropServices;
using BluetoothSwitcher.Core;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;

namespace BluetoothSwitcher.App;

public sealed partial class MainWindow : Window
{
    private const double WidthDip = 440;

    private readonly AppOptions _options;
    private readonly IDeviceStateReader _reader;
    private readonly SwitchOrchestrator _orchestrator;

    private bool _busy;
    private bool _refreshing;
    private bool _autoStarted;
    private bool _resultPinned;   // a switch result is showing; a refresh must not replace it
    private string _recoveryCommands = string.Empty;
    private AdapterRole? _restartRole;   // adapter offered for restart in the current message

    public MainWindow(AppOptions options)
    {
        _options = options;
        InitializeComponent();

        if (options.Demo)
        {
            // Simulated adapters: no real device is read or changed.
            var simulated = new SimulatedHardware { Mode = options.DemoMode };
            _reader = simulated;
            _orchestrator = new SwitchOrchestrator(simulated, simulated, simulated);
            DemoBadge.Visibility = Visibility.Visible;
        }
        else
        {
            _reader = new PnpUtilStateReader();
            var policy = Engine.Policy(allowUnprotected: options.Dev);
            // HandleBlockerProbe: before asking for elevation, check whether Steam is holding a
            // controller on the active adapter. If so, the switch is not attempted at all.
            _orchestrator = new SwitchOrchestrator(_reader,
                new ElevatedScriptRunner(Engine.ScriptPath, ElevatedScriptRunner.DefaultLogDirectory) { Policy = policy },
                new HandleBlockerProbe());

            // The same check runs again right before every switch; this one only
            // tells the user up front.
            var verdict = EngineGuard.Check(Engine.ScriptPath, policy);
            if (!verdict.IsOk)
            {
                HintIcon.Glyph = "";
                HintText.Text = verdict.Result == EngineCheck.Unprotected
                    ? "Switching is disabled: not installed in a protected folder"
                    : "Switching is disabled: the switch script could not be verified";
                ToolTipService.SetToolTip(HintPanel, verdict.Message);
            }
            if (options.Dev)
            {
                DemoBadgeText.Text = "Dev";
                DemoBadge.Visibility = Visibility.Visible;
            }
        }

        ConfigureWindow();
        Root.SizeChanged += (_, _) => FitHeightToContent();
        Root.Loaded += async (_, _) =>
        {
            FitHeightToContent();
            RefreshSetup();
            _setupTimer.Interval = TimeSpan.FromSeconds(3);
            _setupTimer.Tick += (_, _) => RefreshSetup();
            _setupTimer.Start();
            await RefreshAsync();
            if (_options.DemoAutoTarget is { } target && !_autoStarted)
            {
                _autoStarted = true;
                await SwitchToAsync(target);
            }
        };
        Activated += async (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
            {
                RefreshSetup();
                await RefreshAsync();
            }
        };
    }

    // ------------------------------------------------------------ setup section (read-only)

    private readonly DispatcherTimer _setupTimer = new();
    private BluetoothSnapshot? _lastSnapshot;
    private string _setupShown = string.Empty;

    /// <summary>Fills the Setup section: displays, sound output, Game Mode, Auto HDR and the controller.</summary>
    private void RefreshSetup()
    {
        IReadOnlyList<DisplayState> displays;
        string? thisScreen;
        try
        {
            displays = DisplayReader.ReadActive();
            thisScreen = DisplayReader.MonitorOfWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ExternalException)
        {
            displays = [];
            thisScreen = null;
        }

        // Sound, Game Mode, Auto HDR and the controller: each read-only and allowed to fail on its own.
        string? sound = null; bool? gameMode = null, autoHdr = null;
        IReadOnlyList<BluetoothPeripheral> peripherals = [];
        try { sound = SetupInfo.DefaultSoundOutput(); } catch (Exception ex) when (ex is ExternalException or InvalidCastException) { }
        gameMode = SetupInfo.GameModeEnabled();
        autoHdr = SetupInfo.AutoHdrEnabled();
        if (_lastSnapshot?.Running is { } running && _lastSnapshot.Get(running) is { } activeAdapter)
            peripherals = DevNode.PairedDevices(activeAdapter.InstanceId);

        // Rebuild only when something changed, so the window does not flicker every 3 s.
        var key = string.Join("|", displays.Select(d => $"{d.GdiName}/{d.Name}/{d.Resolution}/{d.Refresh}/{d.Hdr}/{d.BitsPerColor}")) +
                  "#" + thisScreen + "#" + sound + "#" + gameMode + "#" + autoHdr + "#" +
                  string.Join("|", peripherals.Select(p => $"{p.Name}/{p.Connected}"));
        if (key == _setupShown)
            return;
        _setupShown = key;

        SetupList.Children.Clear();
        if (displays.Count == 0)
        {
            SetupList.Children.Add(new TextBlock { Text = "No display information available.", Style = Caption() });
            return;
        }

        var several = displays.Count > 1;
        foreach (var d in displays)
        {
            var mark = several && string.Equals(d.GdiName, thisScreen, StringComparison.OrdinalIgnoreCase) ? "  ·  this screen" : string.Empty;
            var row = new StackPanel { Spacing = 2 };
            row.Children.Add(new TextBlock
            {
                Text = d.Name + mark,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap,
            });
            row.Children.Add(new TextBlock
            {
                Text = string.Join("   ·   ", new[] { d.Resolution, d.Refresh, d.HdrText, d.BitDepthText }.Where(s => s.Length > 0)),
                Foreground = ThemeBrush("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
            SetupList.Children.Add(row);
        }

        // Label / value rows for the rest of the setup.
        static string OnOff(bool? value) => value switch { true => "On", false => "Off", null => "Unknown" };
        var controller = peripherals.Count == 0
            ? (_lastSnapshot?.Running is null ? "Bluetooth is off" : "No device paired with this adapter")
            : string.Join(", ", peripherals.Select(p => $"{ShortDeviceName(p.Name)} · {(p.Connected ? "connected" : "not connected")}"));
        var rows = new (string Label, string Value)[]
        {
            ("Sound", sound ?? "Unknown"),
            ("Game Mode", OnOff(gameMode)),
            ("Auto HDR", OnOff(autoHdr)),
            ("Controller", controller),
        };
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 4, Margin = new Thickness(0, 4, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = rows[i].Label, Foreground = ThemeBrush("TextFillColorSecondaryBrush") };
            var value = new TextBlock { Text = rows[i].Value, TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(label, i);
            Grid.SetRow(value, i);
            Grid.SetColumn(value, 1);
            grid.Children.Add(label);
            grid.Children.Add(value);
        }
        SetupList.Children.Add(grid);

        static Style Caption() => (Style)Application.Current.Resources["CaptionTextBlockStyle"];

        // "DualSense Edge Wireless Controller" becomes "DualSense Edge".
        static string ShortDeviceName(string name) =>
            name.EndsWith(" Wireless Controller", StringComparison.OrdinalIgnoreCase) ? name[..^" Wireless Controller".Length] : name;
    }

    // ------------------------------------------------------------ window chrome

    private void ConfigureWindow()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        // Taskbar and Alt+Tab icon. A missing file must not stop the app from starting.
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(icon))
            AppWindow.SetIcon(icon);

        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = Colors.White;
        titleBar.ButtonInactiveForegroundColor = Colors.Gray;
        titleBar.ButtonHoverForegroundColor = Colors.White;
        titleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF);
        titleBar.ButtonPressedForegroundColor = Colors.White;
        titleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF);

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
        }

        // A switch must never be abandoned half way, so the window cannot close during one.
        AppWindow.Closing += (_, args) =>
        {
            if (_busy)
            {
                args.Cancel = true;
                ProgressText.Text = "Please wait: a switch is in progress and cannot be interrupted.";
            }
        };

        var scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        var size = new SizeInt32((int)Math.Round(WidthDip * scale), (int)Math.Round(300 * scale));
        AppWindow.ResizeClient(size);

        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        AppWindow.Move(new PointInt32(
            area.X + (area.Width - AppWindow.Size.Width) / 2,
            area.Y + (area.Height - AppWindow.Size.Height) / 3));
    }

    /// <summary>Keeps the window exactly as tall as its content.</summary>
    private void FitHeightToContent()
    {
        if (Root.XamlRoot is null || Root.ActualHeight <= 0)
            return;
        // Compare the area XAML actually has with what the content needs, and move the
        // outer window edge by the difference. This is independent of how much of the
        // window the system counts as title bar.
        var scale = Root.XamlRoot.RasterizationScale;
        var surplus = (int)Math.Floor((Root.XamlRoot.Size.Height - Root.ActualHeight) * scale);
        if (surplus != 0)
            AppWindow.Resize(new SizeInt32(AppWindow.Size.Width, AppWindow.Size.Height - surplus));
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    // ------------------------------------------------------------ state display (read-only)

    private async Task RefreshAsync()
    {
        if (_busy || _refreshing)
            return;
        _refreshing = true;
        try
        {
            var snapshot = await _reader.ReadAsync();
            ShowSnapshot(snapshot);
            if (!_resultPinned)
                ShowStateProblem(snapshot);
        }
        catch (Exception ex)
        {
            ShowUnreadable(ex.Message);
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void ShowSnapshot(BluetoothSnapshot snapshot)
    {
        _lastSnapshot = snapshot;
        RefreshSetup();   // the controller row depends on which adapter is active

        // In a restart-pending state an adapter is still running; show which one, but
        // never present the state as healthy.
        var active = snapshot.Condition == BluetoothCondition.RestartPending ? snapshot.Running : snapshot.Active;
        (CurrentText.Text, StateIcon.Glyph, var healthy) = snapshot.Condition switch
        {
            BluetoothCondition.RestartPending => ("Restart required", "", false),
            BluetoothCondition.Clean => ($"Current: {AdapterCatalog.Location(active!.Value)}", "", true),
            BluetoothCondition.BothDisabled => ("Bluetooth is off", "", false),
            BluetoothCondition.AdapterMissing => ("Adapter not found", "", false),
            BluetoothCondition.AdapterFailedToStart => ($"{snapshot.FailedAdapter!.Location} didn't start", "", false),
            _ => ("State unclear", "", false),
        };
        StateIcon.Foreground = ThemeBrush(healthy ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");
        StateIcon.Visibility = Visibility.Visible;

        ShowCard(UpstairsCard, UpstairsSub, snapshot.Internal, active == AdapterRole.Internal);
        ShowCard(DownstairsCard, DownstairsSub, snapshot.External, active == AdapterRole.External);
    }

    private void ShowCard(Button card, TextBlock subtitle, AdapterState? adapter, bool isActive)
    {
        if (isActive)
        {
            var flagged = adapter is { NeedsRestart: true };
            var brush = ThemeBrush(flagged ? "SystemFillColorCautionBrush" : "SystemFillColorSuccessBrush");
            subtitle.Text = flagged ? "Active until restart" : "Active";
            subtitle.Foreground = brush;
            card.BorderBrush = brush;
            card.BorderThickness = new Thickness(2);
        }
        else
        {
            var failed = adapter is { IsDisabled: false, IsStarted: false };
            subtitle.Text = adapter is null ? "Not connected"
                : failed ? "Didn't start"
                : ShortName(adapter.Name);
            subtitle.Foreground = ThemeBrush(failed ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");
            card.ClearValue(Control.BorderBrushProperty);
            card.BorderThickness = new Thickness(1);
        }
        card.IsEnabled = !_busy;
    }

    /// <summary>"MediaTek Bluetooth Adapter" becomes "MediaTek".</summary>
    private static string ShortName(string description)
    {
        var first = description.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return string.IsNullOrEmpty(first) ? "Adapter" : first;
    }

    private void ShowStateProblem(BluetoothSnapshot snapshot)
    {
        if (snapshot.Condition == BluetoothCondition.Clean)
        {
            ResultBar.IsOpen = false;
            HintPanel.Visibility = Visibility.Visible;
            return;
        }

        if (snapshot.Condition == BluetoothCondition.RestartPending)
        {
            ShowBar(InfoBarSeverity.Warning, "Restart required",
                SwitchOrchestrator.DescribeRestartPending(snapshot), [], closable: false);
            return;
        }

        if (snapshot.FailedAdapter is { } failed)
        {
            var advice = failed.Role == AdapterRole.External
                ? "If restarting doesn't help, unplug the dongle and plug it back into the same USB port."
                : "If restarting doesn't help, restart Windows.";
            ShowBar(InfoBarSeverity.Warning, $"{failed.Location} didn't start",
                $"{failed.Location} ({ShortName(failed.Name)}) is switched on, but Windows could not start it, so Bluetooth is off. " +
                $"This has happened after a cold boot. Restart it to fix it; Windows will ask for permission. {advice}",
                [], closable: false, restart: failed.Role);
            return;
        }

        var title = snapshot.Condition switch
        {
            BluetoothCondition.BothDisabled => "Both adapters are disabled",
            BluetoothCondition.BothEnabled => "Both adapters are enabled",
            BluetoothCondition.AdapterMissing => "An adapter is missing",
            // Unclear now only means: the adapter has started but the Bluetooth stack is not up yet.
            _ => "Bluetooth is still starting",
        };
        ShowBar(InfoBarSeverity.Warning, title, snapshot.Describe() + ".", [], closable: false);
    }

    private void ShowUnreadable(string message)
    {
        CurrentText.Text = "State unknown";
        StateIcon.Glyph = "";
        StateIcon.Foreground = ThemeBrush("SystemFillColorCautionBrush");
        StateIcon.Visibility = Visibility.Visible;
        if (!_resultPinned)
            ShowBar(InfoBarSeverity.Error, "Could not read the adapters", message, [], closable: false);
    }

    // ------------------------------------------------------------ switching

    private async void OnUpstairsClick(object sender, RoutedEventArgs e) => await SwitchToAsync(AdapterRole.Internal);

    private async void OnDownstairsClick(object sender, RoutedEventArgs e) => await SwitchToAsync(AdapterRole.External);

    private async void OnRestartClick(object sender, RoutedEventArgs e)
    {
        if (_restartRole is { } role)
            await RunAsync(progress => _orchestrator.RestartAsync(role, progress));
    }

    private Task SwitchToAsync(AdapterRole target) =>
        RunAsync(progress => _orchestrator.SwitchAsync(target, progress));

    private async Task RunAsync(Func<IProgress<SwitchProgress>, Task<SwitchResult>> operation)
    {
        if (_busy)
            return;
        SetBusy(true);
        try
        {
            // Progress arrives on a background thread; marshal it to the UI thread.
            var progress = new DispatcherProgress(DispatcherQueue, ShowProgress);
            var result = await Task.Run(() => operation(progress));

            if (result.Snapshot is not null)
                ShowSnapshot(result.Snapshot);
            ShowResult(result);
        }
        catch (Exception ex)
        {
            // Never leave the user guessing: say what is known and re-read the hardware.
            _resultPinned = true;
            ShowBar(InfoBarSeverity.Error, "Unexpected error", ex.Message, [], closable: true);
        }
        finally
        {
            SetBusy(false);
            await RefreshAsync();
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UpstairsCard.IsEnabled = !busy;
        DownstairsCard.IsEnabled = !busy;
        ProgressPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy)
        {
            _resultPinned = false;
            ResultBar.IsOpen = false;
            HintPanel.Visibility = Visibility.Collapsed;
            Progress.ShowError = false;
            Progress.IsIndeterminate = false;
            Progress.Value = 0;
            ProgressText.Text = "Checking adapters";
        }
    }

    private void ShowProgress(SwitchProgress update)
    {
        ProgressText.Text = update.Message;
        switch (update.Phase)
        {
            case SwitchPhase.WaitingForApproval:
                Progress.IsIndeterminate = true;
                break;
            case SwitchPhase.RollingBack:
                Progress.IsIndeterminate = true;
                Progress.ShowError = true;
                break;
            default:
                Progress.IsIndeterminate = false;
                AnimateProgressTo(update.Phase switch
                {
                    SwitchPhase.Checking => 5,
                    SwitchPhase.Starting => 15,
                    SwitchPhase.DisablingCurrent => 30,
                    SwitchPhase.WaitingForStop => 50,
                    SwitchPhase.EnablingTarget => 68,
                    SwitchPhase.WaitingForStart => 85,
                    SwitchPhase.Verifying => 96,
                    _ => Progress.Value,
                });
                break;
        }
    }

    private void AnimateProgressTo(double value)
    {
        var animation = new DoubleAnimation
        {
            To = value,
            Duration = new Duration(TimeSpan.FromMilliseconds(450)),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(animation, Progress);
        Storyboard.SetTargetProperty(animation, "Value");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        storyboard.Begin();
    }

    private void ShowResult(SwitchResult result)
    {
        var severity = result.Kind switch
        {
            SwitchResultKind.Switched or SwitchResultKind.AlreadyActive or SwitchResultKind.Restarted => InfoBarSeverity.Success,
            SwitchResultKind.Cancelled => InfoBarSeverity.Informational,
            SwitchResultKind.StillOnOriginal or SwitchResultKind.Refused or SwitchResultKind.RestartRequired
                or SwitchResultKind.BlockedByProgram => InfoBarSeverity.Warning,
            _ => InfoBarSeverity.Error,
        };
        _resultPinned = true;
        ShowBar(severity, result.Title, result.Detail, result.RecoveryCommands, closable: true,
            restart: result.Snapshot?.FailedAdapter?.Role);
    }

    private void ShowBar(InfoBarSeverity severity, string title, string message, IReadOnlyList<string> commands, bool closable,
        AdapterRole? restart = null)
    {
        _restartRole = restart;
        RestartButton.Content = restart is { } r ? $"Restart {AdapterCatalog.Location(r)}" : string.Empty;
        RestartButton.Visibility = restart is null ? Visibility.Collapsed : Visibility.Visible;
        HintPanel.Visibility = Visibility.Collapsed;
        ResultBar.Severity = severity;
        ResultBar.Title = title;
        ResultBar.Message = string.Empty;
        ResultText.Text = message;
        ResultText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        ResultBar.IsClosable = closable;
        _recoveryCommands = string.Join(Environment.NewLine, commands);
        RecoveryText.Text = _recoveryCommands;
        RecoveryPanel.Visibility = commands.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultBar.IsOpen = true;
    }

    private async void OnResultClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        _resultPinned = false;
        HintPanel.Visibility = Visibility.Visible;
        await RefreshAsync();
    }

    private void OnCopyRecovery(object sender, RoutedEventArgs e)
    {
        var package = new DataPackage();
        package.SetText(_recoveryCommands);
        Clipboard.SetContent(package);
    }

    private static Brush ThemeBrush(string key) => (Brush)Application.Current.Resources[key];

    private sealed class DispatcherProgress(
        Microsoft.UI.Dispatching.DispatcherQueue queue, Action<SwitchProgress> handler) : IProgress<SwitchProgress>
    {
        public void Report(SwitchProgress value) => queue.TryEnqueue(() => handler(value));
    }
}
