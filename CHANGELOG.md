# Changelog

## Unreleased

- Check for a second, slower cooldown before learning steps per degree. Distinguish thermal drift from combined mechanical drift and direct probe response.
- Keep sparse filter results when another filter learns its own slope. Withhold conflicting time estimates and predictions that require an unknown temperature coefficient.
- Preserve observing windows through clock corrections and reconnects. Relearn unverified preview calibrations while retaining recent autofocus results.

- Withhold uncertain predictions and report uncertainty in steps. Reject unstable cooling fits, isolated outliers and slopes that cannot be distinguished from linear drift.
- Combine alternating filters with separate focus offsets. Limit historical contributions per observing window and restart cooldown after rapid temperature changes.
- Separate configurations by focal length, use monotonic elapsed time and keep a backup when saving the calibration.
- Learn the telescope's thermal response across observing sessions and filters. Keep early cooldown measurements out of the steps-per-degree calibration and remove the remaining exponential drift before fitting.
- Keep separate models for named telescopes and expose the learned time constant in minutes. Preserve previous model files and relearn old temperature coefficients.
- Learn focus drift for each filter from focuser temperature reports and successful autofocus runs.
- Compare predictions with subsequent measurements and direct temperature correction.
- Save calibration and recent results per profile and focuser. Expose read-only status to Touch-N-Stars.
