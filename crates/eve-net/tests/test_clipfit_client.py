"""Run with plain Python, without a client or service connection."""
import base64
import builtins
import runpy
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch


class ClipFitTest(unittest.TestCase):
    def run_with(self, text, rows, unread=()):
        events, sent, shown = {}, [], []
        importer = SimpleNamespace(GetTypeIDFromName=lambda name: {'rifter': 587}.get(name),
                                   GetAllItems=lambda t: (['line'], list(unread)), CreateFittingData=lambda lines, ship: rows)
        manager = SimpleNamespace(
            GetService=lambda name: SimpleNamespace(GetImportFittingUtil=lambda: importer),
            RemoteSvc=lambda name: SimpleNamespace(SlashCmd=lambda command: sent.append((name, command)) or 'Created.\nDone.'),
            RegisterForNotifyEvent=lambda handler, event: events.update({event: handler}))
        modules = {
            'uthread': SimpleNamespace(new=lambda f, *a: f(*a)),
            'carbonui.util.various_unsorted': SimpleNamespace(GetClipboardData=lambda: text),
            'shipfitting.importFittingUtil': SimpleNamespace(
                FindShipAndFittingName=lambda t: ('Rifter', u'My \u6226 fit') if t.startswith('[') else (None, None)),
            'player_messaging.client.ui_message': SimpleNamespace(
                prompt_player_fsd_dialog=lambda key, params=None, modal=True: shown.append((key, params))),
        }
        source = Path(__file__).parents[1] / 'src' / 'clipfit_client.py'
        source.read_bytes().decode('ascii')
        with patch.dict(sys.modules, modules):
            runpy.run_path(str(source), init_globals={'sm': manager, '__builtins__': vars(builtins).copy()})
            self.assertEqual((sent, shown), ([], []))
            events['OnClipFit'].OnClipFit()
        return sent, shown

    def test_a_fitting_is_sent_as_numbers(self):
        sent, shown = self.run_with('[Rifter, x]\nsecret', [(484, 27, 1), (1, None, 1), (16274, 5, 500)], ['bad line'])
        name = base64.b64encode(u'My \u6226 fit'.encode('utf-8')).decode('ascii')
        self.assertEqual(sent, [('slash', '/clipfit 587 484:27:1,16274:5:500 ' + name)])
        self.assertEqual(shown, [('CustomInfo', {'info': 'Created.<br>Done.<br>1 line(s) of the fitting could not be read.'})])

    def test_anything_else_stays_in_the_client(self):
        for text, rows in [('my password', []), ('', []), (None, []), ('[Rifter, x]', []), ('[' + 'x' * 70000, [(484, 27, 1)])]:
            self.assertEqual(self.run_with(text, rows), ([], [('ImportingErrorFromClipboard', None)]))


if __name__ == '__main__':
    unittest.main()
