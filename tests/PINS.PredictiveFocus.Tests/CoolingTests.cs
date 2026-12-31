using NUnit.Framework;
using System.Text.Json;

namespace PINS.PredictiveFocus;

public class CoolingTests {
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    [TestCase(5, 400)]
    [TestCase(15, -350)]
    [TestCase(60, 400)]
    [TestCase(120, 600)]
    [TestCase(180, 400)]
    [TestCase(240, 400)]
    public void LearnsSlowDriftEvenAfterProbeHasSettled(int tau, int offset) {
        var model = new FocusModel();
        double Position(double minute) => 5000 + offset * Math.Exp(-minute / tau);

        // A probe that was at 20 C in the car has reached 0 C by the first AF.
        model.Sample(Start, 20);
        for (var i = 0; i <= 8; i++) {
            var minute = 5 + i * tau / 4d;
            var now = Start.AddMinutes(minute);
            model.Sample(now, 0);
            model.Observe(now, "L", Position(minute));
            if (i < 7) {
                Assert.That(model.CoolingMinutes, Is.Null);
            }
        }

        Assert.That(model.CoolingMinutes, Is.EqualTo(tau));
        Assert.That(model.History, Has.Length.EqualTo(1));
        Assert.That(model.Coefficient("L")?.Value, Is.Null);
        var next = 5 + 2.5 * tau;
        model.Sample(Start.AddMinutes(next), 0);
        Assert.That(model.Predict("L")?.Position, Is.EqualTo(Position(next)).Within(1e-7));
    }

    [TestCase(60, 800, -45)]
    [TestCase(90, -400, 25)]
    public void LinearRampRevealsCoolingButCannotDisambiguateSlopeAndTimeDrift(int tau, int excess, int slope) {
        var model = new FocusModel();
        // Closed-form solution for a ramp. The constant lag goes into the intercept.
        for (var i = 0; i <= 24; i++) {
            var minute = i * tau / 4d;
            var now = Start.AddMinutes(minute);
            var air = 5 - minute / 30;
            var position = 10000 + slope * air + excess * Math.Exp(-minute / tau);
            model.Sample(now, air);
            model.Observe(now, "L", position);
            if (minute < 3 * tau) {
                Assert.That(model.Coefficient("L")?.Value, Is.Null);
            }
        }

        Assert.That(model.CoolingMinutes, Is.EqualTo(tau));
        Assert.That(model.Coefficient("L")?.Value, Is.Null);
        Assert.That(model.History, Has.Length.EqualTo(1));
    }

    [Test]
    public void ProbeDropAndEarlyFocusingNeverChangeAnExistingSlope() {
        var model = new FocusModel([TestSeries.Known(75, -30)]);
        for (var i = 0; i <= 8; i++) {
            var now = Start.AddMinutes(i * 15);
            model.Sample(now, 20 * Math.Exp(-i * 3d));
            model.Observe(now, "L", 5000 + 300 * Math.Exp(-i / 5d));
            Assert.That(model.Coefficient("L")?.Value, Is.EqualTo(-30));
            Assert.That(model.History.Count(s => s.Filters.ContainsKey("L")), Is.EqualTo(1));
        }
    }

    [Test]
    public void StraightOrNoisyFlatSeriesCannotInventCooling() {
        foreach (var rate in new[] { 0, 10 }) {
            var model = new FocusModel();
            for (var i = 0; i < 18; i++) {
                var now = Start.AddMinutes(15 * i);
                model.Sample(now, 0);
                model.Observe(now, "L", 12000 + i * rate + (i % 2));
            }

            Assert.That(model.CoolingMinutes, Is.Null);
            Assert.That(model.Coefficient("L")?.Value, Is.Null);
        }
    }

    [Test]
    public void SingleBadFirstMeasurementDoesNotLookLikeFastCooling() {
        var model = new FocusModel();
        for (var i = 0; i < 10; i++) {
            var now = Start.AddMinutes(i * 15);
            model.Sample(now, 0);
            model.Observe(now, "L", i == 0 ? 5400 : 5000);
        }

        Assert.That(model.CoolingMinutes, Is.Null);
    }

    [Test]
    public void IrregularNoisyRunsRevealLongCoolingDespiteFastProbeAndFallingAir() {
        var model = new FocusModel();
        var times = new[] { 0, 9, 21, 33, 56, 76, 101, 135, 162, 200, 245, 270, 291, 330, 361, 410, 477 };
        model.Sample(Start.AddMinutes(-5), 20);
        for (var i = 0; i < times.Length; i++) {
            var minutes = times[i];
            var now = Start.AddMinutes(minutes);
            var air = -minutes / 60d;
            var noise = (i * 13 % 5) - 2;
            var position = Math.Round(10000 + 45 * air + 900 * Math.Exp(-minutes / 90d)) + noise;
            model.Sample(now, air);
            model.Observe(now, "L", position);
        }

        Assert.That(model.CoolingMinutes, Is.EqualTo(90).Within(5));
        Assert.That(model.Coefficient("L")?.Value, Is.Null);
    }

    [Test]
    public void LongUnresolvedDriftCannotTeachASlopeFromAShortTemperatureRamp() {
        var model = new FocusModel();
        for (var i = 0; i <= 11; i++) {
            var now = Start.AddMinutes(20 * i);
            model.Sample(now, -i);
            model.Observe(now, "L", 5000 + 1000 * Math.Exp(-i / 12d));
        }

        Assert.That(model.CoolingMinutes, Is.Null);
        Assert.That(model.Coefficient("L")?.Value, Is.Null);
    }

    [Test]
    public void IndependentNightsContributeOnceAndUseABoundedMedian() {
        var model = new FocusModel([TestSeries.Known(15), .. Enumerable.Range(0, 11).Select(_ => TestSeries.Known(60))]);
        for (var i = 0; i < 10; i++) {
            var now = Start.AddMinutes(i * 30);
            model.Sample(now, 0);
            model.Observe(now, "L", 5000 + 500 * Math.Exp(-i / 4d));
        }

        Assert.That(model.History.Select(f => f.Cooling?.Minutes), Is.EqualTo(Enumerable.Repeat(60, 11).Append(120)));
        Assert.That(model.CoolingMinutes, Is.EqualTo(60));
    }

    [Test]
    public void SharesTimeAcrossFiltersButNeverSharesOffsetsOrFutureMeasurements() {
        var model = new FocusModel();
        for (var i = 0; i <= 8; i++) {
            var now = Start.AddMinutes(i * 30);
            model.Sample(now, 0);
            model.Observe(now, "L", 5000 + 400 * Math.Exp(-i / 2d));
        }

        Assert.That(model.CoolingMinutes, Is.EqualTo(60));
        for (var i = 0; i <= 5; i++) {
            var now = Start.AddMinutes(270 + i * 30);
            model.Sample(now, 0);
            var position = 9000 - 120 * Math.Exp(-i / 2d);
            var score = model.Observe(now, "R", i == 5 ? position + 5 : position);
            if (i == 5) {
                Assert.That(score.Error, Is.EqualTo(-5).Within(1e-7));
            } else if (i < 4) {
                Assert.That(score.Predicted, Is.Null);
            }
        }
    }

    [Test]
    public void RestoresPerTelescopeTimeWithoutReusingThePreviousNightsOffset() {
        var root = Directory.CreateTempSubdirectory();
        try {
            var id = Guid.NewGuid();
            LearningSession Open(string name) => new(root.FullName, id, "A", e => Assert.Fail(e.Message), name);
            var first = Open("Refractor");
            for (var i = 0; i < 10; i++) {
                first.Record(new Reading(id, "A", Start.AddMinutes(15 * i), 0,
                    "L", 5000 + 400 * Math.Exp(-i / 4d), "Refractor"));
            }

            var reading = new Reading(id, "A", Start.AddDays(1), 0, "L", 9000, "Refractor");
            var next = Open("Refractor").Record(reading);
            Assert.That(next.CoolingTimeConstantMinutes, Is.EqualTo(60));
            Assert.That(next.Prediction, Is.Null);
            Assert.That(next.History, Has.Length.EqualTo(11));
            var other = Open("Reflector").Record(reading with { Telescope = "Reflector" });
            Assert.That(other.CoolingTimeConstantMinutes, Is.Null);
            Assert.That(other.History, Has.Length.EqualTo(1));
        } finally {
            root.Delete(true);
        }
    }

    [TestCase(1)]
    [TestCase(2)]
    public void OldScoresSurviveButLegacyCoefficientsDoNotSeedNewCalibration(int version) {
        var root = Directory.CreateTempSubdirectory();
        try {
            var id = Guid.NewGuid();
            LearningSession Open() => new(root.FullName, id, "A", e => Assert.Fail(e.Message));
            Open();
            var device = root.GetDirectories("*", SearchOption.AllDirectories).Single(d => d.Parent!.Name == id.ToString("N"));
            var path = Path.Combine(device.FullName, $"model-v{version}.json");
            var json = JsonSerializer.Serialize(new {
                CoolingMinutes = version == 2 ? new[] { 10 } : null,
                Filters = new { L = new { SumSquaredTemperature = 2, SumTemperaturePosition = 9999 } },
                History = new[] { new Observation(Start, "L", 0, 500, null, null) }
            });
            File.WriteAllText(path, json);
            var reading = new Reading(id, "A", Start.AddDays(1), 0, "L", 1000);
            var status = Open().Record(reading);
            Assert.That(status.History, Has.Length.EqualTo(2));
            Assert.That(status.CoolingTimeConstantMinutes, Is.Null);
            Assert.That(status.Coefficient, Is.Null);
            Assert.That(status.Prediction, Is.Null);
            Assert.That(File.ReadAllText(path), Is.EqualTo(json));
            Assert.That(Open().Record(reading).History, Has.Length.EqualTo(3));
        } finally {
            root.Delete(true);
        }
    }
}
