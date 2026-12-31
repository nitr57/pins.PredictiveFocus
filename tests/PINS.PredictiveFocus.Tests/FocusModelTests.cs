using NUnit.Framework;

namespace PINS.PredictiveFocus;

public class FocusModelTests {
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    [Test]
    public void LinearRampIsIndependentOfSamplingInterval() {
        foreach (var intervals in new[] { 1, 20 }) {
            var calibration = new Calibration();
            calibration.Add(1, 100);
            var model = new FocusModel();
            var initial = Start.AddMinutes(-10);
            model.Sample(initial, 10);
            Assert.That(model.Observe(initial, "L", 1000, calibration).Predicted, Is.Null);
            model.Sample(Start, 10);
            Assert.That(model.Observe(Start, "L", 1000, calibration).Predicted, Is.Null);

            for (int i = 1; i <= intervals; i++) {
                model.Sample(Start.AddMinutes(i * 10d / intervals), 10 - 1d * i / intervals);
            }

            // After one time constant on a -1 degree ramp the response is -1/e.
            var result = model.Observe(Start.AddMinutes(10), "L", 5000, calibration);
            Assert.That(result.Predicted, Is.EqualTo(1000 - 100 / Math.E).Within(1e-8));
            Assert.That(result.Direct, Is.EqualTo(900));
            Assert.That(result.Error, Is.EqualTo(result.Predicted - 5000));
        }
    }

    [Test]
    public void ConstantAirCanStillHaveDriftAndDoesNotInventASlope() {
        var calibration = new Calibration();
        var model = new FocusModel();
        for (int i = 0; i < 4; i++) {
            var time = Start.AddMinutes(10 * i);
            var position = 5000 + 300 * Math.Exp(-i);
            model.Sample(time, -4);
            var result = model.Observe(time, "L", position, calibration);
            if (i < 2) {
                Assert.That(result.Predicted, Is.Null);
            } else {
                Assert.That(result.Predicted, Is.EqualTo(position).Within(1e-8));
            }
        }

        Assert.That(calibration.Slope, Is.Null);
    }

    [Test]
    public void FilterChangesNeverBecomeDrift() {
        var model = new FocusModel();
        var l = new Calibration();
        var red = new Calibration();
        model.Sample(Start, 0);
        model.Observe(Start, "L", 1000, l);
        model.Sample(Start.AddMinutes(1), -0.5);
        Assert.That(model.Observe(Start.AddMinutes(1), "R", 5000, red).Predicted, Is.Null);
        model.Sample(Start.AddMinutes(2), -1);
        model.Observe(Start.AddMinutes(2), "L", 1040, l);
        Assert.That(l.Slope, Is.EqualTo(-40));
        Assert.That(red.Slope, Is.Null);
    }

    [Test]
    public void PooledSlopeIgnoresSessionOffsetsAndSmallTemperatureSpans() {
        var calibration = new Calibration();
        foreach (var offset in new[] { 1000, 9000 }) {
            var model = new FocusModel();
            var initial = offset / 1000d;
            for (var i = 0; i <= 3; i++) {
                var time = Start.AddMinutes(i);
                model.Sample(time, initial + i / 10d);
                model.Observe(time, "L", offset + 15 * i, calibration);
                if (offset == 1000 && i < 3) {
                    Assert.That(calibration.Slope, Is.Null);
                }
            }

            Assert.That(calibration.Slope, Is.EqualTo(150).Within(1e-8));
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
            for (var i = 0; i < 35; i++) {
                session.Record(reading with {
                    Time = Start.AddMinutes(i), Temperature = 12 - i, Position = 1000 - i * 10
                });
            }

            var restored = Open(reading).Record(reading with { Time = Start.AddDays(1), Position = 3000 });
            Assert.That(restored.Coefficient, Is.EqualTo(10));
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
            Assert.That(File.ReadAllText(path.FullName), Is.EqualTo("{"));
        } finally {
            root.Delete(true);
        }
    }

    [TestCase("{}")]
    [TestCase("""{"Filters":{"L":{}},"History":[]}""")]
    [TestCase("""{"Filters":{"L":{"SumSquaredTemperature":1e999,"SumTemperaturePosition":1}},"History":[]}""")]
    [TestCase("""{"Filters":{},"History":[{}]}""")]
    [TestCase("""{"Filters":{"L":{"SumSquaredTemperature":0,"SumTemperaturePosition":0}},"History":[{"Time":"2026-01-01T00:00:00Z","Filter":"L","Temperature":1,"Position":1,"Predicted":1e999,"Direct":null}]}""")]
    public void CorruptModelIsPreservedWhileLearningContinues(string damaged) {
        var root = Directory.CreateTempSubdirectory();
        try {
            var id = Guid.NewGuid();
            var reading = new Reading(id, "A", Start, 12, "L", 1000);
            var failures = new List<Exception>();
            LearningSession Open() => new(root.FullName, id, "A", failures.Add);
            Open().Record(reading);
            var file = root.GetFiles("model-v1.json", SearchOption.AllDirectories).Single();
            File.WriteAllText(file.FullName, damaged);

            var session = Open();
            session.Record(reading);
            var status = session.Record(reading with { Time = Start.AddMinutes(2), Temperature = 11, Position = 980 });
            Assert.That(File.ReadAllText(file.FullName), Is.EqualTo(damaged));
            Assert.That(status.StorageError, Is.True);
            Assert.That(status.Coefficient, Is.EqualTo(20));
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
