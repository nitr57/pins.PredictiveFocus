using NINA.Core.Utility;
using NINA.Equipment.Equipment.MyFocuser;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Plugin;
using NINA.Plugin.Interfaces;
using NINA.Profile.Interfaces;
using System.ComponentModel.Composition;
using System.Threading.Channels;

namespace PINS.PredictiveFocus;

[Export(typeof(IPluginManifest))]
public sealed class PredictiveFocusPlugin : PluginBase, IFocuserConsumer {
    // Core-library delegates work across the plugins' separate AssemblyLoadContexts.
    internal const string StatusKey = "PINS.PredictiveFocus.Status.v1";
    internal const string TiltKey = "PINS.PredictiveFocus.TiltChanged.v1";
    private readonly IFocuserMediator mediator;
    private readonly IProfileService profiles;
    private readonly TimeProvider clock;
    private readonly string root;
    private readonly object gate = new();
    private readonly Channel<(long Epoch, Reading Reading)> queue = Channel.CreateUnbounded<(long, Reading)>(
        new UnboundedChannelOptions { SingleReader = true });

    private Task worker = Task.CompletedTask;
    private LearningStatus status = new("waiting");
    private bool running;
    private long epoch;
    private Guid profile;
    private string? device;
    private DateTimeOffset? lastSample;
    private DateTimeOffset? started;

    [ImportingConstructor]
    public PredictiveFocusPlugin(IFocuserMediator mediator, IProfileService profiles)
        : this(mediator, profiles, TimeProvider.System, StorageRoot()) {
    }

    internal PredictiveFocusPlugin(IFocuserMediator mediator, IProfileService profiles, TimeProvider clock, string root) {
        this.mediator = mediator;
        this.profiles = profiles;
        this.clock = clock;
        this.root = root;
    }

    private static string StorageRoot() {
        // On first use GetFolderPath can return an empty string until XDG_DATA_HOME
        // exists. Never write a calibration relative to the process working directory.
        var data = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);

        return Path.Combine(data, "NINA", "PredictiveFocus");
    }

    public override Task Initialize() {
        lock (gate) {
            if (running) {
                return Task.CompletedTask;
            }

            running = true;
            worker = Task.Run(ProcessAsync);
            profiles.ProfileChanged += ProfileChanged;
            mediator.RegisterConsumer(this);
            AppDomain.CurrentDomain.SetData(StatusKey, (Func<object>)Snapshot);
            AppDomain.CurrentDomain.SetData(TiltKey, (Action)Restart);
        }

        return Task.CompletedTask;
    }

    private object Snapshot() {
        lock (gate) {
            if (lastSample != null && HasGap(clock.GetUtcNow())) {
                Reset("waiting");
            }

            return status;
        }
    }

    private void ProfileChanged(object? sender, EventArgs e) {
        Restart();
    }

    public void UpdateUserFocused(FocuserInfo info) {
        Restart();
    }

    private void Restart() {
        lock (gate) {
            Reset("waiting");
        }
    }

    private void Reset(string state) {
        epoch++;
        device = null;
        started = null;
        lastSample = null;
        status = new LearningStatus(state);
    }

    private static bool Valid(double temperature) {
        return double.IsFinite(temperature) && temperature is >= -100 and <= 100;
    }

    private bool HasGap(DateTimeOffset now) {
        return now < lastSample || now - lastSample > TimeSpan.FromMinutes(5);
    }

    public void UpdateDeviceInfo(FocuserInfo info) {
        lock (gate) {
            if (!running) {
                return;
            }

            var id = profiles.ActiveProfile?.Id;
            if (info?.Connected != true || id == null) {
                Reset("waiting");
                return;
            }

            if (!Valid(info.Temperature)) {
                Reset("noSensor");
                return;
            }

            var name = string.IsNullOrWhiteSpace(info.DeviceId) ? info.Name : info.DeviceId;
            if (string.IsNullOrWhiteSpace(name)) {
                Reset("waiting");
                return;
            }

            var now = clock.GetUtcNow();
            if (profile != id || device != name || HasGap(now)) {
                Reset("waiting");
                device = name;
                profile = id.Value;
            }

            if (now - lastSample < TimeSpan.FromSeconds(30)) {
                return;
            }

            lastSample = now;
            queue.Writer.TryWrite((epoch, new Reading(profile, name, now, info.Temperature)));
        }
    }

    public void AutoFocusRunStarting() {
        lock (gate) {
            started = running && device != null ? clock.GetUtcNow() : null;
        }
    }

    public void UpdateEndAutoFocusRun(AutoFocusInfo info) {
        lock (gate) {
            if (!running || device == null || started == null || info == null) {
                return;
            }

            var now = clock.GetUtcNow();
            if (profiles.ActiveProfile?.Id != profile || now < started || HasGap(now)) {
                Reset("waiting");
                return;
            }

            // Both built-in AF and Hocus Focus timestamp the report when it is generated.
            // A delayed completion must not consume the start of a newer run.
            if (info.Timestamp.ToUniversalTime() < started.Value.UtcDateTime) {
                return;
            }

            started = null;
            if (!Valid(info.Temperature)) {
                Reset("noSensor");
                return;
            }

            if (info.Position is not (>= 0 and < int.MaxValue)) {
                return;
            }

            lastSample = now;
            var reading = new Reading(
                profile, device, now, info.Temperature, info.Filter ?? string.Empty, info.Position);
            queue.Writer.TryWrite((epoch, reading));
        }
    }

    private async Task ProcessAsync() {
        long current = -1;
        LearningSession? session = null;
        await foreach (var (generation, reading) in queue.Reader.ReadAllAsync()) {
            LearningStatus next;
            try {
                if (current != generation || session == null) {
                    session = new LearningSession(root, reading.Profile, reading.Device, ex => Logger.Error(ex));
                    current = generation;
                }

                next = session.Record(reading);
            } catch (Exception ex) {
                Logger.Error(ex);
                session = null;
                next = new LearningStatus("error", StorageError: true);
            }

            lock (gate) {
                if (generation == epoch) {
                    status = next;
                }
            }
        }
    }

    public override Task Teardown() {
        Dispose();
        return worker;
    }

    public void Dispose() {
        lock (gate) {
            if (!running) {
                return;
            }

            running = false;
            profiles.ProfileChanged -= ProfileChanged;
            mediator.RemoveConsumer(this);
            AppDomain.CurrentDomain.SetData(StatusKey, null);
            AppDomain.CurrentDomain.SetData(TiltKey, null);
            queue.Writer.TryComplete();
        }
    }
}
