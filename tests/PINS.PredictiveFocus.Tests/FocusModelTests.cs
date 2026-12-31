using NUnit.Framework;

namespace PINS.PredictiveFocus;

public class FocusModelTests {
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    [Test]
    public void LinearRampIsIndependentOfSamplingInterval() {
        foreach (var intervals in new[] { 1, 20 }) {
            var model = new FocusModel([TestSeries.Known(10, 100)]);
            for (int i = -6; i <= 0; i++) {
                var time = Start.AddMinutes(i * 10);
                model.Sample(time, 10);
                model.Observe(time, "L", 1000);
            }

            for (int i = 1; i <= intervals; i++) {
                model.Sample(Start.AddMinutes(i * 10d / intervals), 10 - 1d * i / intervals);
            }

            // After one time constant on a -1 degree ramp the response is -1/e.
            var result = model.Observe(Start.AddMinutes(10), "L", 5000);
            Assert.That(result.Predicted, Is.EqualTo(1000 - 100 / Math.E).Within(1e-8));
            Assert.That(result.PredictionUncertaintySteps, Is.GreaterThan(0));
            Assert.That(result.Direct, Is.EqualTo(900));
            Assert.That(result.Error, Is.EqualTo(result.Predicted - 5000));
        }
    }

    [Test]
    public void ConstantAirCanStillHaveDriftAndDoesNotInventASlope() {
        var model = new FocusModel([TestSeries.Known(10)]);
        for (int i = 0; i < 8; i++) {
            var time = Start.AddMinutes(10 * i);
            var position = 5000 + 300 * Math.Exp(-i);
            model.Sample(time, -4);
            var result = model.Observe(time, "L", position);
            if (i < 4) {
                Assert.That(result.Predicted, Is.Null);
            } else {
                Assert.That(result.Predicted, Is.EqualTo(position).Within(1e-8));
            }
        }

        Assert.That(model.Coefficient("L")?.Value, Is.Null);
    }

    [Test]
    public void FilterChangesNeverBecomeDrift() {
        var model = new FocusModel();
        model.Sample(Start, 0);
        model.Observe(Start, "L", 1000);
        model.Sample(Start.AddMinutes(1), -0.5);
        Assert.That(model.Observe(Start.AddMinutes(1), "R", 5000).Predicted, Is.Null);
        model.Sample(Start.AddMinutes(2), -1);
        model.Observe(Start.AddMinutes(2), "L", 1040);
        Assert.That(model.Coefficient("L")?.Value, Is.Null);
        Assert.That(model.CoolingMinutes, Is.Null);
        Assert.That(model.Predict("L"), Is.Null);
        Assert.That(model.Predict("R"), Is.Null);
        Assert.That(model.Coefficient("R")?.Value, Is.Null);
    }

    [Test]
    public void IndependentNightsLearnTheSameSlopeDespiteDifferentStartingPositions() {
        SeriesFit[] previous = [];
        foreach (var level in new[] { 1000, 9000 }) {
            var model = new FocusModel(previous);
            for (var minute = 0; minute <= 540; minute++) {
                var time = Start.AddDays(previous.Length).AddMinutes(minute);
                model.Sample(time, TestSeries.Air(minute));
                if (minute % 15 == 0) {
                    model.Observe(time, "L", TestSeries.Position(minute, 30, 45, 500, level));
                }
            }

            Assert.That(model.CoolingMinutes, Is.EqualTo(30));
            Assert.That(model.Coefficient("L")?.Value, Is.EqualTo(45).Within(0.1));
            Assert.That(model.History, Has.Length.EqualTo(previous.Length + 1));
            previous = model.History;
        }
    }

    [Test]
    public void SavedSlopeSurvivesButReferenceIsConnectionLocal() {
        var root = Directory.CreateTempSubdirectory();
        try {
            var id = Guid.NewGuid();
            var reading = new Reading(id, "../focuser", Start, 12, "L", 1000);
            LearningSession Open(Reading r) => new(root.FullName, r.Profile, r.Device, e => Assert.Fail(e.Message));
            var session = Open(reading);
            for (var i = 0; i <= 510; i++) {
                var af = i % 15 == 0;
                session.Record(reading with {
                    Time = Start.AddMinutes(i), Temperature = TestSeries.Air(i),
                    Filter = af ? "L" : null, Position = af ? TestSeries.Position(i, 30, 10, 500, 1000) : null
                });
            }

            var restored = Open(reading).Record(reading with { Time = Start.AddDays(1), Position = 3000 });
            Assert.That(restored.Coefficient, Is.EqualTo(10).Within(0.1));
            Assert.That(restored.History, Has.Length.EqualTo(30));
            Assert.That(restored.History![0].Predicted, Is.Null);
            Assert.That(restored.Prediction, Is.Null);
            Assert.That(restored.Samples, Is.EqualTo(1));
            Assert.That(root.GetFiles("*.jsonl", SearchOption.AllDirectories), Has.Length.EqualTo(2));

            var path = root.GetFiles("model-*.json", SearchOption.AllDirectories).Single();
            foreach (var other in new[] { reading with { Profile = Guid.NewGuid() }, reading with { Device = "B" } }) {
                var isolated = Open(other).Record(other);
                Assert.That(isolated.Coefficient, Is.Null);
                Assert.That(isolated.History, Has.Length.EqualTo(1));
            }

            File.WriteAllText(path.FullName, "{");
            var failures = new List<Exception>();
            var recovered = new LearningSession(root.FullName, id, reading.Device, failures.Add);
            Assert.That(recovered.Record(reading).StorageError, Is.True);
            Assert.That(failures, Has.Count.EqualTo(1));
            var damaged = root.GetFiles("*.damaged-*", SearchOption.AllDirectories).Single();
            Assert.That(File.ReadAllText(damaged.FullName), Is.EqualTo("{"));
            var afterRecovery = Open(reading).Record(reading);
            Assert.That(afterRecovery.Coefficient, Is.EqualTo(10).Within(0.1));
            Assert.That(afterRecovery.StorageError, Is.False);
        } finally {
            root.Delete(true);
        }
    }

    [TestCase("""{"Filters":{},"History":[],"CoolingMinutes":[0]}""")]
    [TestCase("""{"Filters":{},"History":[],"CoolingMinutes":[241]}""")]
    [TestCase("""{"Filters":{},"History":[],"CoolingMinutes":null}""")]
    [TestCase("{}")]
    [TestCase("""{"Filters":{"L":{}},"History":[],"CoolingMinutes":[]}""")]
    [TestCase("""{"Filters":{"L":{"SumSquaredTemperature":1e999,"SumTemperaturePosition":1}},"History":[],"CoolingMinutes":[]}""")]
    [TestCase("""{"Filters":{},"History":[{}],"CoolingMinutes":[]}""")]
    [TestCase("""{"Filters":{"L":{"SumSquaredTemperature":0,"SumTemperaturePosition":0}},"History":[{"Time":"2026-01-01T00:00:00Z","Filter":"L","Temperature":1,"Position":1,"Predicted":1e999,"Direct":null}],"CoolingMinutes":[]}""")]
    [TestCase("""{"Series":[null],"History":[]}""", 3)]
    [TestCase("""{"Series":null,"History":[]}""", 3)]
    [TestCase("""{"Series":[],"History":[{}]}""", 3)]
    [TestCase("{}", 3)]
    public void CorruptModelIsPreservedWhileLearningContinues(string damaged, int version = 2) {
        var root = Directory.CreateTempSubdirectory();
        try {
            var id = Guid.NewGuid();
            var reading = new Reading(id, "A", Start, 12, "L", 1000);
            var failures = new List<Exception>();
            LearningSession Open() => new(root.FullName, id, "A", failures.Add);
            Open();
            var device = root.GetDirectories("*", SearchOption.AllDirectories).Single(d => d.Parent!.Name == id.ToString("N"));
            var file = new FileInfo(Path.Combine(device.FullName, $"model-v{version}.json"));
            File.WriteAllText(file.FullName, damaged);

            var session = Open();
            session.Record(reading);
            var status = session.Record(reading with { Time = Start.AddMinutes(2), Temperature = 11, Position = 980 });
            Assert.That(File.ReadAllText(file.FullName), Is.EqualTo(damaged));
            Assert.That(status.StorageError, Is.True);
            Assert.That(status.Coefficient, Is.Null);
            Assert.That(status.Prediction, Is.Null);
            Assert.That(status.History, Has.Length.EqualTo(2));
            Assert.That(failures, Has.Count.EqualTo(1));
        } finally {
            root.Delete(true);
        }
    }

    [Test]
    public void BlockedDailyLogDoesNotPreventSavingCalibration() {
        var root = Directory.CreateTempSubdirectory();
        try {
            var id = Guid.NewGuid();
            var failures = new List<Exception>();
            LearningSession Open() => new(root.FullName, id, "A", failures.Add);
            var session = Open();
            var directory = root.GetDirectories("*", SearchOption.AllDirectories).Single(d => d.Parent!.Name == id.ToString("N"));
            Directory.CreateDirectory(Path.Combine(directory.FullName, "1970-01-01.jsonl"));
            var reading = new Reading(id, "A", Start, 12, "L", 1000);
            Assert.That(session.Record(reading).StorageError, Is.True);
            var restored = Open().Record(new Reading(id, "A", Start.AddDays(1), 12));
            Assert.That(restored.History, Has.Length.EqualTo(1));
            Assert.That(failures, Has.Count.EqualTo(1));
        } finally {
            root.Delete(true);
        }
    }
}
