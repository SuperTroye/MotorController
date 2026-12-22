using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MotorControllerApp;
using UI.Widgets;

namespace UI;

public partial class MainWindow : Window
{
    private readonly ISynchronizedDualAxisController _motorController = null!;
    private readonly SynchronizedDualAxisConfig _config = null!;
    private readonly DispatcherTimer _displayTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private CancellationTokenSource? _moveCts;

    private double CurrentRpm => SpeedSlider.Value;

    // Used by the XAML previewer
    public MainWindow() => InitializeComponent();

    public MainWindow(ISynchronizedDualAxisController motorController, SynchronizedDualAxisConfig config) : this()
    {
        _motorController = motorController;
        _config = config;

        GearRatioEntry.Text = _config.GearRatio.ToString("G");

        SpeedSlider.ValueChanged += OnSpeedChanged;

        // Tunnel so the keypad opens before the text box handles the press itself
        PositionEntry.AddHandler(PointerPressedEvent, OnPositionEntryPressed, RoutingStrategies.Tunnel);
        GearRatioEntry.AddHandler(PointerPressedEvent, OnGearRatioEntryPressed, RoutingStrategies.Tunnel);

        _motorController.MinLimitSwitchTriggered += OnLimitSwitchChanged;
        _motorController.MaxLimitSwitchTriggered += OnLimitSwitchChanged;
        UpdateLimitIndicators();

        _displayTimer.Tick += (_, _) => UpdateDisplay();
        _displayTimer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        _displayTimer.Stop();

        if (_motorController is not null)
        {
            _motorController.MinLimitSwitchTriggered -= OnLimitSwitchChanged;
            _motorController.MaxLimitSwitchTriggered -= OnLimitSwitchChanged;
        }

        base.OnClosed(e);
    }

    // ============================
    // Status display
    // ============================

    // Raised on a GPIO callback thread
    private void OnLimitSwitchChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(UpdateLimitIndicators);

    private void UpdateLimitIndicators()
    {
        MinLimitIndicator.Classes.Set("triggered", _motorController.IsMinLimitSwitchTriggered);
        MaxLimitIndicator.Classes.Set("triggered", _motorController.IsMaxLimitSwitchTriggered);
    }

    private void UpdateDisplay()
    {
        PositionLabel.Text = $"{_motorController.CurrentPositionInches:F2} in";
        // Speed display would be updated during actual motion
    }

    // ============================
    // Speed
    // ============================

    private void OnSpeedChanged(object? sender, EventArgs e)
    {
        SpeedValueLabel.Text = $"{CurrentRpm:F0}";

        // Update motor speed in real-time (works whether motor is moving or not)
        try
        {
            _motorController.SetTargetSpeed(CurrentRpm);
        }
        catch (Exception ex)
        {
            // Log error but don't interrupt slider interaction
            Console.WriteLine($"Error setting target RPM: {ex.Message}");
        }
    }

    // The slider keeps the value within its Minimum and Maximum
    private void OnIncrementSpeedClicked(object? sender, RoutedEventArgs e) => SpeedSlider.Value += 1;

    private void OnDecrementSpeedClicked(object? sender, RoutedEventArgs e) => SpeedSlider.Value -= 1;

    // ============================
    // Motion
    // ============================

    private async void OnMinLimitButtonClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            _moveCts?.Cancel();
            _moveCts = new CancellationTokenSource();

            SetButtonsEnabled(false);
            // Sets the position to zero at the switch, unless stopped before that
            await _motorController.HomeAsync(CurrentRpm, _moveCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Movement was cancelled - don't reset position
        }
        catch (Exception ex)
        {
            ShowError($"Error moving to min limit: {ex.Message}");
        }
        finally
        {
            SetButtonsEnabled(true);
        }
    }

    private async void OnMaxLimitButtonClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            _moveCts?.Cancel();
            _moveCts = new CancellationTokenSource();

            SetButtonsEnabled(false);
            await _motorController.RunToLimitSwitchAsync(LimitSwitch.Max, CurrentRpm, _moveCts.Token);
        }
        catch (Exception ex)
        {
            ShowError($"Error moving to max limit: {ex.Message}");
        }
        finally
        {
            SetButtonsEnabled(true);
        }
    }

    private async void OnMoveButtonClicked(object? sender, RoutedEventArgs e)
    {
        if (!double.TryParse(PositionEntry.Text, out var targetPosition))
        {
            ShowError("Invalid position value. Please enter a valid number.");
            return;
        }

        var distance = targetPosition - _motorController.CurrentPositionInches;

        try
        {
            _moveCts?.Cancel();
            _moveCts = new CancellationTokenSource();

            SetButtonsEnabled(false);
            SpeedLabel.Text = $"{CurrentRpm:F0} RPM";
            await _motorController.MoveInchesAsync(distance, CurrentRpm, _moveCts.Token);
            SpeedLabel.Text = "0 RPM";

            ShowErrorIfStoppedByLimitSwitch(targetPosition);
        }
        catch (Exception ex)
        {
            ShowError($"Error moving to position: {ex.Message}");
        }
        finally
        {
            SetButtonsEnabled(true);
        }
    }

    private void ShowErrorIfStoppedByLimitSwitch(double targetPosition)
    {
        // Ignores a few steps' difference: position 0 is right at the min switch
        var remaining = targetPosition - _motorController.CurrentPositionInches;
        if (remaining > 0.01 && _motorController.IsMaxLimitSwitchTriggered)
            ShowError("The max limit switch is triggered. The position was not reached.");
        else if (remaining < -0.01 && _motorController.IsMinLimitSwitchTriggered)
            ShowError("The min limit switch is triggered. The position was not reached.");
    }

    private async void OnStopButtonClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            // Don't cancel the token - just call StopAsync to trigger graceful deceleration
            await _motorController.StopAsync();
            SpeedLabel.Text = "0 RPM";
        }
        catch (Exception ex)
        {
            ShowError($"Error stopping motor: {ex.Message}");
        }
    }

    private void SetButtonsEnabled(bool enabled)
    {
        MoveButton.IsEnabled = enabled;
        MinLimitButton.IsEnabled = enabled;
        MaxLimitButton.IsEnabled = enabled;
    }

    // ============================
    // Keypad entry
    // ============================

    private async void OnPositionEntryPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;

        var value = await KeypadDialog.ShowAsync(this, "Position (inches)", PositionEntry.Text);
        if (value is not null)
            PositionEntry.Text = value;
    }

    private async void OnGearRatioEntryPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;

        var value = await KeypadDialog.ShowAsync(this, "Gear Ratio", GearRatioEntry.Text, minValue: 0.01);
        if (value is not null)
        {
            GearRatioEntry.Text = value;
            _config.GearRatio = double.Parse(value);
        }
    }

    private void ShowError(string message) => _ = new ErrorDialog(message).ShowDialog(this);
}
