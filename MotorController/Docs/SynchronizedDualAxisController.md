# SynchronizedDualAxisController

## Overview

`SynchronizedDualAxisController` drives two stepper motors — a **linear axis** and a **rotary axis** — from a single step-generation loop, analogous to LinuxCNC's stepgen thread. The rotary axis behaves as if it were geared to the linear axis lead screw, but the gear ratio is configured in software so it can be changed without swapping physical gears.

Implements `ISynchronizedDualAxisController`, which extends `IStepperMotorController`.

---

## Files

| File | Description |
|---|---|
| `MotorController/ISynchronizedDualAxisController.cs` | Interface extending `IStepperMotorController` with `CurrentRotaryPositionDegrees` |
| `MotorController/SynchronizedDualAxisController.cs` | Full implementation |
| `MotorController/SpeedRamp.cs` | Decides the delay of each step (acceleration, deceleration, speed changes) |
| `MotorController/Config/SynchronizedDualAxisConfig.cs` | Combined configuration (already existed) |
| `MotorController/Config/RotaryAxisConfig.cs` | Rotary axis pin/SPR configuration (already existed) |
| `MotorController/Config/LinearAxisConfig.cs` | Linear axis configuration (already existed) |
| `Test/StepperMotorControllerTests.cs` | Unit tests with a mocked GPIO controller |
| `Test/SpeedRampTests.cs` | Tests of the speed plan, without motors or timing |
| `Test/MotionTests.cs` | Tests against a simulated machine with limit switches |

---

## Configuration

`SynchronizedDualAxisConfig` combines the two axis configs with a gear ratio:

```csharp
var config = new SynchronizedDualAxisConfig
{
    LinearAxisConfig = new LinearAxisConfig
    {
        PulsePin = 21,
        DirectionPin = 20,
        MinLimitSwitchPin = 24,
        MaxLimitSwitchPin = 23,
        StepsPerRevolution = StepsPerRevolution.SPR_400,
        LeadScrewThreadsPerInch = 5.0,
        Acceleration = 5000.0        // steps/sec²
    },
    RotaryAxisConfig = new RotaryAxisConfig
    {
        PulsePin = 16,
        DirectionPin = 12,
        EnablePin = null,            // optional
        StepsPerRevolution = StepsPerRevolution.SPR_400
    },
    GearRatio = 0.4                  // rotary revolutions per linear revolution
};
```

### GearRatio

`GearRatio` is the number of rotary axis revolutions per one revolution of the linear axis lead screw.

- `1.0` → rotary turns at exactly the same rate as the lead screw  
- `0.4` → rotary turns 0.4× per lead screw revolution (default, matches original mechanical ratio)  
- `2.0` → rotary turns twice per lead screw revolution  

The ratio can be changed at any time in configuration without hardware changes. A new ratio applies from the next motion, starting at the position both axes are in.

---

## Design

### Single Step-Generation Loop

Both axes are driven from one loop, `RunSegment`, on a dedicated thread. A public call such as `MoveInchesAsync` runs one segment; `HomeAsync` runs several.

### `SpeedRamp` — One Decision per Step

There is no plan made at the start of a move. Before every step, `SpeedRamp` chooses to go one level up, one level down, or hold, on a ladder of **David Austin** delays:

```
level 0:  c0 = 0.676 × sqrt(2/α) × 10⁶ µs
level n:  cn = cn-1 − 2·cn-1 / (4n + 1)
```

A step changes the level by at most one, so the level is also the number of steps needed to stop. Slowing down starts when the level would exceed the steps remaining, or when the speed is above the target. Because of this, the target speed can change at any moment, including during acceleration and the final deceleration, and the motor still ramps and still ends at rest on the last step.

### Rotary Position — No Drift

The rotary position is calculated from the linear position, not accumulated:

```
rotaryStepsPerLinearStep = GearRatio × RotarySPR / LinearSPR
rotaryPosition = round((linearPosition − origin) × rotaryStepsPerLinearStep)
```

At each linear step, the rotary axis gets as many pulses as it takes to reach that position. The error is never more than half a rotary step, over any number of moves and changes of direction. The origin moves only when the gear ratio changes. `ResetPositionAsync` and `HomeAsync` change the displayed zero, not the gearing.

### `FireStepPeriod` — Stopwatch-Anchored Timing

- Each step is timed from when it was **due**, so time spent between steps doesn't slow the motor down
- After a longer interruption, it catches up by at most 10% of a step period at a time
- Rotary pulses are inserted **within** the step period, spaced evenly
- The direction pins are set 20 µs before the first pulse, and pulses are at least 2.5 µs wide

```
|<-------- one linear step period -------->|
|  linear HIGH | linear LOW | rot | rot   |
```

The rotary axis therefore follows the linear acceleration profile automatically and has no `Acceleration` setting of its own.

### Limit Switches

Every motion watches the switch it is moving **towards**, from the first step:

- Already triggered: nothing moves
- Triggers during the motion: decelerates to a stop within 300 steps (`MaxLimitDecelerationSteps`), more steeply than `Acceleration` if necessary
- Moving away from a triggered switch is allowed

### Homing

`HomeAsync` runs to the min switch at the given speed, backs off until it releases plus 0.02 in, approaches it again at 20 RPM and sets zero there. The last approach is always at the same speed, so zero doesn't depend on the speed of the first one. It throws, without resetting the position, if the switch doesn't release within 0.5 in or isn't found again.

### GPIO

| Signal | Linear axis | Rotary axis |
|---|---|---|
| Pulse | `LinearAxisConfig.PulsePin` | `RotaryAxisConfig.PulsePin` |
| Direction | `LinearAxisConfig.DirectionPin` | `RotaryAxisConfig.DirectionPin` |
| Enable | `LinearAxisConfig.EnablePin` (optional) | `RotaryAxisConfig.EnablePin` (optional) |
| Min limit switch | `LinearAxisConfig.MinLimitSwitchPin` | **none** |
| Max limit switch | `LinearAxisConfig.MaxLimitSwitchPin` | **none** |

The rotary axis has **no limit switches** because it rotates continuously.

Limit switches are active-low. The pins are opened as `PinMode.Input`, so they need **external pull-up resistors**.

---

## Public API

```csharp
// Inherited from IStepperMotorController:
Task MoveInchesAsync(double inches, double rpm, CancellationToken cancellationToken = default);
Task RunToLimitSwitchAsync(LimitSwitch direction, double rpm, CancellationToken cancellationToken = default);
Task<bool> HomeAsync(double rpm, CancellationToken cancellationToken = default);
Task StopAsync();
Task ResetPositionAsync();
void SetTargetSpeed(double rpm);
double CurrentPositionInches { get; }
bool IsMinLimitSwitchTriggered { get; }
bool IsMaxLimitSwitchTriggered { get; }
event EventHandler? MinLimitSwitchTriggered;
event EventHandler? MaxLimitSwitchTriggered;

// Added by ISynchronizedDualAxisController:
double CurrentRotaryPositionDegrees { get; }
```

`CurrentRotaryPositionDegrees` is the total angular displacement of the rotary axis since construction.

---

## Dependency Injection (UI)

Register in `Program.cs` alongside or instead of `StepperMotorController`:

```csharp
services.Configure<SynchronizedDualAxisConfig>(
    context.Configuration.GetSection("SynchronizedDualAxisConfig"));

services.AddSingleton<IGpioController>(sp =>
    OperatingSystem.IsWindows()
        ? new FakeGpioController(sp.GetRequiredService<ILogger<FakeGpioController>>())
        : new GpioControllerWrapper());

services.AddSingleton<ISynchronizedDualAxisController, SynchronizedDualAxisController>(sp =>
    new SynchronizedDualAxisController(
        sp.GetRequiredService<IGpioController>(),
        sp.GetRequiredService<IOptions<SynchronizedDualAxisConfig>>().Value,
        sp.GetRequiredService<ILogger<SynchronizedDualAxisController>>()));
```

Add the corresponding section to `UI/appsettings.json`:

```json
"SynchronizedDualAxisConfig": {
  "GearRatio": 0.4,
  "LinearAxisConfig": {
    "PulsePin": 21,
    "DirectionPin": 20,
    "MinLimitSwitchPin": 24,
    "MaxLimitSwitchPin": 23,
    "EnablePin": null,
    "StepsPerRevolution": 400,
    "LeadScrewThreadsPerInch": 5.0,
    "Acceleration": 5000
  },
  "RotaryAxisConfig": {
    "PulsePin": 16,
    "DirectionPin": 12,
    "EnablePin": null,
    "StepsPerRevolution": 400
  }
}
```

---

## Stop Behaviour

Consistent with `StepperMotorController`:

| Trigger | Mechanism | Result |
|---|---|---|
| `StopAsync()` | Sets `StopRequested` on the current motion | Graceful deceleration, no exception. Completes once stopped |
| Limit switch ahead | Checked every step | Deceleration within 300 steps |
| `CancellationToken` cancelled | Checked every step | Immediate stop without deceleration, no exception |
| `Dispose()` | Cancels, then waits for the motion thread | Immediate stop after the current pulse |

Both axes stop together because they share the same loop.

---

## Thread Safety

| State | Protection |
|---|---|
| `_linearSteps`, `_rotarySteps`, `_linearZeroSteps` | `Interlocked`; steps are written only by the motion thread |
| `_targetRpm` | `Volatile` |
| `_currentMotion`, `StopRequested`, limit switch state | `volatile` |
| Gearing origin | Used only while holding `_motionLock` |

---

## Testing

See the test files listed above.

Key test cases:

| Test | What it verifies |
|---|---|
| `Constructor_ShouldOpenLinearAxisPins` | All linear GPIO pins opened correctly |
| `Constructor_ShouldOpenRotaryAxisPins` | Rotary pulse and direction pins opened |
| `Constructor_ShouldOpenEnablePins_WhenConfigured` | Optional enable pins for both axes |
| `MoveInchesAsync_ShouldSetRotaryDirectionLow_WhenMovingPositive` | Rotary direction mirrors linear |
| `MoveInchesAsync_RotaryPulseCount_ShouldMatchGearRatioScaling_OneToOne` | 1:1 ratio, equal pulse counts |
| `MoveInchesAsync_RotaryPulseCount_ShouldScaleByGearRatio` | 0.5 ratio → half rotary pulses |
| `MoveInchesAsync_RotaryPositionDegrees_ShouldBeNonZeroAfterMove` | 400 rotary steps = 360° |
| `StopAsync_ShouldCompleteMotionGracefully` | Deceleration completes, no exception |
| `Dispose_ShouldBeIdempotent` | GPIO disposed exactly once |

Run with:

```powershell
dotnet test --filter "FullyQualifiedName~SynchronizedDualAxisControllerTests"
```
