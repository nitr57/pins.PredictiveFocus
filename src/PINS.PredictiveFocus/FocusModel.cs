using System.Text.Json.Serialization;

namespace PINS.PredictiveFocus;

// Each instrument learns a slope from same-filter changes only. Never persist an absolute
// focus position as the starting point of a new connection.
internal sealed class Calibration {
    [JsonRequired]
    public double SumSquaredTemperature { get; set; }

    [JsonRequired]
    public double SumTemperaturePosition { get; set; }

    public double? Slope => SumSquaredTemperature > 0
        ? SumTemperaturePosition / SumSquaredTemperature
        : null;

    public void Add(double temperatureVariance, double covariance) {
        SumSquaredTemperature += temperatureVariance;
        SumTemperaturePosition += covariance;
    }
}

internal sealed record Observation(
    DateTimeOffset Time, string Filter, double Temperature, double Position,
    double? Predicted, double? Direct) {

    public double? Error => Predicted - Position;
}

internal sealed class FocusModel {
    // First-order response to a linearly changing probe temperature. Time is in minutes.
    // The unknown initial excess decays separately and is fitted from earlier AF runs.
    internal const double Tau = 10;
    private readonly Dictionary<string, Track> tracks = new();
    private DateTimeOffset? lastSample;
    private double air;
    private double effective;

    public void Sample(DateTimeOffset now, double temperature) {
        if (lastSample is null) {
            effective = temperature;
        } else if (now > lastSample) {
            var z = (now - lastSample.Value).TotalMinutes / Tau;
            effective = temperature + (effective - air) * Math.Exp(-z)
                + (temperature - air) * double.ExpM1(-z) / z;
        }

        air = temperature;
        lastSample = now;
    }

    public double? Predict(string filter, Calibration calibration) {
        if (lastSample is null || !tracks.TryGetValue(filter, out var track)) {
            return null;
        }

        return track.Predict(lastSample.Value, effective, calibration.Slope);
    }

    public Observation Observe(DateTimeOffset now, string filter, double position, Calibration calibration) {
        if (!tracks.TryGetValue(filter, out var track)) {
            track = new Track(now);
            tracks.Add(filter, track);
        }

        // Score the previous fit before the new position can affect either estimate.
        var observation = new Observation(now, filter, air, position,
            Predict(filter, calibration), track.Direct(air, calibration.Slope));

        track.Learn(now, air, effective, position, calibration);
        return observation;
    }

    private sealed class Track(DateTimeOffset start) {
        private int count;
        private double meanDecay, meanEffective, meanPosition;
        private double decayVariance, decayTemperature, decayPosition;
        private double lastDecay, lastEffective, lastAir, lastPosition;
        private double meanAir, minimumAir, maximumAir;
        private double pendingVariance, pendingCovariance;

        public double? Direct(double temperature, double? slope) {
            return count == 0 ? null : lastPosition + slope * (temperature - lastAir);
        }

        public double? Predict(DateTimeOffset now, double temperature, double? slope) {
            if (count < 2) {
                return null;
            }

            // Regress the residual position against exp(-t/tau), with an intercept.
            // At constant air temperature only the decaying term can be identified.
            var k = slope ?? 0;
            var amplitude = decayVariance > 1e-8
                ? (decayPosition - k * decayTemperature) / decayVariance
                : 0;
            var decay = Math.Exp(-(now - start).TotalMinutes / Tau);
            return lastPosition + k * (temperature - lastEffective) + amplitude * (decay - lastDecay);
        }

        public void Learn(DateTimeOffset now, double temperature, double filtered, double position, Calibration calibration) {
            // Pool within-session centered sums. A new zero point or filter offset
            // never contributes to the slope. Require a 0.3 °C span to limit probe quantization noise.
            minimumAir = count == 0 ? temperature : Math.Min(minimumAir, temperature);
            maximumAir = count == 0 ? temperature : Math.Max(maximumAir, temperature);
            var deltaAir = temperature - meanAir;
            count++;
            lastDecay = Math.Exp(-(now - start).TotalMinutes / Tau);
            lastEffective = filtered;
            lastPosition = position;
            lastAir = temperature;

            var delta = lastDecay - meanDecay;
            meanDecay += delta / count;
            meanEffective += (filtered - meanEffective) / count;
            meanPosition += (position - meanPosition) / count;
            meanAir += deltaAir / count;
            pendingVariance += deltaAir * (temperature - meanAir);
            pendingCovariance += deltaAir * (position - meanPosition);
            if (maximumAir - minimumAir >= 0.3 - 1e-9) {
                calibration.Add(pendingVariance, pendingCovariance);
                pendingVariance = pendingCovariance = 0;
            }

            decayVariance += delta * (lastDecay - meanDecay);
            decayTemperature += delta * (filtered - meanEffective);
            decayPosition += delta * (position - meanPosition);
        }
    }
}
