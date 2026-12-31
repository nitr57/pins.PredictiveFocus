# Predictive Focus

This optional PI.N.S. plugin learns from the focuser's temperature probe and successful autofocus runs. It starts listening when PI.N.S. loads the plugin. It never commands equipment, adjusts focus settings or schedules autofocus. Keep using your usual autofocus routine.

## Install

On the standard ARM64 Pi image with the observing user `pi`, install the optional `pins-plugin-predictivefocus` Debian package with PI.N.S. stopped. The [package workflow](https://github.com/nitr57/pins/actions/workflows/build-package-plugin-predictivefocus.yml) runs the plugin tests and packages just the plugin DLL. The Touch-N-Stars server and web app ship separately in `pins-plugin-touch-n-stars`. For the display you need a server with the status route below and an app with the **Focus → Predictive Focus** tab. Update standalone clients separately.

For a different observing user or data directory, install from source instead. Use one copy of the plugin per installation.

### Build from source

Use the .NET 10 SDK specified in the [PI.N.S. checkout](https://github.com/nitr57/pins). From the root of that checkout, run

```sh
git clone https://github.com/nitr57/pins.PredictiveFocus.git NINA.Plugins/pins.PredictiveFocus
cd NINA.Plugins/pins.PredictiveFocus
dotnet test tests/PINS.PredictiveFocus.Tests -c Release -m:1 -p:GeneratePackageOnBuild=false
```

The tests build the plugin. For a separate checkout, run the same command from the plugin repository with `-p:PinsRoot=/absolute/path/to/pins`. To build the DLL alone, run `dotnet build src/PINS.PredictiveFocus -c Release -m:1 -p:GeneratePackageOnBuild=false` with the same path option if needed.

With PI.N.S. stopped, install just the plugin DLL in the observing user's plugin folder. PI.N.S. provides its dependencies.

```sh
install -Dm644 src/PINS.PredictiveFocus/bin/Release/net10.0/PINS.PredictiveFocus.dll \
  "${XDG_DATA_HOME:-$HOME/.local/share}/NINA/Plugins/3.0.0/PredictiveFocus/PINS.PredictiveFocus.dll"
```

## First night

1. Restart PI.N.S. and connect a focuser with a temperature probe. Under **Focus → Predictive Focus**, check that the sample count increases. If the server started first, allow up to 30 seconds for the tab to appear. Learning continues with the app closed.
2. Keep the existing autofocus schedule. Connect early enough to capture the initial cooldown. The first calibration needs at least eight successful runs and visible curvature. It may take several nights to see a reliable estimate. A missing coefficient is normal when air temperature is steady or falls at a constant rate.
3. After reconnecting, confirm that the history remains and the live estimate waits for new measurements. A storage warning means the current session may only be available in memory. Back up the data directory before investigating.

To stop learning, stop PI.N.S., remove the optional plugin package or the manually installed DLL, then restart PI.N.S. The stored observations remain on disk.

## Reading the results

- Connect early so the first samples capture cooling. The plugin samples valid focuser reports at approximately 30-second intervals and records another sample when autofocus succeeds.
- The live estimate is for the last autofocus filter, even if the wheel has since moved. The ± value is an estimated uncertainty in focuser steps. The cooling time constant τ describes how quickly the setup responds. A time constant of 60 minutes means about **three hours** to remove 95% of the starting difference at constant air temperature.
- History shows the estimate made with the new temperature **before** learning the measured position. Positive error means the estimate was higher than the measured position. A dash means no estimate was available.
- The display summarizes the last 30 autofocus results for this optical setup. Mean absolute error uses all scored results. The comparison uses only runs with both a thermal prediction and a direct temperature estimate. Lower is better.
- A disconnect, device, profile, telescope name or focal length change, invalid probe reading, gap over five minutes, probe change of at least 3 °C within five minutes, manual focus notification or successful Touch-N-Stars ETA tilt adjustment starts a fresh series. A new series retains the learned time constant, slopes and history for that setup, but fits a fresh initial offset. Manual moves through the Touch-N-Stars focuser controls do not send this notification. Reconnect after changes to the optical train or the focuser zero point made outside these notifications. Give each setup a unique telescope name or PI.N.S. profile. Two unnamed telescopes with the same focuser, profile and focal length share one calibration.

The plugin expects a start notification and a timestamped successful completion from the built-in autofocus or Hocus Focus. It ignores completions dated before the start. The mediator provides no run ID or cancellation event. After cancelling autofocus, start a new normal run or reconnect before running the aberration inspector so its completion cannot be mistaken for the cancelled run.

## Model and storage

The model assumes a free-hanging probe measures air temperature. A motor or electronics temperature may behave differently. The plugin estimates a delayed temperature T using the first-order energy balance dT/dt = (air − T)/τ with linear interpolation between samples. See [Lienhard and Lienhard, A Heat Transfer Textbook, chapter 5](https://bpb-us-e1.wpmucdn.com/sites.mit.edu/dist/6/1810/files/2024/04/AHTTv600.pdf#page=211). The time constant τ is the time to remove about 63% of a temperature difference under constant conditions. After 3τ about 5% remains. The plugin estimates an effective focus response, not the physical temperature of any individual mirror or lens.

### Learning the cooling time

If a telescope comes from a warm car, the probe may already read 0 °C while focus still changes. Keep collecting autofocus results on the same filter during cooldown. For each trial τ from 5 to 240 minutes the plugin integrates the entire probe trace. It models the measured position as an intercept plus kT and an initial offset times exp(−t/τ). Each filter has a separate zero point and offset in each series. Position changes can reveal τ even at constant air temperature.

The fit uses [variable projection](https://www.nist.gov/publications/variable-projection-nonlinear-least-squares-problems). It solves the linear terms for each candidate and compares residuals. The temperature term used to compare candidates is temporary. At least eight distinct autofocus times spanning at least one fitted time constant are required. The curve must beat a model that combines a direct probe response with linear mechanical drift. This improvement must survive removing any one measurement. To screen out random walks, the root mean square of the predicted changes between successive runs of each filter must exceed twice that of the change errors. If individual filters have too few measurements, the plugin can fit a common transient with a separate intercept for each filter. This assumes a similar thermal response across those filters.

The range of plausible times uses the [profile sum of squares approach](https://www.graphpad.com/guides/prism/latest/curve-fitting/reg_how_confidence_intervals_are_c.htm). A candidate is included when its residual sum of squares is within (t × σ)² of the minimum. The plugin uses rounded [two-sided 95% Student t critical values](https://www.itl.nist.gov/div898/handbook/eda/section3/eda3672.htm) and the residual standard deviation with fitted parameters deducted from the degrees of freedom, with a floor of half a focuser step. A wide range or an unstable omission fit prevents learning. The 5–240 minute range, precision thresholds and noise floor are engineering choices. A single time constant approximates a system that may have several thermal components.

To limit work on a Pi, the cooling fit uses up to 32 points, keeping the first 16 and sampling the rest across the series. A filter retains up to 256 recent measurements. Filter estimates must share a plausible time and have a narrow combined range. Otherwise the plugin withholds a common time constant. The plugin stores one contribution per 12-hour window starting with a contributing series, so a reconnect cannot add another vote in that window. Conflicting restarts in one window stay separate during fitting. Only one result is saved, preferring more calibrated filters and then the tighter relative range. Across up to 12 recent windows, a majority of the ranges must support the median. The optional status field `CoolingTimeConstantMinutes` is null until a time constant is learned.

### Learning steps per degree

The exclusion period starts with the first sample or a new transient. It lasts at least three times the larger upper bound from the current series and the historical consensus. There is also a two-hour minimum until the current estimate agrees with at least two earlier observing windows timed on the same system boot. After a reboot, saved calibrations still inform predictions and can extend the minimum. A single short estimate cannot shorten that minimum. No manual timer is needed.

Learning k requires at least eight late measurements, at least 0.3 °C probe variation and independent temperature variation after removing the intercept, exponential tail and linear time trend. A steady fall in temperature can be indistinguishable from mechanical drift. In that case the coefficient stays unknown or retains its previous value. The slope must agree within 5% across the current plausible time range, or across all 5–240 minutes when the current series has no estimate. It must remain stable when any one observation is omitted and its estimated uncertainty must be at most 25% of its magnitude. When the tube and mirror cool at different rates, a slow drift can still look like a response to changing air temperature. The plugin repeats the fit with an additional exponential decay, trying time constants at least twice the main value and up to 600 minutes. It rejects the coefficient if too little independent temperature variation remains or if the change in slope plus its uncertainty exceeds 25%. This is a sensitivity check. The displayed time constant describes one effective response and cannot identify the physical cooling time of each part.

Sparse alternating filters can contribute a shared slope after independently fitting their zero points. A filter that learns its own slope can still support the other filters. A forecast only uses historical slopes compatible with the time range actually used for that forecast.

### Predictions

Estimates require a learned time constant and at least four runs on the same filter spanning half the upper time bound. Without a calibrated slope, estimates are only available when the temperature contribution cancels, such as during constant air temperature. A new temperature trend can make the estimate disappear until enough independent data is available. A fitted level and initial offset limit sensitivity to the latest measurement. The plugin withholds a forecast if extrapolation, outliers or uncertainty make it unreliable. `PredictionUncertaintySteps` combines residual noise, extrapolation and variation across plausible time constants and slopes. It is an approximate half-width for comparison with real autofocus results. It cannot account for every mechanical or thermal effect. The direct comparison applies the calibrated slope to the air temperature change since the preceding run on the same filter.

### Files and upgrades

Data stays under `${XDG_DATA_HOME:-$HOME/.local/share}/NINA/PredictiveFocus/<profile-id>/<setup-hash>/`. The hash covers the focuser identity, trimmed telescope name and positive configured focal length. A different key starts a fresh model. Daily UTC JSONL files contain observations, series IDs and estimates. Sampling and cooling intervals use a monotonic clock across reconnects. A Linux boot identifier and elapsed time keep restarts on the same boot in the correct observing window even if UTC changes. A backward clock correction during autofocus discards the ambiguous result and keeps the existing series. The plugin does not automatically delete the logs.

The atomically replaced `model-v3.json` holds recent results, time ranges and per-window slopes with uncertainties. In the same setup directory, valid v1, v2 and early v3 preview files without a fit revision supply history only. Old pooled coefficients and unverified time constants are relearned. Older files remain untouched. The previous good v3 file is kept as `.bak`. If recovery succeeds, the damaged original is preserved on the next save. Without a usable backup, a damaged file is left untouched and learning continues in memory.

To reset one setup, stop PI.N.S. and move that setup's entire directory to a backup location. Restart PI.N.S. to create a fresh directory. To reclaim space without resetting, archive older JSONL files only. The model is not reconstructed from daily logs.

The read-only Touch-N-Stars endpoint `GET /api/predictive-focus/status` returns `Success`, `Installed` and `Response`. The app hides the tab when the plugin is absent. The server resolves `PINS.PredictiveFocus.Status.v1` (`Func<object>`) at request time and signals ETA adjustments through `PINS.PredictiveFocus.TiltChanged.v1` (`Action`). Both delegates live in the shared AppDomain so neither plugin loads an assembly from the other.

## License

[Mozilla Public License 2.0](LICENSE)
