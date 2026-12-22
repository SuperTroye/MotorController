namespace MotorControllerApp;

/// <summary>
/// Decides the delay of each step so that speed always changes along the David Austin ramp:
/// starting, stopping, reaching the end of a move, and following a target speed that changes mid-move.
/// </summary>
/// <remarks>
/// The ramp is a ladder of delays where level 0 is the first step from rest and each level up is
/// <c>cₙ = cₙ₋₁ − 2·cₙ₋₁ / (4n + 1)</c>. A step moves at most one level up or down, so the current level is
/// also the number of further steps needed to come to rest. That makes "is it time to slow down?" a simple
/// comparison with the steps remaining, whatever has happened to the target speed in the meantime.
/// </remarks>
internal sealed class SpeedRamp
{
    private double _rampDelay;   // delay of the current ladder level
    private double _lastDelay;   // delay actually used; longer than _rampDelay when cruising between two levels
    private int _level;
    private bool _started;
    private bool _stopping;

    /// <param name="acceleration">Acceleration and deceleration in steps per second squared.</param>
    public SpeedRamp(double acceleration)
    {
        // David Austin initial delay: c0 = 0.676 * sqrt(2/α) * 10^6
        _rampDelay = 0.676 * Math.Sqrt(2.0 / acceleration) * 1_000_000.0;
    }

    /// <summary>Number of further steps needed to come to rest from the current speed.</summary>
    public int StepsToStop => _level;

    /// <summary>Slows to a stop from the next step on. Cannot be undone.</summary>
    /// <param name="maxSteps">
    /// Upper limit on the stopping distance. If the current speed needs more, deceleration is steeper than configured.
    /// </param>
    public void BeginStop(int maxSteps = int.MaxValue)
    {
        _stopping = true;
        _level = Math.Min(_level, maxSteps);
    }

    /// <summary>Gets the delay of the next step.</summary>
    /// <param name="targetDelay">Step delay at the wanted speed, in microseconds.</param>
    /// <param name="stepsRemaining">Steps left in the move, including this one.</param>
    /// <param name="delay">Delay for this step, in microseconds.</param>
    /// <returns><c>false</c> when the motion is finished and no step should be made.</returns>
    public bool TryGetNextDelay(double targetDelay, long stepsRemaining, out double delay)
    {
        delay = 0;
        if (stepsRemaining <= 0 || (_stopping && _level == 0))
            return false;

        // Highest level from which the steps after this one are still enough to stop
        long maxLevel = stepsRemaining - 1;

        if (!_started)
        {
            _started = true;
            delay = Math.Max(_rampDelay, targetDelay);
        }
        else if (_stopping || _level > maxLevel)
        {
            LevelDown();
            delay = Math.Max(_rampDelay, _lastDelay); // never speed up while stopping
        }
        else if (_lastDelay > _rampDelay && targetDelay < _lastDelay)
        {
            // Speeding up from between two levels: first get to the current level, not straight to the next
            delay = Math.Max(_rampDelay, targetDelay);
        }
        else if (_rampDelay > targetDelay && _level < maxLevel)
        {
            _level++;
            _rampDelay -= 2.0 * _rampDelay / (4.0 * _level + 1.0);
            delay = Math.Max(_rampDelay, targetDelay);
        }
        else if (_rampDelay < targetDelay)
        {
            // Faster than the target, or cruising between two levels
            if (_level > 0 && DelayOneLevelDown() <= targetDelay)
            {
                LevelDown();
                delay = _rampDelay;
            }
            else
            {
                delay = targetDelay;
            }
        }
        else
        {
            delay = _rampDelay;
        }

        _lastDelay = delay;
        return true;
    }

    private double DelayOneLevelDown() => _rampDelay + 2.0 * _rampDelay / (4.0 * _level - 1.0);

    private void LevelDown()
    {
        _rampDelay = DelayOneLevelDown();
        _level--;
    }
}
