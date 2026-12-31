namespace PINS.PredictiveFocus;

internal static class TestSeries {
    public static SeriesFit Known(int minutes, double? slope = null, string filter = "L") {
        var filters = new Dictionary<string, SlopeEstimate>();
        if (slope is double value) {
            filters.Add(filter, new SlopeEstimate(value, 0.5, 12, minutes, minutes));
        }

        return new SeriesFit(Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddDays(-1),
            new CoolingRange(minutes, minutes, minutes), filters);
    }

    // Exact first-order response to 3 * sin(2*pi*t/180) plus a free initial offset.
    public static double Air(double minutes) => 3 * Math.Sin(Math.PI * minutes / 90);

    public static double Position(double minutes, double tau, double slope, double offset, double level) {
        var phase = Math.PI * minutes / 90;
        var rate = Math.PI * tau / 90;
        var response = 3 * (Math.Sin(phase) - rate * Math.Cos(phase)) / (1 + rate * rate);
        return level + slope * response + offset * Math.Exp(-minutes / tau);
    }
}
