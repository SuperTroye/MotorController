using System.Device.Gpio;
using Microsoft.Extensions.Logging.Abstractions;
using MotorControllerApp;
using Xunit;

namespace MotorController.Tests;

/// <summary>
/// Runs the controller against a simulated machine: a carriage that moves with the pulses and presses the
/// limit switches at set positions.
/// </summary>
public class MotionTests
{
    private const double StepsPerInch = 2000; // 5 TPI × 400 steps/rev

    private readonly SynchronizedDualAxisConfig _config = new() { GearRatio = 0.4 };

    private SynchronizedDualAxisController CreateController(SimulatedMachine machine) =>
        new(machine, _config, NullLogger<SynchronizedDualAxisController>.Instance);

    // -----------------------------------------------------------------------
    // Limit switches
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task Move_StopsAtTheLimitSwitchAhead(int direction)
    {
        var machine = new SimulatedMachine(_config, minSwitchAt: -400, maxSwitchAt: 400);
        using var controller = CreateController(machine);

        await controller.MoveInchesAsync(direction * 2, 350, TestContext.Current.CancellationToken);

        Assert.InRange(Math.Abs(machine.LinearPosition), 400, 400 + SynchronizedDualAxisController.MaxLimitDecelerationSteps);
        Assert.Equal(machine.LinearPosition / StepsPerInch, controller.CurrentPositionInches, 6);
    }

    [Fact]
    public async Task Move_TowardsATriggeredSwitch_DoesNotMove()
    {
        var machine = new SimulatedMachine(_config, maxSwitchAt: 0);
        using var controller = CreateController(machine);

        await controller.MoveInchesAsync(0.1, 350, TestContext.Current.CancellationToken);

        Assert.Equal(0, machine.LinearPulses);
    }

    [Fact]
    public async Task Move_AwayFromATriggeredSwitch_CompletesNormally()
    {
        var machine = new SimulatedMachine(_config, minSwitchAt: 0);
        using var controller = CreateController(machine);

        await controller.MoveInchesAsync(0.1, 350, TestContext.Current.CancellationToken);

        Assert.Equal(200, machine.LinearPosition);
    }

    [Theory]
    [InlineData(LimitSwitch.Min)]
    [InlineData(LimitSwitch.Max)]
    public async Task RunToLimit_WhenAlreadyOnTheSwitch_DoesNotMove(LimitSwitch limit)
    {
        var machine = new SimulatedMachine(_config, minSwitchAt: 0, maxSwitchAt: 0);
        using var controller = CreateController(machine);

        await controller.RunToLimitSwitchAsync(limit, 350, TestContext.Current.CancellationToken);

        Assert.Equal(0, machine.LinearPulses);
    }

    [Fact]
    public async Task RunToLimit_WhenSwitchTriggersWhileAccelerating_StopsAtOnce()
    {
        var machine = new SimulatedMachine(_config, maxSwitchAt: 50); // reaching 350 RPM takes over 500 steps
        using var controller = CreateController(machine);

        await controller.RunToLimitSwitchAsync(LimitSwitch.Max, 350, TestContext.Current.CancellationToken);

        Assert.InRange(machine.LinearPosition, 50, 100);
    }

    // -----------------------------------------------------------------------
    // Speed changes
    // -----------------------------------------------------------------------

    [Fact]
    public async Task SpeedChangesDuringAMove_DoNotAffectTheDistance()
    {
        var machine = new SimulatedMachine(_config);
        using var controller = CreateController(machine);
        machine.AfterLinearPulse = pulse =>
        {
            if (pulse == 200) controller.SetTargetSpeed(350);
            if (pulse == 600) controller.SetTargetSpeed(100);
            if (pulse == 990) controller.SetTargetSpeed(300);
        };

        await controller.MoveInchesAsync(0.5, 100, TestContext.Current.CancellationToken);

        Assert.Equal(1000, machine.LinearPosition);
    }

    // -----------------------------------------------------------------------
    // Accuracy
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData(0.09, 180)] // 179.99999999999997 before rounding
    [InlineData(-0.09, -180)]
    [InlineData(0.36, 720)]
    public async Task Move_RoundsToTheNearestStep(double inches, int expectedSteps)
    {
        var machine = new SimulatedMachine(_config);
        using var controller = CreateController(machine);

        await controller.MoveInchesAsync(inches, 350, TestContext.Current.CancellationToken);

        Assert.Equal(expectedSteps, machine.LinearPosition);
    }

    [Fact]
    public async Task RotaryAxis_DoesNotDriftOverManyMoves()
    {
        var machine = new SimulatedMachine(_config);
        using var controller = CreateController(machine);

        for (var i = 0; i < 50; i++)
            await controller.MoveInchesAsync(0.0061, 350, TestContext.Current.CancellationToken); // 12 steps → 4.8 rotary steps

        Assert.Equal(600, machine.LinearPosition);
        Assert.Equal(-240, machine.RotaryPosition); // the rotary direction is inverted
        Assert.Equal(240 * 0.9, controller.CurrentRotaryPositionDegrees, 6);
    }

    [Fact]
    public async Task RotaryAxis_ReturnsToTheSameAngle_AfterMovingOutAndBack()
    {
        _config.GearRatio = 0.37;
        var machine = new SimulatedMachine(_config);
        using var controller = CreateController(machine);

        await controller.MoveInchesAsync(0.0405, 350, TestContext.Current.CancellationToken);
        Assert.NotEqual(0, machine.RotaryPosition);
        await controller.MoveInchesAsync(-0.0205, 350, TestContext.Current.CancellationToken);
        await controller.ResetPositionAsync(); // moves the zero point only
        await controller.MoveInchesAsync(-0.02, 350, TestContext.Current.CancellationToken);

        Assert.Equal(0, machine.LinearPosition);
        Assert.Equal(0, machine.RotaryPosition);
    }

    [Fact]
    public async Task ChangingTheGearRatio_AppliesFromTheCurrentPosition()
    {
        var machine = new SimulatedMachine(_config);
        using var controller = CreateController(machine);

        await controller.MoveInchesAsync(0.1, 350, TestContext.Current.CancellationToken); // 200 × 0.4 = 80
        _config.GearRatio = 2;
        await controller.MoveInchesAsync(0.1, 350, TestContext.Current.CancellationToken); // 200 × 2 = 400

        Assert.Equal(-480, machine.RotaryPosition);
    }

    // -----------------------------------------------------------------------
    // Homing
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Home_PutsZeroInTheSamePlace_WhateverTheSpeed()
    {
        var zeros = new List<long>();
        foreach (var rpm in new[] { 50.0, 150, 350 })
        {
            var machine = new SimulatedMachine(_config, minSwitchAt: -600, switchHysteresis: 20);
            using var controller = CreateController(machine);

            Assert.True(await controller.HomeAsync(rpm, TestContext.Current.CancellationToken));

            Assert.Equal(0.0, controller.CurrentPositionInches);
            zeros.Add(machine.LinearPosition);
        }

        Assert.All(zeros, zero => Assert.Equal(zeros[0], zero));
        Assert.InRange(zeros[0], -605, -600);
    }

    [Fact]
    public async Task Home_WhenAlreadyOnTheSwitch_StillWorks()
    {
        var machine = new SimulatedMachine(_config, minSwitchAt: 100, switchHysteresis: 20);
        using var controller = CreateController(machine);

        Assert.True(await controller.HomeAsync(350, TestContext.Current.CancellationToken));

        Assert.InRange(machine.LinearPosition, 95, 100);
    }

    [Fact]
    public async Task Home_WhenTheSwitchNeverReleases_ThrowsAndKeepsThePosition()
    {
        var machine = new SimulatedMachine(_config, minSwitchAt: 0, switchHysteresis: 1_000_000);
        using var controller = CreateController(machine);

        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.HomeAsync(350, TestContext.Current.CancellationToken));

        Assert.NotEqual(0.0, controller.CurrentPositionInches);
        Assert.InRange(machine.LinearPosition, 1, 1100);
    }

    [Fact]
    public async Task Home_WhenTheSwitchIsNotFoundAgain_ThrowsInsteadOfRunningOn()
    {
        var machine = new SimulatedMachine(_config, minSwitchAt: -100);
        using var controller = CreateController(machine);
        controller.MinLimitSwitchTriggered += (_, _) =>
        {
            if (!controller.IsMinLimitSwitchTriggered) machine.DisableSwitches();
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.HomeAsync(350, TestContext.Current.CancellationToken));

        Assert.InRange(machine.LinearPosition, -1300, -100);
    }

    [Fact]
    public async Task Home_WhenStopped_ReturnsFalseAndKeepsThePosition()
    {
        var machine = new SimulatedMachine(_config, minSwitchAt: -2000);
        using var controller = CreateController(machine);
        Task? stop = null;
        machine.AfterLinearPulse = pulse => { if (pulse == 300) stop = controller.StopAsync(); };

        Assert.False(await controller.HomeAsync(200, TestContext.Current.CancellationToken));

        await stop!;
        Assert.InRange(machine.LinearPosition, -600, -300);
        Assert.Equal(machine.LinearPosition / StepsPerInch, controller.CurrentPositionInches, 6);
    }

    // -----------------------------------------------------------------------
    // Stop and dispose
    // -----------------------------------------------------------------------

    [Fact]
    public async Task Stop_CompletesOnlyOnceTheMotorHasStopped()
    {
        var machine = new SimulatedMachine(_config);
        using var controller = CreateController(machine);
        var cruising = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        machine.AfterLinearPulse = pulse => { if (pulse == 200) cruising.SetResult(); };

        var move = controller.MoveInchesAsync(10, 150, TestContext.Current.CancellationToken);
        await cruising.Task;
        await controller.StopAsync();

        var position = machine.LinearPosition;
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(position, machine.LinearPosition);
        await move;
    }

    [Fact]
    public async Task Stop_WhileIdle_DoesNotAffectTheNextMove()
    {
        var machine = new SimulatedMachine(_config);
        using var controller = CreateController(machine);

        await controller.StopAsync();
        await controller.MoveInchesAsync(0.05, 350, TestContext.Current.CancellationToken);

        Assert.Equal(100, machine.LinearPosition);
    }

    [Fact]
    public async Task Dispose_WaitsForTheCurrentPulse_BeforeReleasingThePins()
    {
        var machine = new SimulatedMachine(_config);
        var controller = CreateController(machine);
        var moving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        machine.AfterLinearPulse = pulse => { if (pulse == 20) moving.SetResult(); };

        var move = controller.MoveInchesAsync(10, 60, TestContext.Current.CancellationToken);
        await moving.Task;
        controller.Dispose();

        await move;
        Assert.True(machine.Disposed);
        Assert.False(machine.AnyPulsePinHigh);
        Assert.False(machine.WrittenAfterDispose);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => controller.MoveInchesAsync(1, 60, TestContext.Current.CancellationToken));
    }

    /// <summary>Counts pulses in the direction of the direction pins, and presses switches by position.</summary>
    private sealed class SimulatedMachine : IGpioController
    {
        private readonly LinearAxisConfig _linear;
        private readonly RotaryAxisConfig _rotary;
        private readonly long? _minSwitchAt;
        private readonly long? _maxSwitchAt;
        private readonly int _hysteresis;
        private readonly Dictionary<int, PinValue> _pins = [];
        private readonly Dictionary<int, PinChangeEventHandler> _callbacks = [];
        private bool _switchesDisabled;

        public SimulatedMachine(SynchronizedDualAxisConfig config, long? minSwitchAt = null, long? maxSwitchAt = null, int switchHysteresis = 0)
        {
            _linear = config.LinearAxisConfig;
            _rotary = config.RotaryAxisConfig;
            _minSwitchAt = minSwitchAt;
            _maxSwitchAt = maxSwitchAt;
            _hysteresis = switchHysteresis;
            _pins[_linear.MinLimitSwitchPin] = minSwitchAt >= 0 ? PinValue.Low : PinValue.High;
            _pins[_linear.MaxLimitSwitchPin] = maxSwitchAt <= 0 ? PinValue.Low : PinValue.High;
        }

        public long LinearPosition { get; private set; }
        public long RotaryPosition { get; private set; }
        public int LinearPulses { get; private set; }
        public bool Disposed { get; private set; }
        public bool WrittenAfterDispose { get; private set; }
        public Action<int>? AfterLinearPulse { get; set; }
        public bool AnyPulsePinHigh => IsHigh(_linear.PulsePin) || IsHigh(_rotary.PulsePin);

        public void DisableSwitches() => _switchesDisabled = true;

        public void Write(int pinNumber, PinValue value)
        {
            if (Disposed) WrittenAfterDispose = true;

            var rising = value == PinValue.High && !IsHigh(pinNumber);
            _pins[pinNumber] = value;
            if (!rising) return;

            if (pinNumber == _rotary.PulsePin)
            {
                RotaryPosition += IsHigh(_rotary.DirectionPin) ? -1 : 1;
            }
            else if (pinNumber == _linear.PulsePin)
            {
                LinearPosition += IsHigh(_linear.DirectionPin) ? -1 : 1;
                LinearPulses++;
                UpdateSwitch(_linear.MinLimitSwitchPin, _minSwitchAt - LinearPosition);
                UpdateSwitch(_linear.MaxLimitSwitchPin, LinearPosition - _maxSwitchAt);
                AfterLinearPulse?.Invoke(LinearPulses);
            }
        }

        private void UpdateSwitch(int pin, long? stepsPastSwitch)
        {
            if (stepsPastSwitch is not { } past || _switchesDisabled) return;

            var pressed = !IsHigh(pin);
            var nowPressed = pressed ? past > -_hysteresis : past >= 0;
            if (nowPressed == pressed) return;

            _pins[pin] = nowPressed ? PinValue.Low : PinValue.High;
            _callbacks[pin](this, new PinValueChangedEventArgs(nowPressed ? PinEventTypes.Falling : PinEventTypes.Rising, pin));
        }

        private bool IsHigh(int pin) => _pins.TryGetValue(pin, out var value) && value == PinValue.High;

        public PinValue Read(int pinNumber) => _pins[pinNumber];
        public void OpenPin(int pinNumber, PinMode mode) { }
        public void ClosePin(int pinNumber) { }
        public bool IsPinOpen(int pinNumber) => false;
        public void RegisterCallbackForPinValueChangedEvent(int pinNumber, PinEventTypes eventTypes, PinChangeEventHandler callback) => _callbacks[pinNumber] = callback;
        public void UnregisterCallbackForPinValueChangedEvent(int pinNumber, PinChangeEventHandler callback) => _callbacks.Remove(pinNumber);
        public void Dispose() => Disposed = true;
    }
}
