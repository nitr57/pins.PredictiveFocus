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
    private static readonly Guid BootId = ReadBootId();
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
    private string telescope = "";
    private double focalLength;
    private long? lastSample;
    private long? anchorTimestamp;
    private DateTimeOffset anchorTime;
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

    private static Guid ReadBootId() {
        // Linux monotonic timestamps are comparable across processes on one
        // boot. Fall back to an identity local to this plugin load.
        if (OperatingSystem.IsLinux()) {
            try {
                if (Guid.TryParse(File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim(), out var id)) {
                    return id;
                }
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                // A restricted /proc must not prevent learning.
            }
        }

        return Guid.NewGuid();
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
            if (lastSample != null && HasGap(clock.GetTimestamp())) {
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

    private TimeSpan SinceLast(long timestamp) =>
        lastSample is long last ? clock.GetElapsedTime(last, timestamp) : TimeSpan.Zero;

    private bool HasGap(long timestamp) {
        var elapsed = SinceLast(timestamp);
        return elapsed < TimeSpan.Zero || elapsed > TimeSpan.FromMinutes(5);
    }

    private static double FocalLength(IProfile active) {
        var length = active.TelescopeSettings?.FocalLength ?? 0;
        return double.IsFinite(length) && length > 0 ? length : 0;
    }

    private void Enqueue(long timestamp, Reading reading) {
        // Keep UTC for reports and filenames. GPS/NTP corrections must not age
        // the telescope or skip the exclusion period on a Pi without an RTC.
        if (anchorTimestamp == null) {
            anchorTimestamp = timestamp;
            anchorTime = reading.Time;
        }

        lastSample = timestamp;
        queue.Writer.TryWrite((epoch, reading with {
            ModelTime = anchorTime + clock.GetElapsedTime(anchorTimestamp.Value, timestamp),
            Stamp = new BootStamp(BootId, clock.GetElapsedTime(0, timestamp).Ticks),
            FocalLength = focalLength
        }));
    }

    public void UpdateDeviceInfo(FocuserInfo info) {
        lock (gate) {
            if (!running) {
                return;
            }

            var active = profiles.ActiveProfile;
            var id = active?.Id;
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
            var timestamp = clock.GetTimestamp();
            var optics = active!.TelescopeSettings?.Name?.Trim() ?? "";
            var length = FocalLength(active);
            if (profile != id || device != name || telescope != optics || focalLength != length || HasGap(timestamp)) {
                Reset("waiting");
                device = name;
                telescope = optics;
                focalLength = length;
                profile = id.Value;
            }

            if (lastSample != null && SinceLast(timestamp) < TimeSpan.FromSeconds(30)) {
                return;
            }

            Enqueue(timestamp, new Reading(profile, name, now, info.Temperature, Telescope: telescope));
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
            var timestamp = clock.GetTimestamp();
            var active = profiles.ActiveProfile;
            if (active?.Id != profile || (active.TelescopeSettings?.Name?.Trim() ?? "") != telescope
                || FocalLength(active) != focalLength || HasGap(timestamp)) {
                Reset("waiting");
                return;
            }

            if (now < started) {
                // UTC was set back during this run. Its report timestamp is
                // ambiguous, but the monotonic series is still continuous.
                started = null;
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

            var reading = new Reading(
                profile, device, now, info.Temperature, info.Filter ?? string.Empty, info.Position, telescope);
            Enqueue(timestamp, reading);
        }
    }

    private async Task ProcessAsync() {
        long current = -1;
        LearningSession? session = null;
        await foreach (var (generation, reading) in queue.Reader.ReadAllAsync()) {
            LearningStatus next;
            try {
                if (current != generation || session == null) {
                    session = new LearningSession(
                        root, reading.Profile, reading.Device, ex => Logger.Error(ex), reading.Telescope, reading.FocalLength);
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
