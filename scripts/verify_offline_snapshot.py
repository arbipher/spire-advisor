"""Verify a local SpireAdvisor snapshot without choosing an action."""

import argparse
import json
from pathlib import Path
import struct
import subprocess


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('snapshot', type=Path)
    parser.add_argument('host', nargs=argparse.REMAINDER,
                        help='host command, e.g. dotnet /path/to/SpireHost.dll')
    args = parser.parse_args()
    if not args.host:
        parser.error('provide the SpireHost command after the snapshot path')

    item = json.loads(args.snapshot.read_text(encoding='utf-8-sig'))
    if item.get('format') != 'spire-advisor-offline-snapshot-v1':
        parser.error('unsupported snapshot format')
    if not item.get('save_json') or item['save_json'] == 'null':
        raise SystemExit('observation only: no restorable checkpoint was captured')
    request = {key: item[key] for key in (
        'save_json', 'replay_actions', 'expected_obs_hash',
        'expected_kind', 'expected_n_actions')}
    request.update(op='shadow_run', snapshot_id=1, mode='verify_only')
    body = json.dumps(request, separators=(',', ':')).encode()
    result = subprocess.run(
        [*args.host, '--shadow-serve'], input=struct.pack('<I', len(body)) + body,
        stdout=subprocess.PIPE, timeout=45, check=True)
    wire = result.stdout
    if len(wire) < 9 or wire[4] != 2:
        raise SystemExit('worker did not return a DONE message')
    length, = struct.unpack_from('<I', wire)
    json_length, = struct.unpack_from('<I', wire, 5)
    if len(wire) != 4 + length or json_length > length - 5:
        raise SystemExit('truncated or malformed worker response')
    report = json.loads(wire[9:9 + json_length])
    print(json.dumps(report, indent=2))
    return 0 if report.get('status') == 'verified' and report.get('hash_match') is True else 1


if __name__ == '__main__':
    raise SystemExit(main())

