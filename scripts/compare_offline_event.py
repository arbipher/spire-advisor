"""Compare offline event choices, one explicit action per fresh restore."""

import argparse
import base64
import json
from pathlib import Path
import struct
import subprocess


SNAPSHOT_KEYS = ('save_json', 'replay_actions', 'expected_obs_hash',
                 'expected_kind', 'expected_n_actions')
# OBS v1: common header, then GLOBAL; word 27 is GLOBAL.TotalFloor.
VOLATILE_WORDS = {5, 6, 13, 14}
DIAGNOSTIC_ONLY_WORDS = VOLATILE_WORDS | {7, 8, 27}


def request(host, snapshot, *, timeout=45, **overrides):
    payload = {key: snapshot[key] for key in SNAPSHOT_KEYS}
    payload.update(op='shadow_run', snapshot_id=1)
    payload.update(overrides)
    body = json.dumps(payload, separators=(',', ':')).encode()
    result = subprocess.run(
        [*host, '--shadow-serve'], input=struct.pack('<I', len(body)) + body,
        stdout=subprocess.PIPE, timeout=timeout, check=True)
    wire = result.stdout
    if len(wire) < 9:
        raise ValueError('missing DONE response')
    length, tag, json_len = struct.unpack_from('<IBI', wire)
    if tag != 2 or len(wire) != 4 + length or json_len > length - 5:
        raise ValueError('malformed DONE response')
    return json.loads(wire[9:9 + json_len]), wire[9 + json_len:]


def comparable_prefix(live, restored):
    # Accept only the observed OBS v1 shape: extra live directory entries
    # already present in the common prefix and their payload after that prefix.
    if len(restored) < 640 or len(live) < len(restored):
        return False
    a, b = (struct.unpack_from('<16I', f) for f in (live, restored))
    if (a[1] != 1 or b[1] != 1 or a[7] != len(live) or b[7] != len(restored)
            or a[8] < b[8] or a[9] != 64 or b[9] != 64):
        return False
    return all(x == y or i // 4 in DIAGNOSTIC_ONLY_WORDS
               for i, (x, y) in enumerate(zip(live, restored)))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--actions', type=int, nargs=2, required=True,
                        metavar=('A', 'B'), help='two zero-based event options')
    parser.add_argument('--diagnostic-floor-and-tail', action='store_true',
                        help='allow only the known live floor counter and frame-tail differences')
    parser.add_argument('snapshot', type=Path)
    parser.add_argument('host', nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if not args.host:
        parser.error('provide the host command after the snapshot path')
    d = json.loads(args.snapshot.read_text(encoding='utf-8-sig'))
    if (d.get('format') != 'spire-advisor-offline-snapshot-v1'
            or not d.get('save_json') or d['save_json'] == 'null'
            or d.get('expected_kind') != 6):
        parser.error('expected a restorable event snapshot')
    if len(set(args.actions)) != 2 or not all(
            0 <= a < d['expected_n_actions'] for a in args.actions):
        parser.error('choose two distinct legal action indices')
    result, frame = request(args.host, d, mode='verify_only',
                            allow_hash_mismatch=args.diagnostic_floor_and_tail)
    if result.get('status') != 'verified':
        print(json.dumps(result, indent=2))
        return 1
    live = base64.b64decode(d['obs_b64'], validate=True)
    exact = result.get('hash_match') is True
    if not exact and not (args.diagnostic_floor_and_tail and comparable_prefix(live, frame)):
        print(json.dumps({'status': 'live_observation_not_aligned', 'preflight': result},
                         indent=2))
        return 1
    branches = []
    for action in args.actions:
        # The diagnostic can relax live alignment, but the actual action must
        # still begin on exactly the same restored state as the offline preflight.
        report, _ = request(args.host, d, mode='event_step', forced_action=action,
                            expected_obs_hash=result['shadow_hash'])
        branches.append(report)
    print(json.dumps({
        'live_hash_match': exact,
        'diagnostic_only': not exact,
        'live_frame_bytes': len(live),
        'restored_frame_bytes': len(frame),
        'live_total_floor': struct.unpack_from('<i', live, 27 * 4)[0],
        'restored_total_floor': struct.unpack_from('<i', frame, 27 * 4)[0],
        'branches': branches,
    }, indent=2))
    return 0 if all(b.get('status') == 'event_step_done' and b.get('steps') == 1
                    for b in branches) else 1


if __name__ == '__main__':
    raise SystemExit(main())
