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
2. Keep the existing autofocus schedule. Check for an estimate after two successful runs on one filter, then compare the next estimate with the third measured position. A missing coefficient is normal until the probe has recorded enough temperature change at autofocus.
3. After reconnecting, confirm that the history remains and the live estimate waits for new measurements. A storage warning means the current session may only be available in memory. Back up the data directory before investigating.

To stop learning, stop PI.N.S., remove the optional plugin package or the manually installed DLL, then restart PI.N.S. The stored observations remain on disk.

## Reading the results

- Connect early so the first samples capture cooling. The plugin samples valid focuser reports at approximately 30-second intervals and records another sample when autofocus succeeds.
- Two successful runs on the same filter establish a reference and an initial drift estimate. The live estimate is for the last autofocus filter, even if the wheel has since moved.
- From the third run on that filter, history shows the prediction made with the new temperature **before** learning the measured position. Positive error means the estimate was higher than the measured position. The live estimate then starts at the new measurement.
- The display summarizes the last 30 autofocus results for this profile and focuser. Mean absolute error uses all scored results. The comparison uses only runs with both a thermal prediction and a direct temperature estimate. Lower is better.
- A disconnect, device or profile change, invalid probe reading, gap over five minutes, backwards clock change, manual focus notification or successful Touch-N-Stars ETA tilt adjustment starts a fresh series. A new series retains learned slopes and history. Manual moves through the Touch-N-Stars focuser controls do not send this notification. Reconnect after changes to the optical train or the focuser zero point made outside these notifications. Use separate profiles for different telescopes sharing a focuser.

The plugin expects a start notification and a timestamped successful completion from the built-in autofocus or Hocus Focus. It ignores completions dated before the start. The mediator provides no run ID or cancellation event. After cancelling autofocus, start a new normal run or reconnect before running the aberration inspector so its completion cannot be mistaken for the cancelled run.

## Model and storage

The model assumes a free-hanging probe measures air temperature. A motor or electronics temperature may behave differently. The plugin estimates a delayed temperature T using the first-order energy balance dT/dt = (air − T)/τ with linear interpolation between samples. See [Lienhard and Lienhard, A Heat Transfer Textbook, chapter 5](https://bpb-us-e1.wpmucdn.com/sites.mit.edu/dist/6/1810/files/2024/04/AHTTv600.pdf#page=211). The fixed 10-minute time constant is experimental. Judge its usefulness for your telescope from the measured errors over several nights.

For each filter, the slope k in steps per °C is a least-squares fit to measured position versus air temperature. Centering within each series removes changes of zero point. A series contributes once its air temperature spans 0.3 °C. The residual position after subtracting kT is fitted against exp(−t/τ) with an intercept to estimate the initial thermal offset. Until a slope is available, only this decaying term is used. Both estimates start from the last successful same-filter position. The direct estimate uses k times the air temperature change.

Data stays under `${XDG_DATA_HOME:-$HOME/.local/share}/NINA/PredictiveFocus/<profile-id>/<device-hash>/`. Daily UTC JSONL files contain observations, series IDs and estimates. The plugin does not automatically delete them. To reclaim space, archive older JSONL files while PI.N.S. is stopped. The atomically replaced `model-v1.json` holds calibration sums and recent results. If the file cannot be read, learning continues in memory and the damaged file is preserved. After backing it up, move it out of the directory with PI.N.S. stopped to start a new calibration. The plugin does not rebuild a missing model from JSONL files.

The read-only Touch-N-Stars endpoint `GET /api/predictive-focus/status` returns `Success`, `Installed` and `Response`. The app hides the tab when the plugin is absent. The server resolves `PINS.PredictiveFocus.Status.v1` (`Func<object>`) at request time and signals ETA adjustments through `PINS.PredictiveFocus.TiltChanged.v1` (`Action`). Both delegates live in the shared AppDomain so neither plugin loads an assembly from the other.

## License

[Mozilla Public License 2.0](LICENSE)
