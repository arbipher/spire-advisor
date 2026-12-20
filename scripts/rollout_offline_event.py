"""Run two event branches to win or death under the same offline policy."""

import argparse
import base64
import json
from pathlib import Path
import struct
import subprocess
import sys
from threading import Timer
from time import perf_counter

sys.path.insert(0, str(Path(__file__).resolve().parent))
from compare_offline_event import SNAPSHOT_KEYS, comparable_prefix, request


def rollout(host, snapshot, start_frame, start_hash, first, predict, tracker, max_steps):
    fields = {key: snapshot[key] for key in SNAPSHOT_KEYS}
    fields.update(op='shadow_run', snapshot_id=1, mode='event_run', max_steps=max_steps,
                  expected_obs_hash=start_hash, forced_action=first,
                  locate_card_reward=snapshot['expected_kind'] == 5)
    body = json.dumps(fields, separators=(',', ':')).encode()
    # The forced event action belongs in the same public history as later actions.
    predict(start_frame, tracker, first)
    from spire.schema import G, GLOBAL_OFFSET, WORD

    started = perf_counter()
    last_update = started - 1
    count = 0
    first_pwin = None
    with subprocess.Popen([*host, '--shadow-serve'], stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE) as proc:
        timer = Timer(300, proc.kill)
        timer.daemon = True
        timer.start()
        try:
            proc.stdin.write(struct.pack('<I', len(body)) + body)
            proc.stdin.flush()
            while True:
                head = proc.stdout.read(4)
                if len(head) != 4:
                    raise RuntimeError('host ended without a terminal report')
                size, = struct.unpack('<I', head)
                if not 1 <= size <= 16 * 1024 * 1024:
                    raise RuntimeError(f'invalid frame size: {size}')
                packet = proc.stdout.read(size)
                if len(packet) != size:
                    raise RuntimeError('truncated host message')
                if packet[0] == 2:
                    n, = struct.unpack_from('<I', packet, 1)
                    report = json.loads(packet[5:5+n])
                    break
                if packet[0] != 1:
                    raise RuntimeError(f'unexpected host tag {packet[0]}')
                blob = packet[1:]
                act, floor = (struct.unpack_from('<i', blob, GLOBAL_OFFSET + WORD * field)[0]
                              for field in (G.ACT_INDEX, G.TOTAL_FLOOR))
                now = perf_counter()
                if now - last_update >= 0.75:
                    print('SPIRE_PROGRESS ' + json.dumps({
                        'act': act + 1, 'floor': floor, 'decisions': count,
                    }), file=sys.stderr, flush=True)
                    last_update = now
                action, pwin = predict(blob, tracker)
                if count == 0:
                    first_pwin = pwin
                proc.stdin.write(struct.pack('<i', action))
                proc.stdin.flush()
                count += 1
                if count % 150 == 0:
                    print(f'option {first+1}: {count} AI decisions', file=sys.stderr, flush=True)
        finally:
            timer.cancel()
            proc.stdin.close()
            try:
                proc.wait(4)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait()
    report['wall_seconds'] = round(perf_counter() - started, 2)
    report['ai_decisions'] = count
    report['first_next_decision_pwin'] = first_pwin
    return report


def probe_host(host):
    """Require both experimental commands to reject the zero hash before restore."""
    if not host:
        raise ValueError('provide the SpireHost command')
    dummy = {'save_json': '{}', 'replay_actions': [], 'expected_obs_hash': 0,
             'expected_kind': -1, 'expected_n_actions': -1}
    for mode in ('event_step', 'event_run'):
        report, _ = request(host, dummy, mode=mode, timeout=12)
        detail = report.get('detail', '')
        if report.get('status') != 'fork_refused' or 'exact, nonzero restore hash' not in detail:
            raise RuntimeError(f'SpireHost does not support the required {mode} contract: {detail}')
    print('offline-host-ready')


def main():
    if sys.argv[1:2] == ['--probe-host']:
        try:
            probe_host(sys.argv[2:])
        except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
            print(f'SpireHost probe failed: {error}', file=sys.stderr)
            return 1
        return 0
    p = argparse.ArgumentParser(description=__doc__)
    modes = p.add_mutually_exclusive_group(required=True)
    modes.add_argument('--actions', type=int, nargs=2)
    modes.add_argument('--action', type=int)
    modes.add_argument('--preview', action='store_true')
    p.add_argument('--model', type=Path, required=True)
    p.add_argument('--vocab', type=Path, required=True)
    p.add_argument('--device', default='cpu')
    p.add_argument('--diagnostic-floor-and-tail', action='store_true')
    p.add_argument('--max-steps', type=int, default=3500)
    p.add_argument('snapshot', type=Path)
    p.add_argument('host', nargs=argparse.REMAINDER)
    args = p.parse_args()
    if not args.host or not 2 <= args.max_steps <= 20000:
        p.error('supply host command and a max-steps value between 2 and 20000')
    d = json.loads(args.snapshot.read_text(encoding='utf-8-sig'))
    if args.preview:
        actions = d.get('preview_actions', list(range(min(12, d['expected_n_actions']))))
        if not isinstance(actions, list) or not 1 <= len(actions) <= 12:
            p.error('preview requires one to twelve distinct action indices')
    else:
        actions = args.actions if args.actions is not None else [args.action]
    if (d.get('format') != 'spire-advisor-offline-snapshot-v1'
            or d.get('expected_kind') not in (5, 6) or d.get('save_json') in (None, '', 'null')
            or len(set(actions)) != len(actions) or any(
                not 0 <= a < d['expected_n_actions'] for a in actions)):
        p.error('provide a restorable opening event or post-combat card reward snapshot and legal options')
    check, restored = request(args.host, d, mode='verify_only',
                              allow_hash_mismatch=args.diagnostic_floor_and_tail,
                              locate_card_reward=d['expected_kind'] == 5)
    exact = check.get('hash_match') is True
    if check.get('status') != 'verified' or not (
        exact or (args.diagnostic_floor_and_tail and
                  comparable_prefix(base64.b64decode(d['obs_b64'], validate=True), restored))
    ):
        raise SystemExit(f'restore alignment refused: {check}')
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'server'))
    import numpy as np
    import torch
    from infer import load_model, parse_frame

    torch.set_num_threads(4)
    start = perf_counter()
    m = load_model(args.model, device=torch.device(args.device), weights='ema', vocab_dir=args.vocab)
    print(f'model loaded in {perf_counter()-start:.2f}s; device={args.device}', file=sys.stderr, flush=True)

    def predict(blob, tracker, forced=None):
        frame = parse_frame(blob)
        acts, logits, pwin, _, samples = m.forward_batch_with_trunk(
            [frame], states=[tracker], want_g=False, mutate_states=True, return_samples=True)
        if forced is None and not np.isfinite(logits[0]).any():
            raise ValueError('model returned no finite legal-action score')
        action = acts[0] if forced is None else forced
        if tracker.history is not None:
            tracker.history.record(frame, samples[0], action)
        if tracker.cycle is not None:
            tracker.cycle.record(frame, action)
        return action, float(pwin[0])

    if args.preview:
        from concurrent.futures import ThreadPoolExecutor
        def step(action):
            return request(args.host, d, mode='event_step', forced_action=action,
                           locate_card_reward=d['expected_kind'] == 5,
                           expected_obs_hash=check['shadow_hash'])
        preview = {}
        before = None
        # Restores are independent; the model is used sequentially with fresh history per option.
        with ThreadPoolExecutor(max_workers=min(3, len(actions))) as pool:
            for action, (result, after_frame) in zip(actions, pool.map(step, actions)):
                if result.get('status') != 'event_step_done' or not after_frame:
                    continue
                tracker = m.make_trackers()
                _, p_before = predict(restored, tracker, action)
                _, p_after = predict(after_frame, tracker)
                before = p_before
                preview[str(action)] = {'after': p_after, 'delta_pp': (p_after - p_before) * 100}
        print(json.dumps({'preview': preview, 'before': before, 'live_hash_match': exact,
                          'model': args.model.name}, allow_nan=False))
        return 0 if preview else 1

    results = []
    for action in actions:
        result = rollout(args.host, d, restored, check['shadow_hash'], action,
                         predict, m.make_trackers(), args.max_steps)
        results.append(result)
        print(f'option {action+1}: {result["status"]} floor {result["floor_after"]} '
              f'({result["wall_seconds"]}s)', file=sys.stderr, flush=True)
    print(json.dumps({'model': args.model.name, 'policy': 'greedy_ema',
                      'live_hash_match': exact, 'branches': results}, indent=2))
    return 0 if all(x['status'] in ('run_won', 'wiped') and x['steps'] > 1
                    for x in results) else 1


if __name__ == '__main__':
    raise SystemExit(main())
