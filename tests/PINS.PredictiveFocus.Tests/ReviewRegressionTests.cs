using NUnit.Framework;

namespace PINS.PredictiveFocus;

// Replays from the independent review. Use the actual disk boundary as well as the
// in-memory model: a bad fit may disappear after another AF, but a night may end first.
public class ReviewRegressionTests {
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

    private LearningStatus Replay(int day, int end, Func<double, double> air, Func<double, double?> focus) {
        var series = Open();
        LearningStatus status = new("waiting");
        for (var tick = 0; tick <= end * 2; tick++) {
            var minute = tick / 2d;
            var position = focus(minute);
            status = series.Record(new Reading(profile, "A", Start.AddDays(day).AddMinutes(minute),
                air(minute), position.HasValue ? "L" : null, position));
        }

        return status;
    }

    private LearningStatus Reopen() => Open().Record(new Reading(profile, "A", Start.AddDays(10), 0, "L", 5000));

    [Test]
    public void FiveNoisyRunsCannotShortenThreeHourCoolingToNineteenMinutes() {
        // 20 C optics in 0 C, k=45, tau=180 min, less than five steps of AF noise.
        int[] positions = [10762, 10634, 10535, 10442, 10350];
        var status = Replay(0, 150, t => -t / 60,
            t => t >= 30 && t % 30 == 0 ? positions[(int)t / 30 - 1] : null);
        var saved = Reopen();
        Assert.That(saved.Coefficient, Is.Null);
        Assert.That(saved.CoolingTimeConstantMinutes, Is.Null);
        Assert.That(status.Prediction, Is.Null);
    }

    [TestCase(400, 15)]
    [TestCase(800, 15)]
    [TestCase(800, 10)]
    public void PreviousFastNightCannotAuthorizeSparseSlowNight(int offset, int interval) {
        var first = Replay(0, 75, _ => 5, t => t % interval == 0 ? 5100 + offset * Math.Exp(-t / 30) : null);
        if (interval == 10) {
            Assert.That(first.CoolingTimeConstantMinutes, Is.EqualTo(30));
        }

        var next = Replay(1, 180, t => 5 - t / 60,
            t => t >= 90 && t % 30 == 0 ? 5000 + 20 * (5 - t / 60) + offset * Math.Exp(-t / 60) : null);
        Assert.That(Reopen().Coefficient, Is.Null);
        Assert.That(next.Coefficient, Is.Null);
    }

    [Test]
    public void FourAfRunsCannotChangeAnExistingCoefficient() {
        var model = new FocusModel([TestSeries.Known(30, 45)]);
        int[] positions = [10306, 10197, 10112, 10045];
        for (var minute = 0; minute <= 180; minute++) {
            var now = Start.AddMinutes(minute);
            model.Sample(now, -minute / 60d);
            if (minute >= 90 && minute % 30 == 0) {
                model.Observe(now, "L", positions[minute / 30 - 3]);
            }
        }

        Assert.That(model.Coefficient("L")?.Value, Is.EqualTo(45));
    }

    [TestCase(5100)]
    [TestCase(5400)]
    public void OneOutlierAndOneStepOfNoiseAreNotCooling(int first) {
        Replay(0, 240, _ => 0, t => t % 30 != 0 ? null : t == 0 ? first : t % 60 == 0 ? 4999 : 5001);
        Assert.That(Reopen().CoolingTimeConstantMinutes, Is.Null);
    }

    [Test]
    public void LongPlateauDoesNotEraseEvidenceFromTheStart() {
        var session = Open();
        for (var tick = 0; tick <= 840; tick++) {
            var t = tick / 2d;
            var now = Start.AddMinutes(t);
            var af = tick % 40 == 0;
            var status = session.Record(new Reading(profile, "A", now, 5,
                af ? "L" : null, af ? 5000 + 12 * Math.Exp(-t / 30) : null));
            if (tick >= 280) {
                Assert.That(status.CoolingTimeConstantMinutes, Is.EqualTo(30));
            }
        }

        Assert.That(Reopen().CoolingTimeConstantMinutes, Is.EqualTo(30));
    }

    [TestCase(0.2)]
    [TestCase(0.4)]
    public void DirectTemperatureResponseIsNotEvidenceForCooling(double span) {
        double Air(double t) => span * Math.Exp(-t / 60);
        Replay(0, 270, Air, t => t % 30 == 0 ? Math.Round(5000 + 100 * Air(t)) : null);
        Assert.That(Reopen().CoolingTimeConstantMinutes, Is.Null);
    }

    [TestCase(120, 3, 3)]
    [TestCase(240, 5, 5)]
    public void TwoCloseRunsCannotExtrapolateNoiseIntoADrift(int tau, int separation, int noise) {
        var model = new FocusModel([TestSeries.Known(tau)]);
        model.Sample(Start, 0);
        model.Observe(Start, "L", 5000 - noise);
        model.Sample(Start.AddMinutes(separation), 0);
        model.Observe(Start.AddMinutes(separation), "L", 5000 + noise);
        model.Sample(Start.AddMinutes(separation + 60), 0);
        Assert.That(model.Predict("L")?.Position, Is.Null);
    }

    [Test]
    public void FiveNoisyPositionsCannotAuthorizeAFalseSlopeTheNextNight() {
        int[] noisy = [5030, 5005, 4990, 5000, 4995];
        var first = Replay(0, 60, _ => 0, t => t % 15 == 0 ? noisy[(int)t / 15] : null);
        Replay(1, 90, t => -t / 60, t => t % 20 == 10 ? 5000 + 400 * Math.Exp(-t / 120) : null);
        Assert.That(Reopen().Coefficient, Is.Null);
        Assert.That(first.CoolingTimeConstantMinutes, Is.Null);
    }

    [Test]
    public void LinearTimeDriftOnALinearTemperatureRampIsAmbiguous() {
        Replay(0, 360, t => -t / 60, t => t % 30 == 0 ? 5000 - t / 2 : null);
        Assert.That(Reopen().Coefficient, Is.Null);
    }

    [Test]
    public void LateTemperatureJumpResetsReferenceAndCooldownClock() {
        var series = Open();
        for (var i = 0; i <= 180; i++) {
            var af = i % 15 == 0;
            series.Record(new Reading(profile, "A", Start.AddMinutes(i), 20,
                af ? "L" : null, af ? 5000 + 500 * Math.Exp(-i / 60d) : null));
        }

        var jump = series.Record(new Reading(profile, "A", Start.AddMinutes(181), 0));
        Assert.That(jump.Prediction, Is.Null);
        Assert.That(jump.Filter, Is.Null);
        Assert.That(jump.History, Has.Length.EqualTo(13));
        Assert.That(jump.CoolingTimeConstantMinutes, Is.EqualTo(60));
    }
}
