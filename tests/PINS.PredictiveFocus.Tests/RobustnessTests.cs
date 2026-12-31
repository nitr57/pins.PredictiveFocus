using NUnit.Framework;
using System.Text.Json;

namespace PINS.PredictiveFocus;

public class RobustnessTests {
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    [TestCase(5)]
    [TestCase(20)]
    [TestCase(50)]
    public void RandomFocusErrorsRarelyResembleCoolingAndNeverTeachASlope(int sigma) {
        var random = new Random(8359);
        var falseCooling = 0;
        var falseSlope = 0;
        for (var trial = 0; trial < 100; trial++) {
            var model = new FocusModel([TestSeries.Known(30)]);
            for (var i = 0; i < 20; i++) {
                var minute = 15 * i;
                var now = Start.AddMinutes(minute);
                var noise = sigma * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble()))
                    * Math.Cos(2 * Math.PI * random.NextDouble());
                model.Sample(now, TestSeries.Air(minute));
                model.Observe(now, "L", 5000 + noise);
            }

            falseCooling += model.History.Count(f => f.Id == model.SeriesId && f.Cooling != null);
            if (model.Coefficient("L") != null) {
                falseSlope++;
            }
        }

        Assert.That(falseSlope, Is.Zero);
        Assert.That(falseCooling, Is.LessThanOrEqualTo(1));
    }

    [TestCase(0)]
    [TestCase(6)]
    [TestCase(12)]
    public void SingleTwoHundredStepOutlierCannotDriveForecastOrCalibration(int bad) {
        var model = new FocusModel([TestSeries.Known(60)]);
        for (var i = 0; i <= 12; i++) {
            var now = Start.AddMinutes(i * 15);
            model.Sample(now, 0);
            model.Observe(now, "L", i == bad ? 5200 : 5000);
        }

        Assert.That(model.History, Has.Length.EqualTo(1));
        Assert.That(model.Predict("L"), Is.Null);
    }

    [Test]
    public void FastTubeAndSlowMirrorOnARampDoNotTeachASpuriousSlope() {
        var model = new FocusModel([TestSeries.Known(60)]);
        for (var i = 0; i <= 24; i++) {
            var minute = 30 * i;
            var now = Start.AddMinutes(minute);
            model.Sample(now, -minute / 60d);
            model.Observe(now, "L", 5000 + 500 * Math.Exp(-minute / 60d) + 600 * Math.Exp(-minute / 300d));
            Assert.That(model.Coefficient("L"), Is.Null);
        }
    }

    [Test]
    public void TenAlternatingRunsRevealOneTransientDespiteFourDifferentFilterOffsets() {
        var model = new FocusModel();
        for (var i = 0; i < 10; i++) {
            var now = Start.AddMinutes(15 * i);
            model.Sample(now, 5);
            model.Observe(now, "LRGB"[i % 4].ToString(), 5000 + 900 * (i % 4) + 500 * Math.Exp(-i / 4d));
        }

        Assert.That(model.CoolingMinutes, Is.EqualTo(60));
        Assert.That(model.Predict("L"), Is.Null);
        Assert.That(model.Coefficient("R"), Is.Null);
    }

    [Test]
    public void AlternatingSparseFiltersCanShareALateSlopeWithoutSharingZeroPoints() {
        var model = new FocusModel();
        for (var minute = 0; minute <= 420; minute++) {
            var now = Start.AddMinutes(minute);
            model.Sample(now, TestSeries.Air(minute));
            if (minute % 15 == 0) {
                var filter = minute / 15 % 4;
                model.Observe(now, "LRGB"[filter].ToString(),
                    TestSeries.Position(minute, 30, -45, 600, 5000 + 900 * filter));
            }
        }

        Assert.That(model.CoolingMinutes, Is.EqualTo(30));
        foreach (var filter in "LRGB") {
            Assert.That(model.Coefficient(filter.ToString())?.Value, Is.EqualTo(-45).Within(0.1));
        }

        Assert.That(model.Coefficient("Ha"), Is.Null);
    }

    [Test]
    public void NoiseAndNonlinearAirStillAllowARealCoefficientAndUncertainty() {
        var model = new FocusModel();
        for (var minute = 0; minute <= 540; minute++) {
            var now = Start.AddMinutes(minute);
            model.Sample(now, TestSeries.Air(minute));
            if (minute % 15 == 0) {
                var noise = (minute / 15 * 7 % 11) - 5;
                model.Observe(now, "L", TestSeries.Position(minute, 60, 45, 800, 5000) + noise);
            }
        }

        Assert.That(model.CoolingMinutes, Is.EqualTo(60).Within(3));
        Assert.That(model.Coefficient("L")?.Value, Is.EqualTo(45).Within(3));
        var forecast = model.Predict("L");
        Assert.That(forecast?.Uncertainty, Is.InRange(4, 25));
        Assert.That(forecast!.Position,
            Is.EqualTo(TestSeries.Position(540, 60, 45, 800, 5000)).Within(forecast.Uncertainty));
    }

    [Test]
    public void TwentyIndependentNightsReplaceOneHighWeightOutlier() {
        var first = TestSeries.Known(30, 100);
        first.Filters["L"] = first.Filters["L"] with { Count = 200, Uncertainty = 0.1 };
        var model = new FocusModel([first]);
        for (var night = 0; night < 20; night++) {
            model = new FocusModel(model.History);
            for (var t = 0; t <= 330; t += 3) {
                var now = Start.AddDays(night).AddMinutes(t);
                model.Sample(now, TestSeries.Air(t));
                if (t % 15 == 0) {
                    model.Observe(now, "L", TestSeries.Position(t, 30, 20, 600, 5000));
                }
            }

            if (night >= 1) {
                Assert.That(model.Coefficient("L")?.Value, Is.EqualTo(20).Within(0.1));
            }
        }

        Assert.That(model.History, Has.Length.EqualTo(12));
        Assert.That(model.History.Select(f => f.Id), Does.Not.Contain(first.Id));
    }

    [Test]
    public void CorrectedTimeConstantDisqualifiesAnIncompatibleOldSlope() {
        var previous = TestSeries.Known(15, 100);
        var model = new FocusModel([previous, TestSeries.Known(120), TestSeries.Known(120)]);
        Assert.That(model.CoolingMinutes, Is.EqualTo(120));
        Assert.That(model.Coefficient("L"), Is.Null);
    }

    [Test]
    public void ReconnectsWithinOneObservingWindowContributeOnlyOnce() {
        var model = new FocusModel();
        foreach (var hour in new[] { 0, 3, 6, 9, 24 }) {
            model = new FocusModel(model.History);
            for (var i = 0; i < 10; i++) {
                var time = Start.AddHours(hour).AddMinutes(i * 10);
                model.Sample(time, 0);
                model.Observe(time, "L", 5000 + 500 * Math.Exp(-i / 3d));
            }

            Assert.That(model.History.Length, Is.EqualTo(hour < 24 ? 1 : 2));
            Assert.That(model.CoolingMinutes, Is.EqualTo(30));
        }
    }

    [Test]
    public void CumulativeProbeJumpRestartsTheExclusionPeriod() {
        var model = new FocusModel();
        model.Sample(Start, 20);
        for (var t = 1; t <= 180; t++) {
            model.Sample(Start.AddMinutes(t), 20);
        }

        var first = model.SeriesId;
        for (var i = 1; i <= 4; i++) {
            var jumped = model.Sample(Start.AddMinutes(180 + i), 20 - 0.75 * i);
            Assert.That(jumped, Is.EqualTo(i == 4));
        }

        Assert.That(model.SeriesId, Is.Not.EqualTo(first));
        for (var minute = 0; minute < 120; minute++) {
            var time = Start.AddMinutes(184 + minute);
            model.Sample(time, 17 + TestSeries.Air(minute));
            if (minute % 5 == 0) {
                model.Observe(time, "L", TestSeries.Position(minute, 15, 45, 400, 5000));
            }
        }

        Assert.That(model.CoolingMinutes, Is.EqualTo(15));
        Assert.That(model.Coefficient("L"), Is.Null);
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void ShorterExclusionRequiresTwoPreviousConfirmationsAndCurrentEvidence(int nights) {
        var previous = Enumerable.Range(1, nights)
            .Select(day => TestSeries.Known(15) with { Started = Start.AddDays(-day) }).ToArray();
        var model = new FocusModel(previous);
        for (var t = 0; t <= 115; t++) {
            var now = Start.AddMinutes(t);
            model.Sample(now, TestSeries.Air(t));
            if (t % 5 == 0) {
                model.Observe(now, "L", TestSeries.Position(t, 15, 45, 600, 5000));
            }
        }

        Assert.That(model.CoolingMinutes, Is.EqualTo(15));
        if (nights < 2) {
            Assert.That(model.Coefficient("L"), Is.Null);
        } else {
            Assert.That(model.Coefficient("L")?.Value, Is.EqualTo(45).Within(0.1));
        }
    }

    [Test]
    public void AContradictoryLateRunWithdrawsAnEarlierEstimate() {
        var model = new FocusModel();
        for (var i = 0; i <= 16; i++) {
            var now = Start.AddMinutes(i * 15);
            model.Sample(now, 0);
            model.Observe(now, "L", 5000 + 500 * Math.Exp(-i / 2d));
        }

        Assert.That(model.CoolingMinutes, Is.EqualTo(30));
        var end = Start.AddMinutes(255);
        model.Sample(end, 0);
        model.Observe(end, "L", 6000);
        Assert.That(model.CoolingMinutes, Is.Null);
        Assert.That(model.History, Is.Empty);
    }

    [TestCase("tau")]
    [TestCase("uncertainty")]
    [TestCase("duplicate")]
    public void InvalidPersistedEvidenceIsNotUsedOrOverwritten(string fault) {
        var root = Directory.CreateTempSubdirectory();
        try {
            var id = Guid.NewGuid();
            var failures = new List<Exception>();
            LearningSession Open() => new(root.FullName, id, "A", failures.Add);
            Open();
            var folder = root.GetDirectories("*", SearchOption.AllDirectories).Single(d => d.Parent!.Name == id.ToString("N"));
            var path = Path.Combine(folder.FullName, "model-v3.json");
            var item = TestSeries.Known(60, 20);
            if (fault == "tau") {
                item = item with { Cooling = new CoolingRange(60, 61, 70) };
            } else if (fault == "uncertainty") {
                item.Filters["L"] = item.Filters["L"] with { Uncertainty = -1 };
            }

            var json = JsonSerializer.Serialize(new {
                History = Array.Empty<Observation>(), Series = fault == "duplicate" ? new[] { item, item } : [item]
            });
            File.WriteAllText(path, json);
            var status = Open().Record(new Reading(id, "A", Start, 5, "L", 5000));
            Assert.That(status.StorageError, Is.True);
            Assert.That(status.Coefficient, Is.Null);
            Assert.That(status.CoolingTimeConstantMinutes, Is.Null);
            Assert.That(failures, Has.Count.EqualTo(1));
            Assert.That(File.ReadAllText(path), Is.EqualTo(json));
        } finally {
            root.Delete(true);
        }
    }
}
