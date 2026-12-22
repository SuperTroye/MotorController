using System.Device.Gpio;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace MotorControllerApp;

/// <summary>
/// Controls two stepper motors — a linear axis and a synchronized rotary axis — in a single
/// step-generation thread, analogous to LinuxCNC's stepgen thread.
/// </summary>
/// <remarks>
/// <para>
/// The rotary axis is treated as if it were geared to the linear axis lead screw. Its position is
/// always calculated from the linear position, as <c>GearRatio × (RotarySPR / LinearSPR)</c> rotary
/// steps per linear step rounded to the nearest step. Rounding is never accumulated, so there is no
/// drift within a move, between moves, or after moving out and back.
/// </para>
/// <para>
/// <see cref="SpeedRamp"/> decides the delay of every linear step. Rotary pulses are fired within the
/// same step period, so the rotary axis inherits the linear axis's acceleration and deceleration.
/// </para>
/// <para>
/// Every motion stops at the limit switch it is moving towards; moving away from a triggered switch is
/// allowed. The rotary axis does not have limit switches because it rotates continuously.
/// </para>
/// </remarks>
public class SynchronizedDualAxisController : ISynchronizedDualAxisController
{
    /// <summary>Longest stopping distance, in linear steps, once a limit switch has triggered.</summary>
    internal const int MaxLimitDecelerationSteps = 300;

    // --- homing ---
    private const double HomingBackOffRpm = 50;
    private const double HomingApproachRpm = 20;
    private const double HomingMaxBackOffInches = 0.5;
    private const double HomingClearanceInches = 0.02;
    private static readonly TimeSpan HomingPause = TimeSpan.FromMilliseconds(100);

    // --- pulse timing ---
    private const double DirectionSetupMicroseconds = 20;
    private const double MinPulseMicroseconds = 2.5;
    private static readonly double TicksPerMicrosecond = Stopwatch.Frequency / 1_000_000.0;

    private readonly IGpioController _gpio;
    private readonly SynchronizedDualAxisConfig _config;
    private readonly ILogger<SynchronizedDualAxisController> _logger;

    private readonly SemaphoreSlim _motionLock = new(1, 1);
    private readonly CancellationTokenSource _disposeTokenSource = new();
    private volatile Motion? _currentMotion;
    private bool _disposed;
    private double _targetRpm;

    // Written only by the motion thread. The linear count is never reset, because the rotary position is
    // derived from it; ResetPositionAsync moves the zero point instead.
    private long _linearSteps;
    private long _rotarySteps;
    private long _linearZeroSteps;

    // Where the current gear ratio took effect. Used only while holding _motionLock.
    private double _rotaryStepsPerLinearStep;
    private long _gearLinearOrigin;
    private long _gearRotaryOrigin;

    private volatile bool _isMinLimitSwitchTriggered;
    private volatile bool _isMaxLimitSwitchTriggered;

    // -----------------------------------------------------------------------
    // Properties
    // -----------------------------------------------------------------------

    /// <inheritdoc/>
    public double CurrentPositionInches =>
        (Interlocked.Read(ref _linearSteps) - Interlocked.Read(ref _linearZeroSteps)) / LinearStepsPerInch;

    /// <inheritdoc/>
    public double CurrentRotaryPositionDegrees =>
        Interlocked.Read(ref _rotarySteps) * 360.0 / (int)_config.RotaryAxisConfig.StepsPerRevolution;

    /// <inheritdoc/>
    public bool IsMinLimitSwitchTriggered => _isMinLimitSwitchTriggered;

    /// <inheritdoc/>
    public bool IsMaxLimitSwitchTriggered => _isMaxLimitSwitchTriggered;

    /// <inheritdoc/>
    public event EventHandler? MinLimitSwitchTriggered;

    /// <inheritdoc/>
    public event EventHandler? MaxLimitSwitchTriggered;

    private double LinearStepsPerInch =>
        _config.LinearAxisConfig.LeadScrewThreadsPerInch * (int)_config.LinearAxisConfig.StepsPerRevolution;

    // -----------------------------------------------------------------------
    // Constructor
    // -----------------------------------------------------------------------

    /// <summary>
    /// Initializes a new instance of <see cref="SynchronizedDualAxisController"/>.
    /// </summary>
    /// <param name="gpio">GPIO controller (real or fake for development).</param>
    /// <param name="config">Synchronized dual-axis configuration.</param>
    /// <param name="logger">Logger instance.</param>
    public SynchronizedDualAxisController(
        IGpioController gpio,
        SynchronizedDualAxisConfig config,
        ILogger<SynchronizedDualAxisController> logger)
    {
        _gpio = gpio ?? throw new ArgumentNullException(nameof(gpio));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var lin = _config.LinearAxisConfig;
        var rot = _config.RotaryAxisConfig;

        _logger.LogInformation(
            "Initializing SynchronizedDualAxisController | " +
            "Linear: PulsePin={LP}, DirPin={LD}, EnablePin={LE}, MinLimit={Mn}, MaxLimit={Mx}, SPR={LSPR}, TPI={TPI}, Accel={Accel} | " +
            "Rotary: PulsePin={RP}, DirPin={RD}, EnablePin={RE}, SPR={RSPR} | GearRatio={GR}",
            lin.PulsePin, lin.DirectionPin, lin.EnablePin, lin.MinLimitSwitchPin, lin.MaxLimitSwitchPin,
            lin.StepsPerRevolution, lin.LeadScrewThreadsPerInch, lin.Acceleration,
            rot.PulsePin, rot.DirectionPin, rot.EnablePin, rot.StepsPerRevolution,
            _config.GearRatio);

        InitializePins();
    }

    // -----------------------------------------------------------------------
    // GPIO initialization
    // -----------------------------------------------------------------------

    private void InitializePins()
    {
        var lin = _config.LinearAxisConfig;
        var rot = _config.RotaryAxisConfig;

        // ---- linear axis ----
        CloseIfOpen(lin.PulsePin);
        CloseIfOpen(lin.DirectionPin);
        if (lin.EnablePin.HasValue) CloseIfOpen(lin.EnablePin.Value);
        CloseIfOpen(lin.MinLimitSwitchPin);
        CloseIfOpen(lin.MaxLimitSwitchPin);

        _gpio.OpenPin(lin.PulsePin, PinMode.Output);
        _gpio.OpenPin(lin.DirectionPin, PinMode.Output);

        if (lin.EnablePin.HasValue)
        {
            _gpio.OpenPin(lin.EnablePin.Value, PinMode.Output);
            _gpio.Write(lin.EnablePin.Value, PinValue.High); // Disabled by default
        }

        _gpio.OpenPin(lin.MinLimitSwitchPin, PinMode.Input);
        _gpio.OpenPin(lin.MaxLimitSwitchPin, PinMode.Input);

        _gpio.RegisterCallbackForPinValueChangedEvent(lin.MinLimitSwitchPin, PinEventTypes.Falling | PinEventTypes.Rising, OnMinLimitSwitchChanged);
        _gpio.RegisterCallbackForPinValueChangedEvent(lin.MaxLimitSwitchPin, PinEventTypes.Falling | PinEventTypes.Rising, OnMaxLimitSwitchChanged);

        _isMinLimitSwitchTriggered = _gpio.Read(lin.MinLimitSwitchPin) == PinValue.Low;
        _isMaxLimitSwitchTriggered = _gpio.Read(lin.MaxLimitSwitchPin) == PinValue.Low;

        // ---- rotary axis ----
        CloseIfOpen(rot.PulsePin);
        CloseIfOpen(rot.DirectionPin);
        if (rot.EnablePin.HasValue) CloseIfOpen(rot.EnablePin.Value);

        _gpio.OpenPin(rot.PulsePin, PinMode.Output);
        _gpio.OpenPin(rot.DirectionPin, PinMode.Output);

        if (rot.EnablePin.HasValue)
        {
            _gpio.OpenPin(rot.EnablePin.Value, PinMode.Output);
            _gpio.Write(rot.EnablePin.Value, PinValue.High); // Disabled by default
        }
    }

    private void CloseIfOpen(int pin)
    {
        if (_gpio.IsPinOpen(pin)) _gpio.ClosePin(pin);
    }

    // -----------------------------------------------------------------------
    // Limit switches
    // -----------------------------------------------------------------------

    private void OnMinLimitSwitchChanged(object sender, PinValueChangedEventArgs e)
    {
        _isMinLimitSwitchTriggered = e.ChangeType == PinEventTypes.Falling;
        _logger.LogInformation("Min limit switch {Status} (Pin {Pin})",
            _isMinLimitSwitchTriggered ? "triggered" : "released",
            _config.LinearAxisConfig.MinLimitSwitchPin);
        MinLimitSwitchTriggered?.Invoke(this, EventArgs.Empty);
    }

    private void OnMaxLimitSwitchChanged(object sender, PinValueChangedEventArgs e)
    {
        _isMaxLimitSwitchTriggered = e.ChangeType == PinEventTypes.Falling;
        _logger.LogInformation("Max limit switch {Status} (Pin {Pin})",
            _isMaxLimitSwitchTriggered ? "triggered" : "released",
            _config.LinearAxisConfig.MaxLimitSwitchPin);
        MaxLimitSwitchTriggered?.Invoke(this, EventArgs.Empty);
    }

    private bool IsLimitTriggeredAhead(bool forward) => forward ? _isMaxLimitSwitchTriggered : _isMinLimitSwitchTriggered;

    // -----------------------------------------------------------------------
    // Public API
    // -----------------------------------------------------------------------

    /// <inheritdoc/>
    public async Task MoveInchesAsync(double inches, double rpm, CancellationToken cancellationToken = default)
    {
        ThrowIfInvalidRpm(rpm);

        await RunMotionAsync(motion =>
        {
            var steps = InchesToSteps(inches);
            var end = RunSegment(motion, forward: steps >= 0, Math.Abs(steps), rpm, followTargetSpeed: true);

            if (end == SegmentEnd.LimitSwitch)
                _logger.LogWarning("Move of {Inches} in stopped by the {Limit} limit switch", inches, steps >= 0 ? "max" : "min");
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task RunToLimitSwitchAsync(LimitSwitch direction, double rpm, CancellationToken cancellationToken = default)
    {
        ThrowIfInvalidRpm(rpm);

        await RunMotionAsync(
            motion => RunSegment(motion, forward: direction == LimitSwitch.Max, steps: null, rpm, followTargetSpeed: true),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> HomeAsync(double rpm, CancellationToken cancellationToken = default)
    {
        ThrowIfInvalidRpm(rpm);

        var homed = false;
        await RunMotionAsync(motion => homed = Home(motion, rpm), cancellationToken).ConfigureAwait(false);
        return homed;
    }

    /// <inheritdoc/>
    public async Task StopAsync()
    {
        var motion = _currentMotion;
        if (motion is null) return;

        motion.StopRequested = true;
        await motion.Finished.ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void SetTargetSpeed(double rpm)
    {
        if (rpm <= 0)
        {
            _logger.LogWarning("SetTargetRpm called with invalid RPM value: {Rpm}", rpm);
            return;
        }

        Volatile.Write(ref _targetRpm, rpm);
        _logger.LogInformation("Target RPM updated to {Rpm}", rpm);
    }

    /// <inheritdoc/>
    public Task ResetPositionAsync()
    {
        Interlocked.Exchange(ref _linearZeroSteps, Interlocked.Read(ref _linearSteps));
        return Task.CompletedTask;
    }

    private static void ThrowIfInvalidRpm(double rpm)
    {
        if (!(rpm > 0))
            throw new ArgumentException("RPM must be greater than zero", nameof(rpm));
    }

    private long InchesToSteps(double inches) => (long)Math.Round(inches * LinearStepsPerInch, MidpointRounding.AwayFromZero);

    // -----------------------------------------------------------------------
    // Enable / direction helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// Sets both direction pins and gives the drivers time to register them before the first pulse.
    /// Note: the rotary direction is inverted relative to the linear direction.
    /// </summary>
    private void SetDirection(bool forward)
    {
        _gpio.Write(_config.LinearAxisConfig.DirectionPin, forward ? PinValue.Low : PinValue.High);
        _gpio.Write(_config.RotaryAxisConfig.DirectionPin, forward ? PinValue.High : PinValue.Low);
        SpinUntil(Stopwatch.GetTimestamp() + (long)(DirectionSetupMicroseconds * TicksPerMicrosecond));
    }

    private void SetMotorsEnabled(bool enabled)
    {
        var value = enabled ? PinValue.Low : PinValue.High;

        if (_config.LinearAxisConfig.EnablePin is { } linearPin)
            _gpio.Write(linearPin, value);

        if (_config.RotaryAxisConfig.EnablePin is { } rotaryPin)
            _gpio.Write(rotaryPin, value);
    }

    // -----------------------------------------------------------------------
    // Motion execution
    // -----------------------------------------------------------------------

    private enum SegmentEnd { Completed, Stopped, LimitSwitch, ConditionMet }

    /// <summary>One public motion call, which may consist of several segments.</summary>
    private sealed class Motion(CancellationToken cancellationToken)
    {
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public volatile bool StopRequested;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public Task Finished => _finished.Task;
        public void SetFinished() => _finished.TrySetResult();
    }

    /// <summary>
    /// Runs <paramref name="body"/> on a dedicated thread, one motion at a time, with the motors enabled.
    /// </summary>
    /// <remarks>
    /// The body busy-waits between pulses for the whole motion, so it must not occupy a thread pool thread.
    /// Awaits don't return to the caller's context, so that <see cref="Dispose"/> can wait on the UI thread.
    /// </remarks>
    private async Task RunMotionAsync(Action<Motion> body, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeTokenSource.Token);
        await _motionLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);

        var motion = new Motion(linkedCts.Token);
        try
        {
            _currentMotion = motion;

            var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    SetMotorsEnabled(true);
                    try
                    {
                        body(motion);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected when motion is cancelled
                    }
                    finally
                    {
                        SetMotorsEnabled(false);
                    }
                    result.SetResult();
                }
                catch (Exception ex)
                {
                    result.SetException(ex);
                }
            })
            {
                Name = "Step generator",
                IsBackground = true
            };
            thread.Start();

            await result.Task.ConfigureAwait(false);
        }
        finally
        {
            _currentMotion = null;
            _motionLock.Release();
            motion.SetFinished();
        }
    }

    /// <summary>
    /// Finds the min limit switch, backs off it, then approaches again at a low fixed speed, so that zero
    /// ends up in the same place whatever speed the switch was first hit at.
    /// </summary>
    /// <returns><c>false</c> if stopped before reaching home.</returns>
    private bool Home(Motion motion, double rpm)
    {
        if (RunSegment(motion, forward: false, steps: null, rpm, followTargetSpeed: true) == SegmentEnd.Stopped)
            return false;
        Pause(motion, HomingPause);

        var end = RunSegment(motion, forward: true, InchesToSteps(HomingMaxBackOffInches), HomingBackOffRpm,
            followTargetSpeed: false, until: () => !_isMinLimitSwitchTriggered);
        if (end == SegmentEnd.Stopped)
            return false;

        end = RunSegment(motion, forward: true, InchesToSteps(HomingClearanceInches), HomingBackOffRpm, followTargetSpeed: false);
        if (end == SegmentEnd.Stopped)
            return false;
        Pause(motion, HomingPause);

        if (_isMinLimitSwitchTriggered)
            throw new InvalidOperationException("The min limit switch did not release after backing off it. Position was not reset.");

        // Everything backed off, plus a margin. If the switch isn't found by then, something is wrong with it.
        end = RunSegment(motion, forward: false, InchesToSteps(HomingMaxBackOffInches + 2 * HomingClearanceInches), HomingApproachRpm,
            followTargetSpeed: false);
        if (end == SegmentEnd.Stopped)
            return false;
        if (end != SegmentEnd.LimitSwitch)
            throw new InvalidOperationException("The min limit switch was not found again after backing off it. Position was not reset.");

        Interlocked.Exchange(ref _linearZeroSteps, Interlocked.Read(ref _linearSteps));
        _logger.LogInformation("Homed to the min limit switch");
        return true;
    }

    private static void Pause(Motion motion, TimeSpan duration)
    {
        if (motion.CancellationToken.WaitHandle.WaitOne(duration))
            motion.CancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Moves both axes in one direction, from rest to rest.
    /// </summary>
    /// <param name="motion">The motion this segment belongs to.</param>
    /// <param name="forward">True towards the max limit switch, false towards the min.</param>
    /// <param name="steps">Number of linear steps, or null to run until something stops the motion.</param>
    /// <param name="rpm">Linear axis speed.</param>
    /// <param name="followTargetSpeed">Whether <see cref="SetTargetSpeed"/> can change the speed during the segment.</param>
    /// <param name="until">Optional condition that slows the segment to a stop once true.</param>
    private SegmentEnd RunSegment(Motion motion, bool forward, long? steps, double rpm, bool followTargetSpeed, Func<bool>? until = null)
    {
        if (motion.StopRequested)
            return SegmentEnd.Stopped;
        if (IsLimitTriggeredAhead(forward))
            return SegmentEnd.LimitSwitch;

        if (followTargetSpeed)
            Volatile.Write(ref _targetRpm, rpm);

        var lin = _config.LinearAxisConfig;
        var ramp = new SpeedRamp(lin.Acceleration);
        var targetDelay = RpmToDelay(rpm);
        var remaining = steps ?? long.MaxValue;
        var direction = forward ? 1 : -1;
        var end = SegmentEnd.Completed;

        UpdateGearing();
        SetDirection(forward);

        var linearSteps = _linearSteps;
        var rotarySteps = _rotarySteps;
        var stepStart = Stopwatch.GetTimestamp();

        while (true)
        {
            // Hard cancellation — emergency stop, without deceleration
            motion.CancellationToken.ThrowIfCancellationRequested();

            if (followTargetSpeed)
            {
                var latestRpm = Volatile.Read(ref _targetRpm);
                if (latestRpm != rpm)
                {
                    rpm = latestRpm;
                    targetDelay = RpmToDelay(rpm);
                    var stepsPerSecond = 1_000_000.0 / targetDelay;
                    _logger.LogInformation("Speed changed to {Rpm} RPM (decel steps: {Decel})",
                        rpm, (int)(stepsPerSecond * stepsPerSecond / (2.0 * lin.Acceleration)));
                }
            }

            // The limit switch takes priority, because its stopping distance is limited
            if (end != SegmentEnd.LimitSwitch && IsLimitTriggeredAhead(forward))
            {
                end = SegmentEnd.LimitSwitch;
                ramp.BeginStop(MaxLimitDecelerationSteps);
                _logger.LogInformation("Limit switch reached → decel for {Decel} steps.", ramp.StepsToStop);
            }
            else if (end == SegmentEnd.Completed && motion.StopRequested)
            {
                end = SegmentEnd.Stopped;
                ramp.BeginStop();
                _logger.LogInformation("Stop requested → decel for {Decel} steps.", ramp.StepsToStop);
            }
            else if (end == SegmentEnd.Completed && until is not null && until())
            {
                end = SegmentEnd.ConditionMet;
                ramp.BeginStop();
            }

            if (!ramp.TryGetNextDelay(targetDelay, remaining, out var delayMicroseconds))
                return end;

            linearSteps += direction;
            var rotaryTarget = RotaryStepsAt(linearSteps);
            FireStepPeriod(ref stepStart, delayMicroseconds, (int)Math.Abs(rotaryTarget - rotarySteps));
            rotarySteps = rotaryTarget;

            Interlocked.Exchange(ref _linearSteps, linearSteps);
            Interlocked.Exchange(ref _rotarySteps, rotarySteps);
            remaining--;
        }
    }

    private double RpmToDelay(double rpm) => 60_000_000.0 / (rpm * (int)_config.LinearAxisConfig.StepsPerRevolution);

    // -----------------------------------------------------------------------
    // Gearing
    // -----------------------------------------------------------------------

    /// <summary>Applies a changed gear ratio from the current position on, without moving the rotary axis.</summary>
    private void UpdateGearing()
    {
        var ratio = _config.GearRatio
            * (int)_config.RotaryAxisConfig.StepsPerRevolution
            / (int)_config.LinearAxisConfig.StepsPerRevolution;

        if (ratio == _rotaryStepsPerLinearStep) return;

        _rotaryStepsPerLinearStep = ratio;
        _gearLinearOrigin = _linearSteps;
        _gearRotaryOrigin = _rotarySteps;
    }

    /// <summary>The rotary position, to the nearest step, that belongs to a linear position.</summary>
    private long RotaryStepsAt(long linearSteps) =>
        _gearRotaryOrigin + (long)Math.Floor((linearSteps - _gearLinearOrigin) * _rotaryStepsPerLinearStep + 0.5);

    // -----------------------------------------------------------------------
    // Pulse generation
    // -----------------------------------------------------------------------

    /// <summary>
    /// Fires one linear pulse, then any rotary pulses spaced evenly over the rest of the step period.
    /// </summary>
    /// <param name="stepStart">When this step is due. Updated to when the next one is due.</param>
    /// <param name="periodMicroseconds">Length of the step.</param>
    /// <param name="rotaryPulses">Number of rotary pulses in this step.</param>
    private void FireStepPeriod(ref long stepStart, double periodMicroseconds, int rotaryPulses)
    {
        var period = (long)(periodMicroseconds * TicksPerMicrosecond);

        // Each step is timed from when it was due, so time spent between steps doesn't slow the motor down.
        // After a longer hiccup, catch up by at most 10% of a step: a burst of short steps could stall the motor.
        var start = Math.Max(stepStart, Stopwatch.GetTimestamp() - period / 10);
        var slot = period / (rotaryPulses + 1);

        FirePulse(_config.LinearAxisConfig.PulsePin, start + slot / 2);

        for (var i = 1; i <= rotaryPulses; i++)
        {
            SpinUntil(start + slot * i);
            FirePulse(_config.RotaryAxisConfig.PulsePin, start + slot * i + slot / 2);
        }

        stepStart = start + period;
        SpinUntil(stepStart);
    }

    /// <summary>Drives a pin high now and low at <paramref name="lowAt"/>, or later if the pulse would be too short.</summary>
    private void FirePulse(int pin, long lowAt)
    {
        _gpio.Write(pin, PinValue.High);
        SpinUntil(Math.Max(lowAt, Stopwatch.GetTimestamp() + (long)(MinPulseMicroseconds * TicksPerMicrosecond)));
        _gpio.Write(pin, PinValue.Low);
    }

    /// <summary>Busy-waits until the given <see cref="Stopwatch"/> timestamp.</summary>
    private static void SpinUntil(long timestamp)
    {
        while (Stopwatch.GetTimestamp() < timestamp) { }
    }

    // -----------------------------------------------------------------------
    // Dispose
    // -----------------------------------------------------------------------

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Let the motion thread finish its current pulse before the pins go away
        _disposeTokenSource.Cancel();
        if (_currentMotion is { } motion && !motion.Finished.Wait(TimeSpan.FromSeconds(2)))
            _logger.LogWarning("Motion did not stop in time while disposing");

        _gpio.Dispose();
    }
}
