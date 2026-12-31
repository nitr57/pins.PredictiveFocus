using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PINS.PredictiveFocus;

internal sealed record Reading(
    Guid Profile, string Device, DateTimeOffset Time, double Temperature,
    string? Filter = null, double? Position = null);

internal sealed record LearningStatus(
    string State, DateTimeOffset? LastSample = null, double? Temperature = null,
    int Samples = 0, string? Filter = null, double? Prediction = null,
    double? Coefficient = null, bool StorageError = false, Observation[]? History = null);

internal sealed class LearningSession {
    private const int HistoryLimit = 30;
    private static readonly JsonSerializerOptions LoadOptions = new() {
        RespectRequiredConstructorParameters = true
    };

    private sealed class SavedData {
        [JsonRequired]
        public Dictionary<string, Calibration> Filters { get; set; } = new();

        [JsonRequired]
        public List<Observation> History { get; set; } = [];

        public bool IsValid() {
            if (Filters == null || History == null || History.Count > HistoryLimit) {
                return false;
            }

            foreach (var calibration in Filters.Values) {
                if (calibration == null || !double.IsFinite(calibration.SumSquaredTemperature)
                    || calibration.SumSquaredTemperature < 0 || !double.IsFinite(calibration.SumTemperaturePosition)
                    || !double.IsFinite(calibration.Slope ?? 0)
                    || (calibration.SumSquaredTemperature == 0 && calibration.SumTemperaturePosition != 0)) {
                    return false;
                }
            }

            return History.All(row => row != null && row.Filter != null && Filters.ContainsKey(row.Filter)
                && row.Temperature is >= -100 and <= 100 && row.Position is >= 0 and < int.MaxValue
                && double.IsFinite(row.Predicted ?? 0) && double.IsFinite(row.Direct ?? 0));
        }
    }

    private readonly string directory;
    private readonly string modelPath;
    private readonly Action<Exception> report;
    private readonly Guid sessionId = Guid.NewGuid();
    private readonly FocusModel model = new();
    private readonly SavedData saved = new();
    private string? filter;
    private int samples;
    private bool storageError;
    private bool canSave = true;

    public LearningSession(string root, Guid profile, string device, Action<Exception> report) {
        this.report = report;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(device)));
        directory = Path.Combine(root, profile.ToString("N"), key);
        modelPath = Path.Combine(directory, "model-v1.json");

        try {
            Directory.CreateDirectory(directory);
            if (File.Exists(modelPath)) {
                var data = JsonSerializer.Deserialize<SavedData>(File.ReadAllText(modelPath), LoadOptions);
                if (data == null || !data.IsValid()) {
                    throw new JsonException("Invalid predictive focus calibration.");
                }

                saved = data;
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
            // Keep a damaged file intact for diagnosis and continue learning in memory.
            canSave = false;
            StorageFailed(ex);
        }
    }

    public LearningStatus Record(Reading reading) {
        model.Sample(reading.Time, reading.Temperature);
        samples++;

        Observation? result = null;
        if (reading.Filter != null && reading.Position is double position) {
            filter = reading.Filter;
            if (!saved.Filters.TryGetValue(filter, out var calibration)) {
                calibration = new Calibration();
                saved.Filters.Add(filter, calibration);
            }

            result = model.Observe(reading.Time, filter, position, calibration);
            saved.History.Insert(0, result);
            if (saved.History.Count > HistoryLimit) {
                saved.History.RemoveAt(HistoryLimit);
            }
        }

        var current = filter == null ? null : saved.Filters[filter];
        var prediction = current == null ? null : model.Predict(filter!, current);

        try {
            var path = Path.Combine(directory, $"{reading.Time:yyyy-MM-dd}.jsonl");
            var entry = new { sessionId, reading, prediction, predictionFilter = filter, result };
            File.AppendAllText(path, JsonSerializer.Serialize(entry) + Environment.NewLine);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            StorageFailed(ex);
        }

        // A blocked daily log must not cost us a night's calibration.
        if (result != null && canSave) {
            try {
                File.WriteAllText(modelPath + ".tmp", JsonSerializer.Serialize(saved));
                File.Move(modelPath + ".tmp", modelPath, true);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                StorageFailed(ex);
            }
        }

        return new LearningStatus("learning", reading.Time, reading.Temperature, samples,
            filter, prediction, current?.Slope, storageError, saved.History.ToArray());
    }

    private void StorageFailed(Exception ex) {
        if (!storageError) {
            report(ex);
        }

        storageError = true;
    }
}
