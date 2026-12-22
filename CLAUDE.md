# MotorController

C# / .NET 10 stepper motor controller for a Raspberry Pi, with an Avalonia touchscreen GUI. It drives a linear axis (lead screw) and a rotary axis that behaves as if geared to it, by generating step pulses on GPIO pins.

**This moves a real machine.** A bug in the step loop, limit switch handling or homing can crash the carriage or lose steps without any error. Treat changes there with care and cover them with tests.

## Commands

Run from the repository root unless noted.

```bash
dotnet build                                    # restores too
dotnet test                                     # about 35 s: motion tests run in real time
dotnet test --project Test/Test.csproj --filter-class MotorController.Tests.SpeedRampTests   # one class
cd UI && dotnet run                             # must run from UI/
```

- `dotnet run --project UI/UI.csproj` from the root crashes: `appsettings.json` is loaded from the current directory.
- `global.json` selects Microsoft.Testing.Platform, so a project needs `--project`; `dotnet test Test/Test.csproj` fails.
- Three known build warnings, all in `StepperMotorControllerTests.cs` (CS8625 twice, CS0219). Don't add more.
- CI (`.github/workflows/dotnet.yml`) builds and tests on Ubuntu for pushes and pull requests to `master`.

## Layout

- `MotorController/` - class library, namespace `MotorControllerApp`, no GUI dependencies
  - `ISynchronizedDualAxisController.cs` - public API
  - `SynchronizedDualAxisController.cs` - motions, homing, limit switches, pulse generation
  - `SpeedRamp.cs` - decides the delay of every step
  - `GpioControllerWrapper.cs` - `IGpioController` and the real implementation
  - `FakeGpioController.cs` - simulated GPIO
  - `Config/` - pins, steps per revolution, lead screw, acceleration, gear ratio
  - `Docs/SynchronizedDualAxisController.md` - **design document: read it before changing motion code, and keep it up to date**
- `UI/` - Avalonia 12 app, namespaces `UI` and `UI.Widgets`, XAML with code-behind (no MVVM)
  - `Program.cs` - dependency injection, GPIO selection
  - `MainWindow` - all main UI logic; `KeypadDialog` hosts `Widgets/Keypad`; `ErrorDialog`
  - `Styles/Styles.axaml` - styles and icon geometries
- `Test/` - xUnit v3 and NSubstitute, namespace `MotorController.Tests`
  - `SpeedRampTests.cs` - the speed plan, without motors or timing
  - `MotionTests.cs` - motion, limits, homing, against a simulated machine
  - `StepperMotorControllerTests.cs` - GPIO calls, against a mock
- `Scripts/` - Raspberry Pi setup and deployment

Package versions are in the `.csproj` files.

## Motion rules

- **Start every motion through `RunMotionAsync`**, with one or more `RunSegment` calls. It handles the motion lock, the dedicated thread, the enable pins and cancellation.
- **Change speed only through `SpeedRamp`.** It moves at most one ramp level per step (David Austin algorithm), so its level is always the number of steps needed to stop. Nothing is planned at the start of a move, so the target speed can change at any time.
- **Derive the rotary position from the linear position** (`RotaryStepsAt`), never accumulate it. That is what prevents drift.
- **Never reset `_linearSteps`**, because the rotary position depends on it. Resetting or homing moves `_linearZeroSteps`.
- **Only the motion thread writes the step counts.** Other threads read them with `Interlocked`.
- **No locks, allocations or per-step logging in the step loop**, and no `Thread.Sleep` for pulse timing. It busy-waits with `SpinUntil`, and times each step from when it was due.
- **Every segment watches the limit switch ahead of it**, from the first step. It doesn't start if that switch is already triggered; moving away from a triggered switch is allowed. After a trigger it stops within `MaxLimitDecelerationSteps` (300).
- **Give homing segments a distance limit** whenever they rely on a switch changing state, except the first run to the switch.
- **Keep `ConfigureAwait(false)` on awaits in the library.** `Dispose` waits for the motion thread on the UI thread and would otherwise block.

### Stopping

| Trigger | Result |
|---|---|
| `StopAsync()` | Decelerates to rest; the task completes once stopped. Used by the Stop button |
| `CancellationToken` | Stops at once without deceleration, which can lose steps. For emergencies only; a cancelled running motion doesn't throw |
| `Dispose()` | As cancellation; waits for the current pulse before releasing the pins |

## Hardware

- Limit switches are active-low (LOW = triggered) and need **external pull-up resistors**: the pins are opened as `PinMode.Input`. Only the linear axis has them.
- Direction: linear LOW = towards the max switch; the rotary pin is inverted relative to it. Enable pins are optional, LOW = enabled.
- **Pins in use come from `UI/appsettings.json`**, which overrides the defaults in the config classes. They differ for the rotary axis: pulse 19 and direction 26 in `appsettings.json`, 16 and 12 in `RotaryAxisConfig`.
- Don't change pin numbers or directions without being asked; they match the wiring.
- `GearRatio` (rotary revolutions per lead screw revolution) starts at 0.4, set in `Program.cs`. The UI can change it, but doesn't save it. A new ratio applies from the next motion.

## UI

- Built for an 800x480 touchscreen: fixed-size window, large buttons, and numbers entered on the on-screen keypad.
- Limit switch events arrive on a GPIO thread; use `Dispatcher.UIThread.Post` to update controls.
- The Min Limit button homes (`HomeAsync`) and sets zero. The Max Limit button only runs to the switch.
- Draw icons as geometries in `Styles.axaml`, not as symbol characters: fonts on the Pi may lack them.
- Keep the parameterless constructors and `Program.BuildAvaloniaApp()`; the XAML previewer needs them.

## Development without the machine

Anything that isn't a Raspberry Pi (checked in `/proc/device-tree/model`) uses `FakeGpioController`, including Linux PCs. It logs every pin write, and its limit switches never trigger by themselves, so Min Limit and Max Limit run until Stop is pressed. To test limits or homing, use the `SimulatedMachine` in `MotionTests.cs`.

## Deployment

`Scripts/update-and-publish.sh` runs on the Pi and publishes a self-contained `linux-arm64` build of `master`.

## Conventions

- Public API changes go in `ISynchronizedDualAxisController` too, with XML documentation.
- Motion methods are async and take an optional `CancellationToken`.
- New settings go in the `Config/` classes and `UI/appsettings.json`.
- New motion behaviour gets tests in `SpeedRampTests.cs` or `MotionTests.cs`.
