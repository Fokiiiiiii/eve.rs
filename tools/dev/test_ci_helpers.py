import contextlib
import importlib.util
import io
from pathlib import Path
import subprocess
import sys
import unittest
from unittest.mock import patch
from test_shard_dotnet_tests import shard_filters

spec = importlib.util.spec_from_file_location('rust_ci', Path(__file__).with_name('run-rust-tests.py'))
r = importlib.util.module_from_spec(spec)
spec.loader.exec_module(r)

class Buffer(io.StringIO):
    def reconfigure(self, **kwargs):
        pass

class CandidateTests(unittest.TestCase):
    def test_class_and_method_filters(self):
        names = ['A.Tests.Check.One', 'Extra.A.Tests.Check.Two']
        for split in (False, True):
            with self.subTest(split=split):
                bins = shard_filters(names, 2, split)
                matches = [n for bucket in bins for n in names if any(n == f.removeprefix('FullyQualifiedName=') if '=' in f else f.removeprefix('FullyQualifiedName~').casefold() in n.casefold() for f in bucket)]
                self.assertCountEqual(matches, names)

    def test_result_parser(self):
        for code, log, expected in [(0, 'test result: ok. 2 passed; 0 failed; 0 ignored', (True, 2)), (1, 'test result: FAILED. 1 passed; 1 failed', (False, 1)), (0, 'no result', (False, 0)), (0, 'test result: ok. ', (False, 0)), (1, 'test result: FAILED. ', (False, 0)), (0, 'test result: OK', (False, 0))]:
            with self.subTest(code=code, log=log), patch.object(r.subprocess, 'run', return_value=subprocess.CompletedProcess(['synthetic'], code, log)), contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(r.run(('synthetic', Path('/tmp'), 'synthetic')), expected)

    def test_summary_modes(self):
        for mode in ('with', 'only', 'without'):
            for test_fail, doc_fail in [(False, False), (True, False), (False, True)]:
                with self.subTest(mode=mode, test_fail=test_fail, doc_fail=doc_fail):
                    calls = []
                    def fake(*args, **kwargs):
                        calls.append(args[0]); return subprocess.CompletedProcess(args[0], int(doc_fail), 'synthetic cargo response')
                    stream = Buffer()
                    with patch.object(r, 'programs', return_value=[('ordinary', Path('/tmp'), 'fixture'), ('synthetic_matches_reference', Path('/tmp'), 'fixture')]), patch.object(r, 'run', return_value=(not test_fail, 2)), patch.object(r.subprocess, 'run', side_effect=fake), patch.object(sys, 'argv', ['run-rust-tests.py', '--reference-comparisons', mode]), contextlib.redirect_stdout(stream):
                        status = r.main()
                    self.assertEqual(status, int(test_fail or (doc_fail and mode != 'only')))
                    self.assertEqual(calls, [] if mode == 'only' else [['cargo', 'test', '--workspace', '--doc']])
                    self.assertEqual(stream.getvalue().splitlines()[-1].endswith('skipped'), mode == 'only')

if __name__ == '__main__':
    unittest.main()
