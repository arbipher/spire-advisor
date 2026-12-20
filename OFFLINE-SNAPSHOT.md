# Offline decision snapshot experiment

When the optional Host probe passes, on the expanded SpireAdvisor HUD click **Dump** beside Settings at any stable single-player decision detected by the scanner (combat, rewards, events, map, etc.). For a first restoration test, start with the reward list before opening the card picker. If engine serialization fails, the export still saves the public observation and records the failure. This does not select a reward or save over the live run. The JSON is written to `%LOCALAPPDATA%\SpireAdvisor\offline-snapshots\` (or the configured log directory). It contains a local run-state copy; do not publish it as a log.

The capture contains the engine's in-memory serializable run, the public observation and hash, and the decision kind and action count. It starts with an empty replay prefix. If reloading this checkpoint does not regenerate the expected UI boundary, verification must fail rather than silently accept a different decision.

Use the local verifier with a built SpireHost:

    python3 scripts/verify_offline_snapshot.py /path/to/capture.json dotnet /path/to/SpireHost.dll

The verifier uses `--shadow-serve` in `verify_only` mode. Success requires an exact public-observation hash match; failure may reflect the save boundary, game-version differences, or encoder differences. A v0.114.0 synthetic reward fixture passes and a one-bit hash change fails. A real v0.115.0 capture has not yet been verified. No A/B choices are executed by this first iteration.

## Offline event A/B (one action only)

`scripts/compare_offline_event.py` restores the same single-player event twice and executes one zero-based option per process. Use the locally built SpireHost with `event_step` support. It reports before/after HP, gold, deck, relics, and the next decision. It does not run a policy past that next decision.

```sh
python3 scripts/compare_offline_event.py --actions 0 1 SNAPSHOT.json dotnet /path/to/SpireHost.dll
```

The default requires an exact live observation match. For the observed v0.115 client / v0.114 host mismatch only, add `--diagnostic-floor-and-tail` before the snapshot path. It still compares the shared frame byte-for-byte, excluding the known counters and length fields. Each branch must also match the exact offline preflight hash before applying its action. The result remains labeled diagnostic-only, not live equivalence, and no game save is written. The in-game Dump shows success, observation-only, or failure below the HUD header for three seconds.

## Full-run smoke test

`scripts/rollout_offline_event.py` uses the bundled SpireAdvisor inference code and one EMA checkpoint for both choices. It uses greedy legal-action scoring on the v0.114 host observation stream, not the complete in-game Advisor recommendation stack. Each branch gets fresh tracking state, forces the selected event choice, and continues to win or death (or reports a cutoff/error separately). The headless state is never written back to the live game. Use `--actions 0 1 --model PATH --vocab PATH [--diagnostic-floor-and-tail] SNAPSHOT HOST_COMMAND ...`. One paired run is a smoke test; identical greedy reruns from the same serialized RNG state are not additional samples.

## In-game virtual choices (local Windows + WSL setup)

Each opening-event option and post-combat card choice can show a separate Simulate button beside its game control. It records an independent snapshot and starts a worker without making the live choice. Other options can start concurrently. The upper-right panel reports each branch's live act/floor, then its terminal outcome or error. Hover for details. Leaving or switching runs clears the on-screen list immediately. Jobs already started can still finish independently; completed reports are saved under offline-results. Restore mismatches are rejected and logged in %LOCALAPPDATA%/SpireAdvisor/advisor.log.

The worker reads offline-simulation.json from the Advisor log directory (normally %LOCALAPPDATA%\SpireAdvisor). Use local Windows absolute paths for python, script and vocab, and Ubuntu absolute paths for dotnet and host. The Python environment must have server/requirements.txt installed. Vocab is the directory, and each model_<CHARACTER> setting is a checkpoint filename under the Advisor log directory's models/ directory (for example model_IRONCLAD). No configuration is needed for standard Advisor mode.

~~~json
{
  "python": "C:/path/to/venv/Scripts/python.exe",
  "script": "C:/path/to/spire-advisor/scripts/rollout_offline_event.py",
  "vocab": "C:/path/to/spire-advisor/vocab",
  "dotnet": "/path/to/dotnet",
  "host": "/path/to/SpireHost.dll",
  "model_IRONCLAD": "your-compatible-ironclad-checkpoint.pt",
  "diagnostic_floor_and_tail": false
}
~~~

Check the Host handshake without sending it a game snapshot (PowerShell):

~~~powershell
& 'C:/path/to/venv/Scripts/python.exe' scripts/rollout_offline_event.py --probe-host wsl.exe -d Ubuntu --exec /path/to/dotnet /path/to/SpireHost.dll
~~~

Expect offline-host-ready. This probe checks startup and the event protocol, not that a particular capture can be restored. The current Host patch is not bundled; its installation and game dependencies follow the SpireNet Host documentation. The mod probes asynchronously and fails closed; after correcting setup, restart the game to retry. Missing per-character weights also disable the experiment for that character. The default requires exact observation alignment; use diagnostic_floor_and_tail: true only for the documented controlled mismatch, which marks preview percentages with ~ and labels the simulation report diagnostic.

The worker starts a hidden process. For a card reward, the mod copies a matching read-only pre-finished combat checkpoint (same run, act, and path), because making a new save from an already-open picker can re-roll the offers. The Host reopens a unique card picker and refuses the job if the actual choice or common state does not align. If you already took another reward before opening the picker, the checkpoint may not reconstruct that exact state; this version rejects it rather than silently evaluating a different state.

### Automatic choice preview

On a supported opening event or post-combat card picker, the mod sends a temporary snapshot to the local worker once per stable decision. Each legal candidate is restored independently and run to the next exposed decision. Both the game-control overlays and the mod rows keep the original policy probability, followed by the same after-choice win estimate when available. The original row filtering, highlights and current-state P(Win) are unchanged. This change does not alter policy rankings or replace predictions with rollout results. Late results are discarded after the decision changes, and mismatching snapshots leave the estimate blank. The preview does not run a full episode or change the current game choice.

## macOS 移植验证

macOS 可安装 .NET 9，但 [上游 SpireHost 的构建说明](https://github.com/YuuLuo/spirenet/blob/192d5c6/host/README.md#build) 只记录了 Windows 和 Linux，要求 v0.114.0 的游戏程序集和资源。本 fork 的游戏端面向 v0.115.0，且离线 worker 目前固定通过 wsl.exe -d Ubuntu 启动；更换命令本身不等于支持 Mac。

以后验证 Mac 原生支持时：

1. 先在目标架构（Apple Silicon 或 Intel）上原生启动兼容的 SpireHost，核对其游戏程序集、资源和版本，并验证 event_step、event_run 及所需的战后选牌恢复协议。
2. 把固定的 WSL 启动命令拆成按平台选择的命令：Windows 保持现状，macOS 用本机 .NET、Host 和 Python worker。未配置或启动失败时只回退到基础顾问。
3. 用真实的开局事件和战后选牌各验证一次：恢复观测严格对齐、能显示选后胜率和 Simulate、不会写入原局。另测移除 Host 后基础 HUD、推荐与高亮仍正常。进程启动检查通过不算完成。
