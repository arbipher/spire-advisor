# Offline decision snapshot experiment

On the expanded SpireAdvisor HUD, click **Dump** beside Settings at any stable single-player decision detected by the scanner (combat, rewards, events, map, etc.). For a first restoration test, start with the reward list before opening the card picker. If engine serialization fails, the export still saves the public observation and records the failure. This does not select a reward or save over the live run. The JSON is written to `%LOCALAPPDATA%\SpireAdvisor\offline-snapshots\` (or the configured log directory). It contains a local run-state copy; do not publish it as a log.

The capture contains the engine's in-memory serializable run, the public observation and hash, and the decision kind and action count. It starts with an empty replay prefix. If reloading this checkpoint does not regenerate the expected UI boundary, verification must fail rather than silently accept a different decision.

Use the local verifier with a built SpireHost:

    python3 scripts/verify_offline_snapshot.py /path/to/capture.json dotnet /path/to/SpireHost.dll

The verifier uses `--shadow-serve` in `verify_only` mode. Success requires an exact public-observation hash match; failure may reflect the save boundary, game-version differences, or encoder differences. A v0.114.0 synthetic reward fixture passes and a one-bit hash change fails. A real v0.115.0 capture has not yet been verified. No A/B choices are executed by this first iteration.
