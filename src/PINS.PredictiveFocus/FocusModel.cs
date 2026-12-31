namespace PINS.PredictiveFocus;

internal sealed record Observation(
    DateTimeOffset Time, string Filter, double Temperature, double Position,
    double? Predicted, double? Direct, double? PredictionUncertaintySteps = null) {

    public double? Error => Predicted - Position;
}

internal sealed record BootStamp(Guid Id, long ElapsedTicks);

internal sealed record SeriesFit(Guid Id, DateTimeOffset Started, CoolingRange? Cooling,
    Dictionary<string, SlopeEstimate> Filters, BootStamp? Stamp = null) {

    public bool Valid() => Id != Guid.Empty && Started != default && Filters != null
        && (Stamp == null || (Stamp.Id != Guid.Empty && Stamp.ElapsedTicks >= 0))
        && (Cooling != null ? Cooling.Valid() : Filters.Count > 0)
        && Filters.Values.All(f => f != null && f.Valid());
}

internal sealed class FocusModel {
    internal const int HistoryLimit = 12;
    internal const int MaxPoints = 256;
    private readonly Dictionary<string, Track> tracks = new();
    private readonly double[] response = new double[ThermalFit.ResponseSize];
    private readonly Queue<(DateTimeOffset Time, double Air)> recent = new();
    private readonly Dictionary<string, SlopeEstimate?> coefficients = new();
    private SeriesFit[] previous;
    private CoolingRange? learned;
    private CoolingRange? current;
    private bool conflictingFilters;
    private BootStamp? firstStamp;
    private DateTimeOffset firstSample;
    private DateTimeOffset? lastSample;
    private double air;

    public FocusModel(SeriesFit[]? history = null) {
        previous = history ?? [];
        History = previous;
        learned = Consensus(previous);
    }

    public Guid SeriesId { get; private set; } = Guid.NewGuid();

    public SeriesFit[] History { get; private set; }

    public int? CoolingMinutes => conflictingFilters ? null : learned?.Minutes;

    private static double Median(IEnumerable<double> estimates) {
        var sorted = estimates.Order().ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }

    private static CoolingRange? Consensus(IEnumerable<SeriesFit> history) {
        var estimates = history.Select(s => s.Cooling).OfType<CoolingRange>().ToArray();
        if (estimates.Length == 0) {
            return null;
        }

        var center = (int)Math.Round(Median(estimates.Select(x => (double)x.Minutes)));
        var agreeing = estimates.Where(x => x.Lower <= center && center <= x.Upper).ToArray();
        if (agreeing.Length <= estimates.Length / 2) {
            return null;
        }

        return new CoolingRange(center,
            (int)Math.Floor(Median(agreeing.Select(x => (double)x.Lower))),
            (int)Math.Ceiling(Median(agreeing.Select(x => (double)x.Upper))));
    }

    private CoolingRange? RangeFor(string filter) =>
        tracks.GetValueOrDefault(filter)?.Cooling ?? current ?? (conflictingFilters ? null : learned);

    public SlopeEstimate? Coefficient(string filter) {
        if (coefficients.TryGetValue(filter, out var cached)) {
            return cached;
        }

        // Re-evaluate compatibility after every series update. A night with a
        // large temperature swing must not outweigh many independent nights.
        var active = RangeFor(filter);
        if (active == null && (conflictingFilters || History.Any(s => s.Cooling != null))) {
            return null;
        }

        var fits = History.Select(s => s.Filters.GetValueOrDefault(filter)).OfType<SlopeEstimate>()
            .Where(s => s.Supports(active))
            .ToArray();
        if (fits.Length == 0) {
            return coefficients[filter] = null;
        }

        var value = Median(fits.Select(s => s.Value));
        var width = Median(fits.Select(s => s.Uncertainty + Math.Abs(s.Value - value)));
        if (width > 0.25 * Math.Abs(value)) {
            return coefficients[filter] = null;
        }

        return coefficients[filter] = new SlopeEstimate(value, width, fits.Sum(s => s.Count),
            fits.Min(s => s.LowerTau), fits.Max(s => s.UpperTau));
    }

    // A rapid probe change (e.g. opening the observatory) starts a new transient
    // even if the device has remained connected for hours.
    public bool Sample(DateTimeOffset now, double temperature, BootStamp? stamp = null) {
        while (recent.Count > 0 && now - recent.Peek().Time > TimeSpan.FromMinutes(5)) {
            recent.Dequeue();
        }

        var jump = recent.Any(s => Math.Abs(temperature - s.Air) >= 3);
        if (jump) {
            previous = History;
            tracks.Clear();
            recent.Clear();
            SeriesId = Guid.NewGuid();
            current = null;
            conflictingFilters = false;
            coefficients.Clear();
            lastSample = null;
        }

        if (lastSample is null) {
            firstSample = now;
            firstStamp = stamp;
            Array.Fill(response, temperature);
        } else if (now > lastSample) {
            ThermalFit.Advance(response, (now - lastSample.Value).TotalMinutes, air, temperature);
        }

        recent.Enqueue((now, temperature));
        air = temperature;
        lastSample = now;
        return jump;
    }

    public Forecast? Predict(string filter) {
        if (!tracks.TryGetValue(filter, out var track) || lastSample == null) {
            return null;
        }

        var range = RangeFor(filter);
        if (range == null) {
            return null;
        }

        var minutes = (lastSample.Value - firstSample).TotalMinutes;
        return ThermalFit.Predict(track.Points, range, Coefficient(filter), minutes, response);
    }

    public Observation Observe(DateTimeOffset now, string filter, double position) {
        if (!tracks.TryGetValue(filter, out var track)) {
            track = new Track();
            tracks.Add(filter, track);
        }

        // Score the previous forecast before this result can influence any fit.
        var direct = track.Points.Length == 0 ? null
            : track.Points[^1].Position + Coefficient(filter)?.Value * (air - track.Points[^1].Air);
        var forecast = Predict(filter);
        var observation = new Observation(now, filter, air, position,
            forecast?.Position, direct, forecast?.Uncertainty);

        var minutes = (now - firstSample).TotalMinutes;
        track.Append(new FocusPoint(minutes, air, position, (double[])response.Clone()));
        Refit();
        return observation;
    }

    private CoolingRange? CurrentRange() {
        var ranges = tracks.Values.Select(t => t.Cooling).OfType<CoolingRange>().ToArray();
        conflictingFilters = false;
        if (ranges.Length == 0) {
            // Alternating filters can reveal the transient before any single
            // filter has enough measurements to identify it.
            return ThermalFit.EstimateMinutes(ThermalFit.Combine(tracks.Values.Select(t => t.Points)));
        }

        var lower = ranges.Min(r => r.Lower);
        var upper = ranges.Max(r => r.Upper);
        var commonLower = ranges.Max(r => r.Lower);
        var commonUpper = ranges.Min(r => r.Upper);
        if (commonLower <= commonUpper) {
            var median = (int)Math.Round(Median(ranges.Select(r => (double)r.Minutes)));
            var range = new CoolingRange(Math.Clamp(median, commonLower, commonUpper), lower, upper);
            if (range.Narrow) {
                return range;
            }
        }

        // Do not turn two incompatible fits into a single instrument calibration.
        conflictingFilters = true;
        return null;
    }

    private Dictionary<string, SlopeEstimate> FitFilters(int cutoff) {
        var filters = new Dictionary<string, SlopeEstimate>();
        foreach (var (filter, track) in tracks) {
            var estimate = ThermalFit.SettledSlope(track.Points, current, cutoff);
            if (estimate != null) {
                filters.Add(filter, estimate);
            }
        }

        if (current == null || filters.Count == tracks.Count || tracks.Count < 2) {
            return filters;
        }

        // A well sampled filter may still support a sparse one. Keep each
        // individual fit, and never rescue a failed full fit by pooling it.
        var candidates = tracks.Select(t => (t.Key, Late: t.Value.Points.Where(p => p.Minutes >= cutoff).ToArray()))
            .Where(t => t.Late.Length >= 3 && (t.Late.Length < ThermalFit.MinimumRuns || filters.ContainsKey(t.Key)))
            .Take(ThermalFit.MaxGroups).ToArray();
        if (!candidates.Any(t => t.Late.Length < ThermalFit.MinimumRuns)) {
            return filters;
        }

        var perFilter = MaxPoints / candidates.Length;
        var joint = ThermalFit.Combine(candidates.Select(t => t.Late.TakeLast(perFilter).ToArray()));
        var shared = ThermalFit.SettledSlope(joint, current, cutoff);
        if (shared != null && filters.Values.All(f =>
            Math.Abs(f.Value - shared.Value) <= f.Uncertainty + shared.Uncertainty)) {
            foreach (var (filter, _) in candidates) {
                filters.TryAdd(filter, shared);
            }
        }

        return filters;
    }

    private bool SameWindow(SeriesFit fit) {
        var window = TimeSpan.FromHours(12);
        if (firstStamp != null && fit.Stamp?.Id == firstStamp.Id) {
            return Math.Abs(firstStamp.ElapsedTicks - fit.Stamp.ElapsedTicks) < window.Ticks;
        }

        return (firstSample - fit.Started).Duration() < window;
    }

    private void Refit() {
        current = CurrentRange();
        var prior = Consensus(previous);
        // An unresolved split between past windows is not evidence that the
        // telescope cools quickly. Retain the slowest bound until they agree.
        var priorUpper = prior?.Upper ?? previous.Select(s => s.Cooling?.Upper ?? 0).DefaultIfEmpty().Max();
        var upper = Math.Max(priorUpper, current?.Upper ?? 0);
        var sameNight = previous.LastOrDefault(SameWindow);

        // Keep historical fits across reboots. Only independently timed
        // windows can shorten the minimum on a host without a reliable RTC.
        var confirmed = current != null && previous.Count(s => !SameWindow(s)
            && s.Stamp?.Id == firstStamp?.Id && s.Cooling != null && s.Cooling.Overlaps(current)) >= 2;
        var cutoff = Math.Max(confirmed ? 0 : 120, 3 * upper);
        var filters = conflictingFilters ? [] : FitFilters(cutoff);

        // Always start with the preceding windows. Re-fitting must be able to
        // withdraw an earlier, now contradicted contribution from this series.
        History = previous;
        if (current != null || filters.Count > 0) {
            var contribution = WindowContribution(sameNight, filters);
            if (contribution != null) {
                History = previous.Where(s => s != sameNight).Append(contribution).TakeLast(HistoryLimit).ToArray();
            }
        }

        learned = Consensus(History);
        coefficients.Clear();
    }

    private SeriesFit? WindowContribution(SeriesFit? earlier, Dictionary<string, SlopeEstimate> filters) {
        var cooling = current ?? earlier?.Cooling;
        if (earlier != null) {
            if (current != null && earlier.Cooling != null && !earlier.Cooling.Overlaps(current)) {
                // Incompatible restarts are alternatives, never independent votes.
                // Prefer a complete calibration, then the tighter relative range.
                if (earlier.Filters.Count > filters.Count || (earlier.Filters.Count == filters.Count
                    && RelativeWidth(earlier.Cooling) <= RelativeWidth(current))) {
                    return null;
                }
            } else {
                foreach (var (filter, slope) in earlier.Filters) {
                    if (slope.Supports(cooling)) {
                        filters.TryAdd(filter, slope);
                    }
                }
            }
        }

        return new SeriesFit(SeriesId, earlier?.Started ?? firstSample, cooling, filters,
            earlier != null ? earlier.Stamp : firstStamp);
    }

    private static double RelativeWidth(CoolingRange range) => (double)(range.Upper - range.Lower) / range.Minutes;

    private sealed class Track {
        public FocusPoint[] Points { get; private set; } = [];

        public CoolingRange? Cooling { get; private set; }

        public void Append(FocusPoint point) {
            if (Points.Length > 0 && point.Minutes == Points[^1].Minutes) {
                Points[^1] = point;
            } else if (Points.Length == MaxPoints) {
                Points = [.. Points[1..], point];
                return;
            } else {
                Points = [.. Points, point];
            }

            Cooling = ThermalFit.EstimateMinutes(Points);
        }
    }
}
