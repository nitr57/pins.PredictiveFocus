using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PINS.PredictiveFocus;

internal sealed record Reading(
    Guid Profile, string Device, DateTimeOffset Time, double Temperature,
    string? Filter = null, double? Position = null, string Telescope = "",
    double FocalLength = 0, DateTimeOffset? ModelTime = null,
    [property: JsonIgnore] BootStamp? Stamp = null);

internal sealed record LearningStatus(
    string State, DateTimeOffset? LastSample = null, double? Temperature = null,
    int Samples = 0, string? Filter = null, double? Prediction = null,
    double? Coefficient = null, bool StorageError = false, Observation[]? History = null,
    int? CoolingTimeConstantMinutes = null, double? PredictionUncertaintySteps = null, bool TelescopeNameMissing = false);

internal sealed class LearningSession {
    private const int HistoryLimit = 30;
    private const int CurrentFitRevision = 1;
    private static readonly JsonSerializerOptions LoadOptions = new() {
        RespectRequiredConstructorParameters = true
    };

    private sealed record LegacyCalibration(double SumSquaredTemperature, double SumTemperaturePosition);

    private sealed record LegacyData(Dictionary<string, LegacyCalibration> Filters,
        List<Observation> History, int[]? CoolingMinutes = null) {

        public bool Valid(bool versionTwo) {
            if (Filters == null || !ValidHistory(History) || History.Any(row => !Filters.ContainsKey(row.Filter))) {
                return false;
            }

            if (versionTwo && (CoolingMinutes == null || CoolingMinutes.Length > 9 ||
                CoolingMinutes.Any(t => t is < ThermalFit.MinimumMinutes or > ThermalFit.MaximumMinutes))) {
                return false;
            }

            return Filters.Values.All(c => c != null && double.IsFinite(c.SumSquaredTemperature)
                && c.SumSquaredTemperature >= 0 && double.IsFinite(c.SumTemperaturePosition)
                && (c.SumSquaredTemperature == 0 ? c.SumTemperaturePosition == 0
                    : double.IsFinite(c.SumTemperaturePosition / c.SumSquaredTemperature)));
        }
    }

    private static bool ValidHistory(List<Observation>? history) =>
        history != null && history.Count <= HistoryLimit && history.All(row =>
            row != null && row.Filter != null && row.Temperature is >= -100 and <= 100
            && row.Position is >= 0 and < int.MaxValue && double.IsFinite(row.Predicted ?? 0)
            && double.IsFinite(row.Direct ?? 0) && (row.PredictionUncertaintySteps == null
                || row.PredictionUncertaintySteps is >= 0 and < double.PositiveInfinity));

    private sealed class SavedData {
        public int FitRevision { get; set; }

        [JsonRequired]
        public List<Observation> History { get; set; } = [];

        [JsonRequired]
        public SeriesFit[] Series { get; set; } = [];

        public bool Valid() => FitRevision is 0 or CurrentFitRevision && ValidHistory(History)
            && Series != null && Series.Length <= FocusModel.HistoryLimit
            && Series.All(s => s != null && s.Valid()) && Series.Select(s => s.Id).Distinct().Count() == Series.Length;
    }

    private readonly string directory;
    private readonly string modelPath;
    private readonly Action<Exception> report;
    private readonly FocusModel model;
    private readonly SavedData saved = new();
    private string? filter;
    private int samples;
    private bool storageError;
    private bool canSave = true;
    private bool recoveredBackup;

    private static SavedData Load(string path) {
        var data = JsonSerializer.Deserialize<SavedData>(File.ReadAllText(path), LoadOptions);
        if (data == null || !data.Valid()) {
            throw new JsonException("Invalid predictive focus calibration.");
        }

        return data;
    }

    public LearningSession(string root, Guid profile, string device, Action<Exception> report,
        string telescope = "", double focalLength = 0) {
        this.report = report;
        var identity = string.IsNullOrWhiteSpace(telescope) ? device : device + "\0" + telescope.Trim();
        if (focalLength > 0) {
            identity += "\0focal-mm\0" + focalLength.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        }

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        directory = Path.Combine(root, profile.ToString("N"), key);
        modelPath = Path.Combine(directory, "model-v3.json");
        var versionTwo = File.Exists(Path.Combine(directory, "model-v2.json"));
        var legacyPath = Path.Combine(directory, versionTwo ? "model-v2.json" : "model-v1.json");

        try {
            Directory.CreateDirectory(directory);
            var backup = modelPath + ".bak";
            if (File.Exists(modelPath) || File.Exists(backup)) {
                try {
                    saved = Load(modelPath);
                } catch (Exception ex) when ((ex is IOException or JsonException) && File.Exists(backup)) {
                    saved = Load(backup);
                    recoveredBackup = true;
                    StorageFailed(ex);
                }
            } else if (File.Exists(legacyPath)) {
                var old = JsonSerializer.Deserialize<LegacyData>(File.ReadAllText(legacyPath), LoadOptions);
                if (old == null || !old.Valid(versionTwo)) {
                    throw new JsonException("Invalid legacy predictive focus calibration.");
                }

                // Older pooled slopes and point estimates cannot be rechecked.
                // Keep their scores and leave the original files untouched.
                saved.History = old.History;
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
            // Keep a damaged file intact for diagnosis and continue learning in memory.
            canSave = false;
            StorageFailed(ex);
        }

        // Preview v3 fits lack the independent slow-tail and joint-baseline
        // checks. Keep their observations, but do not seed a new calibration.
        if (saved.FitRevision == 0) {
            saved.Series = [];
            saved.FitRevision = CurrentFitRevision;
        }

        model = new FocusModel(saved.Series);
    }

    public LearningStatus Record(Reading reading) {
        var time = reading.ModelTime ?? reading.Time;
        if (model.Sample(time, reading.Temperature, reading.Stamp)) {
            filter = null;
            samples = 0;
        }

        samples++;
        Observation? result = null;
        if (reading.Filter != null && reading.Position is double position) {
            filter = reading.Filter;
            result = model.Observe(time, filter, position) with { Time = reading.Time };
            saved.Series = model.History;
            saved.History.Insert(0, result);
            if (saved.History.Count > HistoryLimit) {
                saved.History.RemoveAt(HistoryLimit);
            }
        }

        var current = filter == null ? null : model.Coefficient(filter);
        var prediction = filter == null ? null : model.Predict(filter);

        try {
            var path = Path.Combine(directory, $"{reading.Time:yyyy-MM-dd}.jsonl");
            var entry = new {
                sessionId = model.SeriesId, reading, prediction = prediction?.Position, predictionFilter = filter, result,
                predictionUncertaintySteps = prediction?.Uncertainty,
                coolingTimeConstantMinutes = model.CoolingMinutes
            };
            File.AppendAllText(path, JsonSerializer.Serialize(entry) + Environment.NewLine);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            StorageFailed(ex);
        }

        // A blocked daily log must not cost us a night's calibration.
        if (result != null && canSave) {
            try {
                using (var file = File.Create(modelPath + ".tmp")) {
                    JsonSerializer.Serialize(file, saved);
                    file.Flush(flushToDisk: true);
                }

                if (File.Exists(modelPath)) {
                    var backup = recoveredBackup ? $".damaged-{Guid.NewGuid():N}" : ".bak";
                    File.Replace(modelPath + ".tmp", modelPath, modelPath + backup);
                } else {
                    File.Move(modelPath + ".tmp", modelPath);
                }

                recoveredBackup = false;
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                StorageFailed(ex);
            }
        }

        return new LearningStatus("learning", reading.Time, reading.Temperature, samples,
            filter, prediction?.Position, current?.Value, storageError, saved.History.ToArray(),
            model.CoolingMinutes, prediction?.Uncertainty, string.IsNullOrWhiteSpace(reading.Telescope));
    }

    private void StorageFailed(Exception ex) {
        if (!storageError) {
            report(ex);
        }

        storageError = true;
    }
}
