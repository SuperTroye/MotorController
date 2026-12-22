# Stepper Motor Speed Ramp — Reference Formulas

Source: David Austin, *"Generate stepper-motor speed profiles in real time,"* EE Times-India, January 2005.

This document summarizes the real-time acceleration/deceleration ramp algorithm for stepper motors driven by a timer/CCP-based step generator (e.g. PIC + external driver IC), so you can implement it directly in firmware.

---

## 1. Core Idea

Instead of storing a precomputed table of step delays or computing an exact square-root-based formula every step (expensive on a low-end MCU), use a **recursive approximation** that updates the delay count from one step to the next using only a multiply and a divide.

---

## 2. Notation

| Symbol | Meaning |
|---|---|
| `f` | Timer frequency (Hz) |
| `c` | Timer count (delay), in timer ticks |
| `δt` | Delay time (sec) = `c / f` |
| `α` | Motor step angle (radians). 1.8° step ≈ 0.0314159 rad |
| `ω` | Motor speed (rad/sec) |
| `ω'` | Angular acceleration (rad/sec²) |
| `n` | Step number (real-valued, used for ramp-rate calculation) |
| `i` | Physical step index (integer, 1, 2, 3, …) |
| `m` | Total number of steps in the move |

Speed at fixed timer count `c`:

```
ω = α·f / c
```

---

## 3. Initial Step Delay (c0)

The very first delay, from acceleration `ω'` and step angle `α`:

**Exact (recommended form):**
```
c0 = f · sqrt(2α / ω')
```

**Alternative (Equation 15) — slightly overestimates c0, gives a fast first step; simpler and commonly acceptable:**
```
c0 = 0.676 · f · sqrt(2α / ω')
```

> Practical note from the article: it's fine to use the exact `c0` formula (needs one sqrt, done once per move) and then accept the small ~40% timing error at step n=1 in the recursive formula below — treating n=1 as a special case is optional and rarely necessary.

---

## 4. The Recursive Ramp Formula (the key formula — Equation 13)

This is the one to implement. It updates the delay count for the *next* step using only the *previous* delay count and the current step number:

```
c[i] = c[i-1] - (2 · c[i-1]) / (4·n[i] + 1)
```

Where:
- `c[i-1]` = previous step's delay count
- `n[i]` = step-number-for-acceleration-purposes at step `i` (see below)
- `c[0]` = initial delay, from Section 3

**To ramp up from a standstill:** set `n[i] = i` for `i = 1, 2, 3, …`
(i.e., n increments by 1 each step, same as the physical step count).

This single formula, iterated once per step, reproduces an accurate linear speed ramp — no square roots, no trig, no lookup tables. Relative error vs. the exact formula drops rapidly (∝ 1/n³); by step 6 it's under 0.05%.

---

## 5. Deceleration (ramping down to a stop)

To decelerate to zero speed over the final steps of an `m`-step move, use the same recursive form but with a **negative, counting-down** step index:

```
c[i] = c[i-1] - (2 · c[i-1]) / (4·(i - m) + 1),   for i < m
```

Here `n[i] = i - m` is negative and increases toward 0 as `i` approaches `m` (the last step).

---

## 6. Changing Acceleration Mid-Ramp

You can change the acceleration at any point by changing what `n` maps to. The relationship between step number and speed/acceleration:

```
n = ω² / (2·α·ω')
```

So, to switch from acceleration `ω'1` to a new acceleration `ω'2` while preserving the current speed at the transition:

```
n2 = n1 · (ω'1 / ω'2)
```

(Number of steps needed to reach a given speed is inversely proportional to acceleration.)

For better accuracy, add a half-step offset when computing `n` for use in the recursive formula:

```
(n1 + 0.5)·ω'1 = (n2 + 0.5)·ω'2
```

This lets you build complex, piecewise speed profiles (e.g., accelerate at 10 rad/s², then switch to accelerate at 5 rad/s², then decelerate at −20 rad/s²) by just changing the `n` value fed into the same recursive update — only `ω' = 0` needs special-case handling.

---

## 7. Smoothing the Transition to Max Speed

A raw linear ramp has a sharp corner where it hits `ω_max`. Three ways to smooth it (Austin recommends the third):

### A. Piecewise-linear
Reduce `ω'` in discrete stages as speed rises. Simple, reuses the same recursion, but can misbehave for some parameter sets.

### B. Power term
Add a term to the denominator that grows with step number:
```
c[n] = c[n-1] - (2·c[n-1]) / (4·n + 1 + k·n^p)
```
Approximate `k` from desired `ω_max`:
```
k ≈ 4 · (2·α·ω' / ω_max²)^(p-1) / n_transition^(p-1)
```
Works, but `k·n^p` spans a huge numeric range — awkward in fixed-point arithmetic.

### C. Linear factor (recommended)
Run the normal recursion up to step `n1`, then scale the *change* in `c` by a factor that ramps linearly from 1 (at `n1`) to 0 (at `n2`):

```
c[i] = c[i-1] - (2·c[i-1])/(4·i + 1) · (n2 - i)/(n2 - n1),   n1 ≤ i ≤ n2
```

Estimate `ω_max` reached (with `n1 = 0`):
```
n2 = ω_max² / (0.736 · α · ω')
```

This gives a fairly linear, symmetric transition curve, reaches `ω_max` in about twice the time of an abrupt cutoff, and — because `ω_max` is hit at a known step number — the same linear-factor technique can be applied to the down-ramp too, giving a smooth accel→decel transition with no discontinuity:

```
c[i] = c[i-1] - (2·c[i-1])/(4·(i-m)+1) · (i - n3)/(m - n3 - 1),   n3 ≤ i < m
```

where `n3` (start of transition into the down-ramp) = `n2` for short moves.

---

## 8. Implementation Sequence (firmware outline)

1. **Get parameters:** total step count `m`, direction, `c0` (Section 3), max speed, accelerations.
2. **Set up hardware:** initialize the timer/compare module(s) that will generate step pulses; enable motor driver current; enable the step-timer interrupt.
3. **On each timer/compare interrupt (one per step):**
   - Increment step counter `i`.
   - Determine current phase (accelerating / cruising / decelerating / transitioning) and the corresponding `n[i]` per Sections 4–7.
   - Compute `c[i]` from `c[i-1]` using the recursive formula.
   - Load `c[i]` into the timer compare register for the next pulse.
4. **Cleanup:** after the final step, disable the step interrupt, cut motor current if desired, flag move complete.

---

## 9. Quick Reference — Core Formula to Code

```c
// c_prev: previous delay count (integer/fixed-point)
// n: current step-number-for-acceleration (can be signed)
// returns: next delay count

int32_t next_delay(int32_t c_prev, int32_t n /* or fixed-point n */) {
    return c_prev - (2 * c_prev) / (4 * n + 1);
}
```

For ramp-up: call with `n = i` (i = 1, 2, 3, …).
For ramp-down over last steps of an `m`-step move: call with `n = i - m`.

Use fixed-point arithmetic (e.g., 24.8 format as in the original PIC implementation) if no hardware floating point is available, and watch for loss of precision — this recursive form was specifically designed to avoid the subtraction/sqrt precision problems of the exact formula.
