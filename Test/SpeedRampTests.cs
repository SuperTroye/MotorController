using MotorControllerApp;
using Xunit;

namespace MotorController.Tests;

/// <summary>Tests the speed plan itself, without motors or timing.</summary>
public class SpeedRampTests
{
    private const double Acceleration = 5000;
    private const double FirstDelay = 13_520; // 0.676 * sqrt(2 / 5000) * 10^6

    private static double DelayAt(double rpm) => 60_000_000.0 / (rpm * 400);

    private static List<double> Run(SpeedRamp ramp, long steps, Func<int, double> rpmAtStep, Action<int>? beforeStep = null)
    {
        var delays = new List<double>();
        while (true)
        {
            beforeStep?.Invoke(delays.Count);
            if (!ramp.TryGetNextDelay(DelayAt(rpmAtStep(delays.Count)), steps - delays.Count, out var delay))
                return delays;
            delays.Add(delay);
        }
    }

    /// <summary>
    /// Between one step and the next, v² may change by about 2·a. The first few steps are skipped, because
    /// there the ramp formula only approximates constant acceleration.
    /// </summary>
    private static void AssertNoSpeedJumps(List<double> delays)
    {
        for (var i = 1; i < delays.Count; i++)
        {
            double v0 = 1e6 / delays[i - 1], v1 = 1e6 / delays[i];
            if (Math.Min(v0, v1) < 300) continue;
            var acceleration = Math.Abs(v1 * v1 - v0 * v0) / 2;
            Assert.True(acceleration < Acceleration * 1.1, $"Step {i}: {v0:F0} → {v1:F0} steps/s is {acceleration:F0} steps/s²");
        }
    }

    private static void AssertStartsAndEndsAtRest(List<double> delays)
    {
        Assert.Equal(FirstDelay, delays[0], 0.01);
        Assert.Equal(FirstDelay, delays[^1], 0.01);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(500)]
    [InlineData(4000)]
    public void FixedMove_MakesEveryStep_AndIsSymmetrical(int steps)
    {
        var delays = Run(new SpeedRamp(Acceleration), steps, _ => 350);

        Assert.Equal(steps, delays.Count);
        AssertStartsAndEndsAtRest(delays);
        AssertNoSpeedJumps(delays);
        for (var i = 0; i < steps / 2; i++)
            Assert.Equal(delays[i], delays[^(i + 1)], 0.01);
    }

    [Fact]
    public void FollowsDavidAustinFormula_ThenHoldsTargetSpeed()
    {
        var delays = Run(new SpeedRamp(Acceleration), 100, _ => 60);

        Assert.Equal(FirstDelay * 3 / 5, delays[1], 0.01);
        Assert.Equal(FirstDelay * 3 / 5 * 7 / 9, delays[2], 0.01);
        Assert.Equal(DelayAt(60), delays[50], 0.01);
        Assert.Equal(DelayAt(60), delays.Min(), 0.01);
    }

    [Theory]
    [InlineData(50, 350)]
    [InlineData(350, 50)]
    [InlineData(350, 340)]
    public void SpeedChangeWhileCruising_IsRamped(double from, double to)
    {
        var delays = Run(new SpeedRamp(Acceleration), 4000, i => i < 1500 ? from : to);

        Assert.Equal(4000, delays.Count);
        Assert.Equal(DelayAt(from), delays[1499], 0.01);
        Assert.Equal(DelayAt(to), delays[2500], 0.01);
        AssertNoSpeedJumps(delays);
        AssertStartsAndEndsAtRest(delays);
    }

    [Theory]
    [InlineData(340)]
    [InlineData(50)]
    public void SpeedChangeWhileSlowingDownForTheEnd_DoesNotSpeedUpAgain(double newRpm)
    {
        var delays = Run(new SpeedRamp(Acceleration), 2000, i => i < 1980 ? 350 : newRpm);

        Assert.Equal(2000, delays.Count);
        for (var i = 1981; i < 2000; i++)
            Assert.True(delays[i] >= delays[i - 1], $"Sped up at step {i}");
        AssertStartsAndEndsAtRest(delays);
    }

    [Fact]
    public void SpeedChangeWhileAccelerating_IsRamped()
    {
        var delays = Run(new SpeedRamp(Acceleration), 4000, i => i < 100 ? 350 : 60);

        Assert.Equal(DelayAt(60), delays[1000], 0.01);
        AssertNoSpeedJumps(delays);
    }

    [Fact]
    public void RandomSpeedChanges_NeverJump_AndStillEndAtRestOnTheLastStep()
    {
        var random = new Random(1);
        for (var run = 0; run < 200; run++)
        {
            var steps = random.Next(1, 5000);
            var rpm = 100.0;
            var delays = Run(new SpeedRamp(Acceleration), steps, _ => rpm, _ =>
            {
                if (random.Next(50) == 0) rpm = random.Next(5, 351);
            });

            Assert.Equal(steps, delays.Count);
            AssertNoSpeedJumps(delays);
            Assert.True(delays[^1] >= FirstDelay - 0.01);
        }
    }

    [Theory]
    [InlineData(5)]    // accelerating
    [InlineData(1000)] // cruising
    [InlineData(1995)] // already slowing down for the end
    public void Stop_SlowsToRest_WithoutPassingTheEnd(int stopAt)
    {
        var ramp = new SpeedRamp(Acceleration);
        var delays = Run(ramp, 2000, _ => 350, i => { if (i == stopAt) ramp.BeginStop(); });

        Assert.True(delays.Count <= 2000);
        Assert.Equal(FirstDelay, delays[^1], 0.01);
        AssertNoSpeedJumps(delays);
    }

    [Fact]
    public void Stop_WithMaximumDistance_StopsWithinIt()
    {
        var ramp = new SpeedRamp(Acceleration);
        var delays = Run(ramp, long.MaxValue, _ => 350, i => { if (i == 1000) ramp.BeginStop(300); });

        Assert.Equal(1300, delays.Count);
    }

    [Fact]
    public void TargetSlowerThanTheFirstStep_IsRespected()
    {
        var delays = Run(new SpeedRamp(Acceleration), 20, _ => 5);
        Assert.All(delays, d => Assert.Equal(DelayAt(5), d, 0.01));
    }
}
