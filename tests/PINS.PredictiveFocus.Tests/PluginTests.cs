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

        public override DateTimeOffset GetUtcNow() => Now;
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
            clock.Now = clock.Now.AddSeconds(29);
            plugin.UpdateDeviceInfo(info);
            clock.Now = clock.Now.AddSeconds(1);
            plugin.UpdateDeviceInfo(info);
            Assert.That(() => Status().Samples, Is.EqualTo(2).After(3000, 10));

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
            Assert.That(Status().History![0].Error, Is.EqualTo(-2));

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
}
