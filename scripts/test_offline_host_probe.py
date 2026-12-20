"""Contract checks for the optional Host readiness probe."""

from contextlib import redirect_stdout
from io import StringIO
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
from rollout_offline_event import probe_host


class HostProbeTest(unittest.TestCase):
    @patch('rollout_offline_event.request')
    def test_both_modes_must_reject_the_zero_hash(self, request):
        request.return_value = ({
            'status': 'fork_refused',
            'detail': 'event branching requires an exact, nonzero restore hash',
        }, b'')
        out = StringIO()
        with redirect_stdout(out):
            probe_host(['host'])
        self.assertEqual(out.getvalue().strip(), 'offline-host-ready')
        self.assertEqual([c.kwargs['mode'] for c in request.call_args_list],
                         ['event_step', 'event_run'])
        for call in request.call_args_list:
            self.assertEqual(call.args[1]['save_json'], '{}')
            self.assertEqual(call.args[1]['expected_obs_hash'], 0)

    @patch('rollout_offline_event.request')
    def test_stock_host_is_not_ready(self, request):
        request.return_value = ({
            'status': 'fork_refused', 'detail': 'unsupported shadow-serve mode',
        }, b'')
        with self.assertRaisesRegex(RuntimeError, 'event_step contract'):
            probe_host(['stock-host'])

    @patch('rollout_offline_event.request', side_effect=FileNotFoundError)
    def test_missing_host_does_not_report_ready(self, request):
        out = StringIO()
        with redirect_stdout(out), self.assertRaises(FileNotFoundError):
            probe_host(['missing-host'])
        self.assertEqual(out.getvalue(), '')


if __name__ == '__main__':
    unittest.main()
