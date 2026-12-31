using NUnit.Framework;
using System.Text.Json;

namespace PINS.PredictiveFocus;

public class SecondReviewTests {
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private readonly Guid profile = Guid.NewGuid();
    private DirectoryInfo root = null!;

    [SetUp]
    public void SetUp() {
        root = Directory.CreateTempSubdirectory();
    }

    [TearDown]
    public void TearDown() {
        root.Delete(true);
    }

    private LearningSession Open() => new(root.FullName, profile, "A", e => Assert.Fail(e.Message));

    private LearningStatus Reopen(string filter = "L") =>
        Open().Record(new Reading(profile, "A", Start.AddDays(1), 0, filter, 5000));

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(6)]
    public void WarmCarWithTwoThermalComponentsCannotPersistTheSlowTailAsSlope(int digits) {
        // Both components start at 20 C. Air starts at zero and falls towards -6 C.
        // Exact solution of dT/dt = (air - T) / tau for this exponential air trace.
        static double Temperature(double t, double tau) {
            var factor = 6 * 150 / (150 - tau);
            return -6 + factor * Math.Exp(-t / 150) + (26 - factor) * Math.Exp(-t / tau);
        }

        var session = Open();
        for (var tick = 0; tick <= 930; tick++) {
            var t = tick / 2d;
            var air = Math.Round(-6 * (1 - Math.Exp(-t / 150)), digits);
            var position = Math.Round(5000 + 45 * (Temperature(t, 60) + Temperature(t, 180)) / 2);
            var af = tick % 30 == 0;
            var status = session.Record(new Reading(profile, "A", Start.AddMinutes(t), air,
                af ? "L" : null, af ? position : null));
            if (af) {
                Assert.That(status.Coefficient, Is.Null, $"Minute {t}");
            }
        }

        Assert.That(Reopen().Coefficient, Is.Null);
    }

    [TestCase(20)]
    [TestCase(-20)]
    public void SlowlyFallingAirCannotDistinguishMirrorDriftFromTemperature(int mirror) {
        static double Temperature(double t, double tau) {
            var factor = 1500 / (300 - tau);
            return factor * Math.Exp(-t / 300) + (20 - factor) * Math.Exp(-t / tau);
        }

        var session = Open();
        for (var t = 0; t <= 480; t++) {
            var air = 5 * Math.Exp(-Math.Min(t, 420) / 300d) + Math.Max(0, t - 420) / 30d;
            var position = Math.Round(5000 + 30 * Temperature(t, 30) + mirror * Temperature(t, 240));
            var af = t <= 420 && t % 15 == 0;
            var status = session.Record(new Reading(profile, "A", Start.AddMinutes(t), air,
                af ? "L" : null, af ? position : null));
            Assert.That(status.Coefficient, Is.Null, $"Minute {t}");
            if (t == 480) {
                Assert.That(status.Prediction, Is.Null);
            }
        }

        Assert.That(Reopen().Coefficient, Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ASecondDecayMatchingAirCannotTeach54StepsPerDegree(bool rounded) {
        var model = new FocusModel();
        for (var t = 0; t <= 540; t++) {
            var now = Start.AddMinutes(t);
            model.Sample(now, 10 * Math.Exp(-t / 300d));
            if (t % 15 == 0) {
                var p = 5000 + 500 * Math.Exp(-t / 30d) + 600 * Math.Exp(-t / 300d);
                model.Observe(now, "L", rounded ? Math.Round(p) : p);
                Assert.That(model.Coefficient("L"), Is.Null, $"Minute {t}");
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DirectAirPlusLinearTimeIsNotCooling(bool rounded) {
        var model = new FocusModel();
        for (var t = 0; t <= 300; t++) {
            var now = Start.AddMinutes(t);
            var air = 5 - 3 * Math.Pow(t / 300d, 2);
            model.Sample(now, air);
            if (t % 15 == 0) {
                var p = 5000 + 40 * air + 0.16 * t;
                model.Observe(now, "L", rounded ? Math.Round(p) : p);
                Assert.That(model.CoolingMinutes, Is.Null, $"Minute {t}");
            }
        }

        Assert.That(model.History, Is.Empty);
    }

    [TestCase(525)]
    [TestCase(540)]
    [TestCase(555)]
    [TestCase(570)]
    public void IndependentLuminanceDoesNotEraseSparseRgb(int end) {
        var session = Open();
        for (var t = 0; t <= end; t++) {
            var filter = t / 15 % 4;
            var position = TestSeries.Position(t, 30, -45, 600, 5000 + 900 * filter);
            var af = t % 15 == 0;
            session.Record(new Reading(profile, "A", Start.AddMinutes(t), TestSeries.Air(t),
                af ? "LRGB"[filter].ToString() : null, af ? Math.Round(position) : null));
        }

        foreach (var filter in "LRGB") {
            Assert.That(Reopen(filter.ToString()).Coefficient, Is.EqualTo(-45).Within(1), $"Filter {filter}");
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void UnknownSlopeCannotPredictAcrossAChangeInTemperatureTrend(bool constantFirst) {
        var model = new FocusModel();
        var last = constantFirst ? 120 : 240;
        var end = constantFirst ? 150 : 300;
        for (var t = 0; t <= end; t++) {
            var now = Start.AddMinutes(t);
            model.Sample(now, constantFirst ? Math.Min(120 - t, 0) / 60d : -Math.Min(t, 240) / 60d);
            if (t <= last && t % 15 == 0) {
                var position = 5000 + 400 * Math.Exp(-t / 30d) - (constantFirst ? 0 : t / 2d);
                model.Observe(now, "L", Math.Round(position));
            }
        }

        Assert.That(model.CoolingMinutes, Is.EqualTo(30));
        Assert.That(model.Coefficient("L"), Is.Null);
        Assert.That(model.Predict("L"), Is.Null);
        var scored = model.Observe(Start.AddMinutes(end), "L", constantFirst ? 4984 : 4850);
        Assert.That(scored.Error, Is.Null);
        Assert.That(scored.PredictionUncertaintySteps, Is.Null);
    }

    [Test]
    public void CurrentCoolingRangeRejectsAnIncompatibleCachedSlope() {
        var model = new FocusModel([TestSeries.Known(15, 100),
            TestSeries.Known(15, 100) with { Started = Start.AddDays(-2) }]);
        Assert.That(model.Coefficient("L")?.Value, Is.EqualTo(100));
        for (var t = 0; t <= 240; t++) {
            var now = Start.AddMinutes(t);
            model.Sample(now, t <= 140 ? 0 : Math.Min(2, (t - 140) * 0.1));
            if (t <= 140 && t % 20 == 0) {
                model.Observe(now, "L", 5000 + 600 * Math.Exp(-t / 120d));
            }
        }

        Assert.That(model.History.Last().Cooling?.Minutes, Is.EqualTo(120));
        Assert.That(model.Coefficient("L"), Is.Null);
        Assert.That(model.Predict("L"), Is.Null);
        Assert.That(model.Observe(Start.AddMinutes(240), "L", 5129).Direct, Is.Null);
    }

    [Test]
    public void WeakerRestartCannotOverwriteACompleteSameNightCalibration() {
        var model = new FocusModel();
        for (var t = 0; t <= 330; t++) {
            var now = Start.AddMinutes(t);
            model.Sample(now, TestSeries.Air(t));
            if (t % 15 == 0) {
                model.Observe(now, "L", TestSeries.Position(t, 30, 20, 600, 5000));
            }
        }

        Assert.That(model.Coefficient("L")?.Value, Is.EqualTo(20).Within(0.1));
        model = new FocusModel(model.History);
        for (var t = 0; t <= 420; t++) {
            var now = Start.AddMinutes(t + 340);
            model.Sample(now, 0);
            if (t % 30 == 0) {
                model.Observe(now, "L", 5000 + 100 * Math.Exp(-t / 200d));
            }
        }

        Assert.That(model.Coefficient("L"), Is.Null);
        var restored = new FocusModel(model.History);
        Assert.That(restored.History, Has.Length.EqualTo(1));
        Assert.That(restored.CoolingMinutes, Is.EqualTo(30));
        Assert.That(restored.Coefficient("L")?.Value, Is.EqualTo(20).Within(0.1));
    }

    [Test]
    public void ContradictoryFiltersCannotCreateAMeanTimeForOtherFilters() {
        var model = new FocusModel();
        for (var t = 0; t <= 410; t++) {
            var now = Start.AddMinutes(t);
            model.Sample(now, 5);
            if (t % 20 == 0) {
                model.Observe(now, "L", Math.Round(5000 + 400 * Math.Exp(-t / 20d)));
            } else if (t % 20 == 10) {
                model.Observe(now, "R", Math.Round(9000 + 400 * Math.Exp(-t / 200d)));
            }
        }

        Assert.That(model.CoolingMinutes, Is.Null);
        Assert.That(new FocusModel(model.History).CoolingMinutes, Is.Null);
    }

    [TestCase(0.6)]
    [TestCase(0.9)]
    [TestCase(1.0)]
    public void CorrelatedNoiseAndRandomWalkDoNotTeachSpuriousCalibration(double rho) {
        // Reproduce the review's exact 250 traces, including random walks
        // 24, 81, 153 and 166 that previously ended with false cooling fits.
        var random = new Random(8359);
        for (var trial = 0; trial < 250; trial++) {
            var model = new FocusModel([TestSeries.Known(30)]);
            double drift = 0;
            for (var i = 0; i < 20; i++) {
                var noise = 5 * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble()))
                    * Math.Cos(2 * Math.PI * random.NextDouble());
                drift = rho * drift + noise * (rho == 1 || i == 0 ? 1 : Math.Sqrt(1 - rho * rho));
                var time = Start.AddMinutes(i * 15);
                model.Sample(time, TestSeries.Air(i * 15));
                model.Observe(time, "L", 5000 + drift);
                Assert.That(model.Coefficient("L"), Is.Null, $"Trial {trial}, AF {i}");
                Assert.That(model.History, Has.Length.EqualTo(1), $"Trial {trial}, AF {i}");
            }
        }
    }

    [Test]
    public void ConflictingNightsCannotInventATimeOrShortenTheExclusionPeriod() {
        var model = new FocusModel([TestSeries.Known(20), TestSeries.Known(200) with {
            Started = Start.AddDays(-2)
        }]);
        Assert.That(model.CoolingMinutes, Is.Null);
        for (var t = 0; t <= 330; t++) {
            var now = Start.AddMinutes(t);
            model.Sample(now, TestSeries.Air(t));
            if (t % 15 == 0) {
                model.Observe(now, "L", TestSeries.Position(t, 20, 45, 600, 5000));
            }
        }

        Assert.That(model.CoolingMinutes, Is.EqualTo(20));
        Assert.That(model.Coefficient("L"), Is.Null);
    }

    [Test]
    public void ReopenedSessionUsesBootTimeAcrossUtcJumps() {
        var boot = Guid.NewGuid();
        foreach (var restart in new[] { 0, 1 }) {
            var session = Open();
            for (var minute = 0; minute <= 45; minute++) {
                var elapsed = TimeSpan.FromMinutes(restart * 46 + minute);
                var time = Start.AddDays(restart * 18) + elapsed;
                var af = minute % 5 == 0;
                session.Record(new Reading(profile, "A", time, 0,
                    af ? "L" : null, af ? 5000 + 500 * Math.Exp(-minute / 15d) : null,
                    Stamp: new BootStamp(boot, elapsed.Ticks)));
            }
        }

        var file = root.GetFiles("model-v3.json", SearchOption.AllDirectories).Single();
        using var json = JsonDocument.Parse(File.ReadAllText(file.FullName));
        var windows = json.RootElement.GetProperty("Series");
        Assert.That(windows.GetArrayLength(), Is.EqualTo(1));
        Assert.That(windows[0].GetProperty("Cooling").GetProperty("Minutes").GetInt32(), Is.EqualTo(15));
    }

    [Test]
    public void UnverifiedPreviewFitsAreRelearnedButHistorySurvives() {
        var session = Open();
        session.Record(new Reading(profile, "A", Start, 0, "L", 5000));
        var file = root.GetFiles("model-v3.json", SearchOption.AllDirectories).Single();
        var preview = JsonSerializer.Serialize(new {
            Series = new[] { TestSeries.Known(37, 109.5) },
            History = new[] { new Observation(Start, "L", 0, 5000, null, null) }
        });
        File.WriteAllText(file.FullName, preview);
        var status = Reopen();
        Assert.That(status.Coefficient, Is.Null);
        Assert.That(status.CoolingTimeConstantMinutes, Is.Null);
        Assert.That(status.History, Has.Length.EqualTo(2));
        Assert.That(status.StorageError, Is.False);
        Assert.That(File.ReadAllText(file.FullName + ".bak"), Is.EqualTo(preview));
    }
}
