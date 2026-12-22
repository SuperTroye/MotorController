namespace MotorControllerApp;

/// <summary>
/// Extends <see cref="IStepperMotorController"/> with rotary axis position feedback for a
/// synchronized dual-axis controller that drives a linear axis and a rotary axis simultaneously.
/// </summary>
/// <remarks>
/// The rotary axis follows the linear axis acceleration profile automatically through the
/// synchronization mechanism. Its speed is derived by scaling the linear axis step delay by
/// the configured gear ratio, with a DDA (Digital Differential Analyzer) accumulator ensuring
/// zero long-term drift between the two axes.
/// </remarks>
public interface ISynchronizedDualAxisController : IDisposable
{
    /// <summary>
    /// Asynchronously moves the device the specified distance in inches at the given speed in revolutions per minute
    /// (RPM).
    /// </summary>
    /// <remarks>Stops early if the limit switch in the direction of travel triggers. If that switch is already
    /// triggered, nothing moves. Moving away from a triggered switch is allowed.</remarks>
    /// <param name="inches">The distance to move, in inches. Can be positive or negative to indicate direction.</param>
    /// <param name="rpm">The speed at which to move, in revolutions per minute. Must be greater than zero.</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the move operation.</param>
    /// <returns>A task that represents the asynchronous move operation.</returns>
    Task MoveInchesAsync(double inches, double rpm, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asynchronously resets the position to its initial state.
    /// </summary>
    /// <returns>A task that represents the asynchronous reset operation.</returns>
    Task ResetPositionAsync();

    /// <summary>
    /// Moves the carriage toward the specified limit switch at the given speed until the switch is reached or the
    /// operation is canceled.
    /// </summary>
    /// <param name="direction">The direction to move: Min for minimum limit switch, Max for maximum limit switch.</param>
    /// <param name="rpm">The speed, in revolutions per minute, at which to move the carriage. Must be greater than zero.</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the operation.</param>
    /// <returns>A task that represents the asynchronous operation. The task completes when the carriage reaches the specified
    /// limit switch or the operation is canceled.</returns>
    Task RunToLimitSwitchAsync(LimitSwitch direction, double rpm, CancellationToken cancellationToken = default);

    /// <summary>
    /// Homes the linear axis: runs to the minimum limit switch, backs off, approaches it again slowly and sets the
    /// position to zero there. Zero therefore doesn't depend on <paramref name="rpm"/>.
    /// </summary>
    /// <param name="rpm">The speed, in revolutions per minute, of the first run to the switch. Must be greater than zero.</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the operation.</param>
    /// <returns><c>true</c> when homed; <c>false</c> if stopped or cancelled first, in which case the position is not reset.</returns>
    /// <exception cref="InvalidOperationException">The switch did not release, or did not trigger again.</exception>
    Task<bool> HomeAsync(double rpm, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the target speed in revolutions per minute (RPM). A motion in progress accelerates or decelerates to it.
    /// </summary>
    /// <param name="rpm"></param>
    void SetTargetSpeed(double rpm);

    /// <summary>
    /// Decelerates the carriage to a stop.
    /// </summary>
    /// <returns>A task that completes once the carriage has stopped.</returns>
    Task StopAsync();

    /// <summary>
    /// Gets the current position of the carriage in inches.
    /// </summary>
    double CurrentPositionInches { get; }

    /// <summary>
    /// Gets the current angular position of the rotary axis in degrees.
    /// </summary>
    double CurrentRotaryPositionDegrees { get; }

    /// <summary>
    /// Gets a value indicating whether the maximum limit switch is triggered.
    /// </summary>
    bool IsMaxLimitSwitchTriggered { get; }

    /// <summary>
    /// Gets a value indicating whether the minimum limit switch is triggered.
    /// </summary>
    bool IsMinLimitSwitchTriggered { get; }

    /// <summary>
    /// Occurs when the minimum limit switch is triggered.
    /// </summary>
    /// <remarks>This event is typically raised when a device or mechanism reaches its minimum allowable
    /// position or state, as detected by a limit switch. Subscribers can use this event to perform actions such as
    /// stopping movement or initiating safety procedures.</remarks>
    event EventHandler? MinLimitSwitchTriggered;

    /// <summary>
    /// Occurs when the maximum limit switch is triggered.
    /// </summary>
    /// <remarks>This event is typically raised when a device or mechanism reaches its maximum allowable
    /// position or state, as detected by a limit switch. Subscribers can use this event to perform actions such as
    /// stopping movement or initiating safety procedures.</remarks>
    event EventHandler? MaxLimitSwitchTriggered;


}
