using Moq;
using NINA.Equipment.Equipment.MyFocuser;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Plugin.Interfaces;
using NINA.Profile.Interfaces;
using NUnit.Framework;
using System.ComponentModel.Composition;
using System.ComponentModel.Composition.Hosting;
using System.Text.Json;

namespace PINS.PredictiveFocus;

[NonParallelizable]
public class PluginTests {
    private sealed class Clock : TimeProvider {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public TimeSpan Correction { get; set; }

        public override DateTimeOffset GetUtcNow() => Now + Correction;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now.UtcTicks;
    }

    [Test]
    public void DiscoverableByManifestContainer() {
        using var catalog = new AssemblyCatalog(typeof(PredictiveFocusPlugin).Assembly);
        using var container = new CompositionContainer(catalog);
        container.ComposeExportedValue(Mock.Of<IProfileService>());
        container.ComposeExportedValue(Mock.Of<IFocuserMediator>());

        var plugin = container.GetExportedValue<IPluginManifest>()!;
        Assert.That(plugin.Name, Is.EqualTo("Predictive Focus"));
        Assert.That(Guid.TryParse(plugin.Identifier, out _), Is.True);
    }

    [Test]
    [Platform("Linux")]
    public async Task UsesNewDataDirectoryEvenBeforeItExists() {
        var root = Directory.CreateTempSubdirectory();
        var previous = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var data = Path.Combine(root.FullName, "data");
        var profiles = new Mock<IProfileService>();
        profiles.SetupGet(service => service.ActiveProfile.Id).Returns(Guid.NewGuid());

        try {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", data);
            using var plugin = new PredictiveFocusPlugin(Mock.Of<IFocuserMediator>(), profiles.Object);
            await plugin.Initialize();
            plugin.UpdateDeviceInfo(new FocuserInfo { DeviceId = "A", Connected = true, Temperature = 0 });
            await plugin.Teardown();

            var storage = new DirectoryInfo(Path.Combine(data, "NINA", "PredictiveFocus"));
            Assert.That(storage.GetFiles("*.jsonl", SearchOption.AllDirectories), Has.Length.EqualTo(1));
        } finally {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", previous);
            root.Delete(true);
        }
    }

    [Test]
    public async Task OnlyListensAndStartsFreshOnBoundaries() {
        var clock = new Clock();
        var root = Directory.CreateTempSubdirectory();
        var profiles = new Mock<IProfileService>();
        var id = Guid.NewGuid();
        profiles.SetupGet(service => service.ActiveProfile.Id).Returns(() => id);
        var mediator = new Mock<IFocuserMediator>(MockBehavior.Strict);
        mediator.Setup(m => m.RegisterConsumer(It.IsAny<IFocuserConsumer>()));
        mediator.Setup(m => m.RemoveConsumer(It.IsAny<IFocuserConsumer>()));
        var plugin = new PredictiveFocusPlugin(mediator.Object, profiles.Object, clock, root.FullName);
        var info = new FocuserInfo { DeviceId = "A", Connected = true, Temperature = -1 };
        var domain = AppDomain.CurrentDomain;

        try {
            await plugin.Initialize();
            var snapshot = (Func<object>)domain.GetData("PINS.PredictiveFocus.Status.v1")!;
            LearningStatus Status() => (LearningStatus)snapshot();
            Assert.That(Status().State, Is.EqualTo("waiting"));
            plugin.UpdateDeviceInfo(new FocuserInfo { Connected = true });
            Assert.That(Status().State, Is.EqualTo("noSensor"));
            plugin.UpdateDeviceInfo(info);
            clock.Correction = TimeSpan.FromHours(2);
            clock.Now = clock.Now.AddSeconds(29);
            plugin.UpdateDeviceInfo(info);
            clock.Now = clock.Now.AddSeconds(1);
            plugin.UpdateDeviceInfo(info);
            Assert.That(() => Status().Samples, Is.EqualTo(2).After(3000, 10));

            clock.Correction = TimeSpan.Zero;
            Assert.That(Status().TelescopeNameMissing, Is.True);
            var af = new AutoFocusInfo(-1, 500, "L", clock.Now.UtcDateTime);
            plugin.AutoFocusRunStarting();
            plugin.UpdateEndAutoFocusRun(af);
            plugin.UpdateEndAutoFocusRun(af);
            Assert.That(() => Status().History?.Length, Is.EqualTo(1).After(3000, 10));
            Assert.That(Status().Samples, Is.EqualTo(3));

            foreach (Action reset in new Action[] {
                (Action)domain.GetData("PINS.PredictiveFocus.TiltChanged.v1")!,
                () => clock.Now = clock.Now.AddMinutes(6),
                () => clock.Now = clock.Now.AddMinutes(-1),
                () => plugin.UpdateUserFocused(info),
                () => plugin.UpdateDeviceInfo(new FocuserInfo()),
                () => {
                    id = Guid.NewGuid();
                    profiles.Raise(p => p.ProfileChanged += null, EventArgs.Empty);
                }
            }) {
                plugin.AutoFocusRunStarting();
                reset();
                Assert.That(Status().State, Is.EqualTo("waiting"));
                plugin.UpdateDeviceInfo(info);
                plugin.UpdateEndAutoFocusRun(af);
                Assert.That(() => Status().Samples, Is.EqualTo(1).After(3000, 10));
            }

            Assert.That(Status().History, Is.Empty);
            plugin.AutoFocusRunStarting();
            plugin.UpdateEndAutoFocusRun(new AutoFocusInfo(5, double.NaN, "L", clock.Now.UtcDateTime));
            await plugin.Teardown();
            Assert.That(domain.GetData(PredictiveFocusPlugin.StatusKey), Is.Null);
            Assert.That(domain.GetData(PredictiveFocusPlugin.TiltKey), Is.Null);
            mediator.Verify(m => m.RegisterConsumer(plugin), Times.Once);
            mediator.Verify(m => m.RemoveConsumer(plugin), Times.Once);
            mediator.VerifyNoOtherCalls();
            var records = root.GetFiles("*.jsonl", SearchOption.AllDirectories)
                .SelectMany(f => File.ReadLines(f.FullName)).Select(line => JsonDocument.Parse(line).RootElement);
            Assert.That(records.Count(row => row.GetProperty("result").ValueKind == JsonValueKind.Object), Is.EqualTo(1));
        } finally {
            await plugin.Teardown();
            root.Delete(true);
        }
    }

    [Test]
    public async Task LearnsThroughTheMediatorAndResetsWhenTheTelescopeChanges() {
        var clock = new Clock();
        var root = Directory.CreateTempSubdirectory();
        var profiles = new Mock<IProfileService>();
        var telescope = "Refractor";
        double length = 1000;
        profiles.SetupGet(service => service.ActiveProfile.TelescopeSettings.FocalLength).Returns(() => length);
        profiles.SetupGet(service => service.ActiveProfile.Id).Returns(Guid.NewGuid());
        profiles.SetupGet(service => service.ActiveProfile.TelescopeSettings.Name).Returns(() => telescope);
        var plugin = new PredictiveFocusPlugin(Mock.Of<IFocuserMediator>(), profiles.Object, clock, root.FullName);
        var device = new FocuserInfo { DeviceId = "A", Connected = true, Temperature = 20 };

        try {
            await plugin.Initialize();
            var snapshot = (Func<object>)AppDomain.CurrentDomain.GetData(PredictiveFocusPlugin.StatusKey)!;
            LearningStatus Status() => (LearningStatus)snapshot();

            plugin.UpdateDeviceInfo(device);
            device.Temperature = 0;
            for (var minute = 1; minute <= 125; minute++) {
                clock.Now = clock.Now.AddMinutes(1);
                plugin.UpdateDeviceInfo(device);
                if ((minute - 5) % 15 == 0) {
                    var position = 5000 + 500 * Math.Exp(-minute / 60d);
                    plugin.AutoFocusRunStarting();
                    plugin.UpdateEndAutoFocusRun(new AutoFocusInfo(0, position, "L", clock.Now.UtcDateTime));
                }
            }

            Assert.That(() => Status().History?.Length, Is.EqualTo(9).After(3000, 10));
            Assert.That(Status().CoolingTimeConstantMinutes, Is.EqualTo(60));
            Assert.That(Status().Coefficient, Is.Null);

            plugin.AutoFocusRunStarting();
            telescope = "Reflector";
            plugin.UpdateEndAutoFocusRun(new AutoFocusInfo(0, 2000, "L", clock.Now.UtcDateTime));
            Assert.That(Status().State, Is.EqualTo("waiting"));
            plugin.UpdateDeviceInfo(device);
            Assert.That(() => Status().Samples, Is.EqualTo(1).After(3000, 10));
            Assert.That(Status().CoolingTimeConstantMinutes, Is.Null);
            Assert.That(Status().History, Is.Empty);

            telescope = "Refractor";
            plugin.UpdateDeviceInfo(device);
            Assert.That(() => Status().CoolingTimeConstantMinutes, Is.EqualTo(60).After(3000, 10));
            Assert.That(Status().Prediction, Is.Null);
            Assert.That(Status().History, Has.Length.EqualTo(9));
            Assert.That(Status().TelescopeNameMissing, Is.False);

            length = 700;
            plugin.UpdateDeviceInfo(device);
            Assert.That(() => Status().Samples, Is.EqualTo(1).After(3000, 10));
            Assert.That(() => Status().History, Is.Empty.After(3000, 10));
            Assert.That(Status().CoolingTimeConstantMinutes, Is.Null);
        } finally {
            await plugin.Teardown();
            root.Delete(true);
        }
    }

    [Test]
    public async Task ScoresOnlyCurrentRunsAndBreaksTheSeriesOnInvalidTemperature() {
        var root = Directory.CreateTempSubdirectory();
        var clock = new Clock();
        var profiles = new Mock<IProfileService>();
        profiles.SetupGet(service => service.ActiveProfile.Id).Returns(Guid.NewGuid());
        var plugin = new PredictiveFocusPlugin(Mock.Of<IFocuserMediator>(), profiles.Object, clock, root.FullName);
        var device = new FocuserInfo { DeviceId = "A", Connected = true, Temperature = 10 };

        try {
            await plugin.Initialize();
            var snapshot = (Func<object>)AppDomain.CurrentDomain.GetData(PredictiveFocusPlugin.StatusKey)!;
            LearningStatus Status() => (LearningStatus)snapshot();

            plugin.UpdateDeviceInfo(device);
            var oldResult = new AutoFocusInfo(10, 123, "L", clock.Now.UtcDateTime);
            for (int i = 0; i < 3; i++) {
                clock.Now = clock.Now.AddMinutes(1);
                plugin.AutoFocusRunStarting();
                plugin.UpdateEndAutoFocusRun(oldResult);
                plugin.UpdateEndAutoFocusRun(new AutoFocusInfo(10, 1000 + (i == 2 ? 2 : 0), "L", clock.Now.LocalDateTime));
            }

            Assert.That(() => Status().History?.Length, Is.EqualTo(3).After(3000, 10));
            Assert.That(Status().History![0].Error, Is.Null);

            plugin.AutoFocusRunStarting();
            plugin.UpdateEndAutoFocusRun(new AutoFocusInfo(double.NaN, 900, "L", clock.Now.UtcDateTime));
            Assert.That(Status().State, Is.EqualTo("noSensor"));
            plugin.UpdateDeviceInfo(device);
            Assert.That(() => Status().Samples, Is.EqualTo(1).After(3000, 10));
            Assert.That(Status().History, Has.Length.EqualTo(3));
            Assert.That(Status().Prediction, Is.Null);
        } finally {
            await plugin.Teardown();
            root.Delete(true);
        }
    }

    [TestCase(0)]
    [TestCase(18)]
    public async Task WallClockCorrectionCannotManufactureIndependentWindows(int correctionDays) {
        var clock = new Clock();
        var root = Directory.CreateTempSubdirectory();
        var profiles = new Mock<IProfileService>();
        profiles.SetupGet(service => service.ActiveProfile.Id).Returns(Guid.NewGuid());
        var plugin = new PredictiveFocusPlugin(Mock.Of<IFocuserMediator>(), profiles.Object, clock, root.FullName);
        var device = new FocuserInfo { DeviceId = "A", Connected = true };

        void Series(bool variable) {
            for (var t = 0; t < (variable ? 115 : 46); t++) {
                device.Temperature = variable ? TestSeries.Air(t) : 0;
                plugin.UpdateDeviceInfo(device);
                if (t % 5 == 0) {
                    var position = variable ? TestSeries.Position(t, 15, 45, 600, 5000)
                        : 5000 + 500 * Math.Exp(-t / 15d);
                    plugin.AutoFocusRunStarting();
                    plugin.UpdateEndAutoFocusRun(new AutoFocusInfo(
                        device.Temperature, position, "L", clock.GetUtcNow().UtcDateTime));
                }

                clock.Now = clock.Now.AddMinutes(1);
            }
        }

        try {
            await plugin.Initialize();
            Series(false);
            clock.Correction = TimeSpan.FromDays(correctionDays);
            plugin.UpdateUserFocused(device);
            Series(false);
            clock.Now = clock.Now.AddDays(1);
            plugin.UpdateUserFocused(device);
            Series(true);
            await plugin.Teardown();

            var file = root.GetFiles("model-v3.json", SearchOption.AllDirectories).Single();
            using var json = JsonDocument.Parse(File.ReadAllText(file.FullName));
            var windows = json.RootElement.GetProperty("Series");
            Assert.That(windows.GetArrayLength(), Is.EqualTo(2));
            Assert.That(windows[1].GetProperty("Filters").EnumerateObject().Any(), Is.False);
        } finally {
            await plugin.Teardown();
            root.Delete(true);
        }
    }

    [Test]
    public async Task BackwardsUtcDuringAutofocusOnlyDiscardsTheAmbiguousRun() {
        var clock = new Clock();
        var root = Directory.CreateTempSubdirectory();
        var profiles = new Mock<IProfileService>();
        profiles.SetupGet(service => service.ActiveProfile.Id).Returns(Guid.NewGuid());
        var plugin = new PredictiveFocusPlugin(Mock.Of<IFocuserMediator>(), profiles.Object, clock, root.FullName);
        try {
            await plugin.Initialize();
            var snapshot = (Func<object>)AppDomain.CurrentDomain.GetData(PredictiveFocusPlugin.StatusKey)!;
            LearningStatus Status() => (LearningStatus)snapshot();
            plugin.UpdateDeviceInfo(new FocuserInfo { DeviceId = "A", Connected = true, Temperature = 0 });
            Assert.That(() => Status().Samples, Is.EqualTo(1).After(3000, 10));
            plugin.AutoFocusRunStarting();
            clock.Now = clock.Now.AddMinutes(1);
            clock.Correction = TimeSpan.FromHours(-1);
            plugin.UpdateEndAutoFocusRun(new AutoFocusInfo(0, 5000, "L", clock.GetUtcNow().UtcDateTime));
            Assert.That(Status().State, Is.EqualTo("learning"));
            plugin.AutoFocusRunStarting();
            plugin.UpdateEndAutoFocusRun(new AutoFocusInfo(0, 5010, "L", clock.GetUtcNow().UtcDateTime));
            Assert.That(() => Status().Samples, Is.EqualTo(2).After(3000, 10));
            Assert.That(Status().History!.Single().Position, Is.EqualTo(5010));
        } finally {
            await plugin.Teardown();
            root.Delete(true);
        }
    }
}
