namespace PINS.PredictiveFocus;

internal sealed record FocusPoint(double Minutes, double Air, double Position, double[] Response, int Group = 0);

internal sealed record CoolingRange(int Minutes, int Lower, int Upper) {
    public bool Overlaps(CoolingRange other) => Lower <= other.Upper && Upper >= other.Lower;

    internal bool Narrow => Lower * 1.5 > Minutes && Upper < Minutes * 1.5;

    public bool Valid() => Lower >= ThermalFit.MinimumMinutes && Lower <= Minutes
        && Minutes <= Upper && Upper <= ThermalFit.MaximumMinutes;
}

internal sealed record SlopeEstimate(double Value, double Uncertainty, int Count, int LowerTau, int UpperTau) {
    public bool Supports(CoolingRange? range) =>
        range == null || (LowerTau <= range.Upper && UpperTau >= range.Lower);

    public bool Valid() => double.IsFinite(Value) && Math.Abs(Value) < int.MaxValue
        && double.IsFinite(Uncertainty) && Uncertainty > 0 && Uncertainty < int.MaxValue
        && Count is >= ThermalFit.MinimumRuns and <= FocusModel.MaxPoints && LowerTau >= ThermalFit.MinimumMinutes
        && LowerTau <= UpperTau && UpperTau <= ThermalFit.MaximumMinutes;
}

internal sealed record Forecast(double Position, double Uncertainty);

internal static class ThermalFit {
    public const int MinimumMinutes = 5;
    public const int MaximumMinutes = 240;
    internal const int MaxGroups = 16;
    public const int MinimumRuns = 8;
    private const int FirstTrial = MinimumMinutes - 1;
    public const int ResponseSize = MaximumMinutes + 2;
    private const double MinimumSpan = 0.3;
    private const double MinimumVariance = 0.01;
    private const double NoiseFloor = 0.5;

    // Probe for an unobserved, slower mirror or lens. These trial times are
    // nuisance parameters only, never persisted as a measured component.
    private static readonly int[] SlowTrials = [15, 20, 30, 45, 60, 90, 120, 150, 180, 240, 300, 420, 600];

    // Rounded-up two-sided 95% Student t critical values. For grouped df use
    // the smallest df in the group. These are screening bounds, not a guarantee.
    private static double Critical(int df) => df switch {
        <= 1 => 12.707, 2 => 4.303, 3 => 3.183, 4 => 2.777, 5 => 2.571,
        6 => 2.447, 7 => 2.365, 8 => 2.307, 9 => 2.263, < 15 => 2.229,
        < 20 => 2.132, < 30 => 2.087, < 60 => 2.043, _ => 2.001
    };

    // Exact first-order response to a piecewise linear probe trace.
    public static void Advance(double[] response, double minutes, double oldAir, double air) {
        for (var tau = FirstTrial; tau < ResponseSize; tau++) {
            var z = minutes / tau;
            response[tau] = air + (response[tau] - oldAir) * Math.Exp(-z)
                + (air - oldAir) * double.ExpM1(-z) / z;
        }
    }

    // Orthogonal predictors: constant, decay, optional linear time drift, residual
    // temperature. The independent temperature component alone may teach steps/degree.
    private readonly record struct Fit(
        double MeanDecay, double MeanTemperature, double MeanPosition,
        double DecayVariance, double TemperatureOnDecay, double PositionOnDecay,
        double TemperatureVariance, double Slope, double Error) {

        public double Noise(int df) => Math.Max(NoiseFloor, Math.Sqrt(Error / df));
    }

    // A group is a filter. Subtract its own mean from each column before
    // fitting shared terms. This eliminates the otherwise unknown filter offsets.
    private struct Means {
        public double D, T, P, Time, Slow;
        public int Count;
    }

    private static Fit Project(ReadOnlySpan<FocusPoint> points, int tau, bool fitTemperature,
        bool removeTime = false, int slowMinutes = 0) {
        var n = points.Length;
        Span<double> decay = stackalloc double[n];
        Span<double> slow = stackalloc double[slowMinutes > 0 ? n : 0];
        Span<Means> means = stackalloc Means[MaxGroups];
        means.Clear();
        for (var i = 0; i < n; i++) {
            var point = points[i];
            decay[i] = Math.Exp(-(point.Minutes - points[0].Minutes) / tau);
            ref var group = ref means[point.Group];
            group.D += decay[i];
            group.T += point.Response[tau];
            group.P += point.Position;
            group.Time += point.Minutes;
            group.Count++;
            if (slowMinutes > 0) {
                slow[i] = Math.Exp(-(point.Minutes - points[0].Minutes) / slowMinutes);
                group.Slow += slow[i];
            }
        }

        foreach (ref var group in means) {
            if (group.Count > 0) {
                group.D /= group.Count;
                group.T /= group.Count;
                group.P /= group.Count;
                group.Time /= group.Count;
                group.Slow /= group.Count;
            }
        }

        double dd = 0, dt = 0, dp = 0, dx = 0, ds = 0;
        for (var i = 0; i < n; i++) {
            ref var mean = ref means[points[i].Group];
            decay[i] -= mean.D;
            dd += decay[i] * decay[i];
            dt += decay[i] * (points[i].Response[tau] - mean.T);
            dp += decay[i] * (points[i].Position - mean.P);
            dx += decay[i] * (points[i].Minutes - mean.Time);
            if (slowMinutes > 0) {
                slow[i] -= mean.Slow;
                ds += decay[i] * slow[i];
            }
        }

        if (dd <= 1e-12) {
            return new Fit(means[0].D, means[0].T, means[0].P, 0, 0, 0, 0, 0, double.PositiveInfinity);
        }

        double ss = 0, sx = 0, st = 0, sp = 0;
        double tt = 0, tp = 0, pp = 0, xx = 0, xt = 0, xp = 0;
        for (var i = 0; i < n; i++) {
            ref var mean = ref means[points[i].Group];
            var t = points[i].Response[tau] - mean.T - dt / dd * decay[i];
            var p = points[i].Position - mean.P - dp / dd * decay[i];
            tt += t * t;
            tp += t * p;
            pp += p * p;
            if (removeTime) {
                var x = points[i].Minutes - mean.Time - dx / dd * decay[i];
                xx += x * x;
                xt += x * t;
                xp += x * p;
                if (slowMinutes > 0) {
                    var tail = slow[i] - ds / dd * decay[i];
                    ss += tail * tail;
                    sx += tail * x;
                    st += tail * t;
                    sp += tail * p;
                }
            }
        }

        if (removeTime && xx > 1e-10) {
            tt -= xt * xt / xx;
            tp -= xt * xp / xx;
            pp -= xp * xp / xx;
            if (slowMinutes > 0) {
                // Remove the same time trend from the second decay, then
                // project both observables off its independent component.
                ss -= sx * sx / xx;
                st -= sx * xt / xx;
                sp -= sx * xp / xx;
                if (ss > 1e-12) {
                    tt -= st * st / ss;
                    tp -= st * sp / ss;
                    pp -= sp * sp / ss;
                }
            }
        }

        var slope = fitTemperature && tt > 1e-9 ? tp / tt : 0;
        return new Fit(means[0].D, means[0].T, means[0].P, dd, dt / dd, dp / dd, tt, slope, Math.Max(0, pp - slope * tp));
    }

    private static double SpanOfAir(FocusPoint[] points) =>
        points.Max(point => point.Air) - points.Min(point => point.Air);

    // Competing model with no cooling: per-filter offset + linear mechanical
    // drift + immediate air response. Air may itself be linear in time.
    private static double Baseline(FocusPoint[] points) {
        Span<Means> means = stackalloc Means[MaxGroups];
        means.Clear();
        foreach (var point in points) {
            ref var mean = ref means[point.Group];
            mean.Time += point.Minutes;
            mean.T += point.Air;
            mean.P += point.Position;
            mean.Count++;
        }

        double xx = 0, xp = 0, xt = 0, tt = 0, tp = 0, pp = 0;
        foreach (var point in points) {
            ref var mean = ref means[point.Group];
            var x = point.Minutes - mean.Time / mean.Count;
            var t = point.Air - mean.T / mean.Count;
            var p = point.Position - mean.P / mean.Count;
            xx += x * x;
            xp += x * p;
            xt += x * t;
            tt += t * t;
            tp += t * p;
            pp += p * p;
        }

        if (xx > 1e-12) {
            tt -= xt * xt / xx;
            tp -= xt * xp / xx;
            pp -= xp * xp / xx;
        }

        return Math.Max(0, tt > 1e-10 ? pp - tp * tp / tt : pp);
    }

    public static FocusPoint[] Combine(IEnumerable<FocusPoint[]> tracks) {
        var groups = tracks.Where(t => t.Length >= 2).OrderByDescending(t => t.Length)
            .Take(MaxGroups).ToArray();
        if (groups.Length < 2) {
            return [];
        }

        return groups.SelectMany((points, group) => points.Select(p => p with { Group = group }))
            .OrderBy(p => p.Minutes).ToArray();
    }

    private static int OffsetCount(FocusPoint[] points) => points.Select(p => p.Group).Distinct().Count();

    private static bool ExplainsChanges(FocusPoint[] points, int tau, Fit fit) {
        // A random walk can fit the levels well while predicting its increments
        // poorly. Compare adjacent runs within each filter so offsets cancel.
        Span<int> previous = stackalloc int[MaxGroups];
        previous.Fill(-1);
        var amplitude = fit.PositionOnDecay - fit.Slope * fit.TemperatureOnDecay;
        double signal = 0, residual = 0;
        for (var i = 0; i < points.Length; i++) {
            var point = points[i];
            var prior = previous[point.Group];
            previous[point.Group] = i;
            if (prior < 0) {
                continue;
            }

            var last = points[prior];
            var delta = Math.Exp(-(point.Minutes - points[0].Minutes) / tau)
                - Math.Exp(-(last.Minutes - points[0].Minutes) / tau);
            var expected = amplitude * delta + fit.Slope * (point.Response[tau] - last.Response[tau]);
            var error = point.Position - last.Position - expected;
            signal += expected * expected;
            residual += error * error;
        }

        return signal > 4 * residual;
    }

    public static CoolingRange? EstimateMinutes(FocusPoint[] points) {
        if (points.Length < MinimumRuns) {
            return null;
        }

        // Bound the jackknife cost on small hosts. Keep the early transient and
        // spread the remaining observations across a long series.
        if (points.Length > 32) {
            points = [.. points.Take(16), .. Enumerable.Range(1, 16)
                .Select(i => points[15 + i * (points.Length - 16) / 16])];
        }

        var offsets = OffsetCount(points);
        if (points.Select(p => p.Minutes).Distinct().Count() < MinimumRuns
            || points.Length - offsets < 6) {
            return null;
        }

        var baseline = Baseline(points);
        if (baseline <= 1e-8) {
            return null;
        }

        var useTemperature = SpanOfAir(points) >= MinimumSpan;
        Span<double> errors = stackalloc double[ResponseSize];
        var best = FirstTrial;
        for (var tau = FirstTrial; tau < ResponseSize; tau++) {
            errors[tau] = Project(points, tau, useTemperature).Error;
            if (errors[tau] < errors[best]) {
                best = tau;
            }
        }

        if (best is < MinimumMinutes or > MaximumMinutes
            || points[^1].Minutes - points[0].Minutes < best || errors[best] > baseline / 2) {
            return null;
        }

        // Profile residual sum of squares. A fixed per-point noise floor prevents
        // overconfidence for rounded AF positions without penalizing a long plateau.
        var df = points.Length - offsets - (useTemperature ? 3 : 2);
        var noise = Math.Max(NoiseFloor, Math.Sqrt(errors[best] / df));
        var margin = Math.Pow(Critical(df) * noise, 2);
        if (baseline - errors[best] <= margin) {
            return null;
        }

        int lower = best, upper = best;
        for (var tau = MinimumMinutes; tau <= MaximumMinutes; tau++) {
            if (errors[tau] <= errors[best] + margin) {
                lower = Math.Min(lower, tau);
                upper = Math.Max(upper, tau);
            }
        }

        var range = new CoolingRange(best, lower, upper);
        if (!range.Narrow || !ExplainsChanges(points, best, Project(points, best, useTemperature))) {
            return null;
        }

        // A single AF must not be the only evidence for curvature, or determine
        // the time constant by itself. Include omission fits in the safety range.
        var subset = new FocusPoint[points.Length - 1];
        for (var omit = 0; omit < points.Length; omit++) {
            Array.Copy(points, subset, omit);
            Array.Copy(points, omit + 1, subset, omit, subset.Length - omit);
            var without = Baseline(subset);
            var omitted = Project(subset, best, useTemperature);
            if (without - omitted.Error <= margin || omitted.Error >= without * 0.75) {
                return null;
            }

            var winner = FirstTrial;
            var minimum = double.PositiveInfinity;
            for (var tau = FirstTrial; tau < ResponseSize; tau++) {
                var error = Project(subset, tau, useTemperature).Error;
                if (error < minimum) {
                    minimum = error;
                    winner = tau;
                }
            }

            if (winner is < MinimumMinutes or > MaximumMinutes || Math.Abs(winner - best) > 0.3 * best) {
                return null;
            }

            lower = Math.Min(lower, winner);
            upper = Math.Max(upper, winner);
        }

        return new CoolingRange(best, lower, upper);
    }

    public static SlopeEstimate? SettledSlope(FocusPoint[] points, CoolingRange? local, int cutoff) {
        var late = points.Where(p => p.Minutes >= cutoff).ToArray();
        if (late.Length < MinimumRuns || SpanOfAir(late) < MinimumSpan - 1e-9
            || late.Select(p => p.Minutes).Distinct().Count() < MinimumRuns) {
            return null;
        }

        // A past night's tau may extend the exclusion window, but cannot narrow
        // the set of possible responses without evidence in this series.
        var lower = local?.Lower ?? MinimumMinutes;
        var upper = local?.Upper ?? MaximumMinutes;
        var center = local?.Minutes ?? (lower + upper) / 2;
        var reference = Project(late, center, true, removeTime: true);
        var df = late.Length - OffsetCount(late) - 3;
        if (df < 4) {
            return null;
        }

        double uncertainty = 0;
        for (var tau = lower; tau <= upper; tau++) {
            var fit = Project(late, tau, true, removeTime: true);
            var change = Math.Abs(fit.Slope - reference.Slope);
            if (fit.TemperatureVariance < MinimumVariance || change > 0.05 * Math.Abs(reference.Slope)) {
                return null;
            }

            var interval = Critical(df) * fit.Noise(df) / Math.Sqrt(fit.TemperatureVariance);
            uncertainty = Math.Max(uncertainty, change + interval);
        }

        // A narrow interval for the fast component does not rule out a
        // slower transient. Probe tails at least twice as slow as the main
        // response, with one fewer degree of freedom for their amplitude.
        foreach (var slow in SlowTrials) {
            if (slow < 2 * center) {
                continue;
            }

            var fit = Project(late, center, true, removeTime: true, slowMinutes: slow);
            if (fit.TemperatureVariance < MinimumVariance) {
                return null;
            }

            var change = Math.Abs(fit.Slope - reference.Slope);
            var interval = Critical(df - 1) * fit.Noise(df - 1) / Math.Sqrt(fit.TemperatureVariance);
            uncertainty = Math.Max(uncertainty, change + interval);
        }

        if (uncertainty > 0.25 * Math.Abs(reference.Slope)) {
            return null;
        }

        // Reject a slope determined by a single position or temperature excursion.
        var subset = new FocusPoint[late.Length - 1];
        for (var i = 0; i < late.Length; i++) {
            Array.Copy(late, subset, i);
            Array.Copy(late, i + 1, subset, i, subset.Length - i);
            var fit = Project(subset, center, true, removeTime: true);
            if (fit.TemperatureVariance < MinimumVariance
                || Math.Abs(fit.Slope - reference.Slope) > 0.15 * Math.Abs(reference.Slope)) {
                return null;
            }
        }

        return new SlopeEstimate(reference.Slope, uncertainty, late.Length, lower, upper);
    }

    public static Forecast? Predict(FocusPoint[] points, CoolingRange range, SlopeEstimate? slope,
        double minutes, double[] response) {
        if (points.Length < 4 || points[^1].Minutes - points[0].Minutes < range.Upper / 2d) {
            return null;
        }

        // Fit a level as well as an amplitude. Anchoring to the last AF would pass
        // its full measurement error through to every prediction.
        var n = points.Length;
        var positions = new List<(double Position, double Width)>();
        for (var tau = range.Lower; tau <= range.Upper; tau++) {
            var fit = Project(points, tau, slope != null);
            if (fit.DecayVariance <= 1e-10) {
                return null;
            }

            var d = Math.Exp(-(minutes - points[0].Minutes) / tau) - fit.MeanDecay;
            var t = response[tau] - fit.MeanTemperature - d * fit.TemperatureOnDecay;
            var leverage = 1d / n + d * d / fit.DecayVariance;
            // Without a validated k a forecast is identifiable only if the
            // temperature contribution cancels, including at the target time.
            if (slope == null && (fit.TemperatureVariance > 1e-10 || Math.Abs(t) > 1e-6)) {
                return null;
            }

            if (leverage > 1) {
                return null;
            }

            var k = slope?.Value ?? 0;
            var df = n - 2;
            var error = fit.Error + (k - fit.Slope) * (k - fit.Slope) * fit.TemperatureVariance;

            if (tau == range.Minutes) {
                // Withhold a forecast when a single bad measurement dominates the fit.
                foreach (var point in points) {
                    var decay = Math.Exp(-(point.Minutes - points[0].Minutes) / tau) - fit.MeanDecay;
                    var residualT = point.Response[tau] - fit.MeanTemperature - decay * fit.TemperatureOnDecay;
                    var residual = point.Position - fit.MeanPosition - decay * fit.PositionOnDecay - k * residualT;
                    // Studentize against the fit with this point removed. An early
                    // AF can have high leverage and hide its own error in the fit.
                    var weight = 1d / n + decay * decay / fit.DecayVariance;
                    if (weight >= 1 - 1e-9) {
                        return null;
                    }

                    var deleted = residual * residual / (1 - weight);
                    var otherVariance = Math.Max(NoiseFloor * NoiseFloor, (error - deleted) / (df - 1));
                    if (deleted > 16 * otherVariance) {
                        return null;
                    }
                }
            }

            var width = Critical(df) * Math.Max(NoiseFloor, Math.Sqrt(error / df)) * Math.Sqrt(1 + leverage)
                + Math.Abs(t) * (slope?.Uncertainty ?? 0);
            positions.Add((fit.MeanPosition + d * fit.PositionOnDecay + k * t, width));
        }

        var value = positions[range.Minutes - range.Lower].Position;
        var uncertainty = positions.Max(p => Math.Abs(p.Position - value) + p.Width);
        var span = points.Max(p => p.Position) - points.Min(p => p.Position);
        if (uncertainty > Math.Max(6 * NoiseFloor, span) || !double.IsFinite(uncertainty)
            || !double.IsFinite(value) || value < 0 || value >= int.MaxValue) {
            return null;
        }

        return new Forecast(value, uncertainty);
    }
}
