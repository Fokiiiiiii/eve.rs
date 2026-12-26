"""Run with plain Python, without a client or service connection."""
import builtins
import json
import runpy
import sys
import unittest
from pathlib import Path
from types import ModuleType, SimpleNamespace
from unittest.mock import patch


class Widget:
    made = []

    def __init__(self, **kw):
        self.__dict__.update(kw)
        self.value = kw.get('setvalue', kw.get('select', kw.get('checked')))
        self.made.append(self)

    def GetValue(self, **kw):
        return self.value

    def SetCaption(self, caption):
        self.title = caption

    @classmethod
    def Open(cls, **kw):
        return cls(content=SimpleNamespace(Flush=lambda: None), **kw)

    def Close(self):
        self.closed = True


def controls():
    modules = {}
    for path, name in [
        ('carbonui.control.window', 'Window'), ('carbonui.control.button', 'Button'),
        ('carbonui.control.checkbox', 'Checkbox'), ('carbonui.control.combo', 'Combo'),
        ('carbonui.control.scrollContainer', 'ScrollContainer'),
        ('carbonui.control.singlelineedits.singleLineEditInteger', 'SingleLineEditInteger'),
        ('carbonui.control.singlelineedits.singleLineEditText', 'SingleLineEditText'),
        ('carbonui.primitives.container', 'Container'), ('carbonui.primitives.containerAutoSize', 'ContainerAutoSize'),
        ('carbonui.primitives.layoutGrid', 'LayoutGrid'), ('carbonui.primitives.fill', 'Fill'),
        ('eve.client.script.ui.control.eveLabel', 'EveLabelMedium'),
        ('eve.client.script.ui.control.eveLabel', 'EveLabelMediumBold'),
        ('carbonui.primitives.sprite', 'Sprite')
    ]:
        setattr(modules.setdefault(path, ModuleType(path)), name, Widget)
    modules['carbonui'] = SimpleNamespace(uiconst=SimpleNamespace(TOTOP=1, TOALL=2, TOPLEFT=3, UI_DISABLED=4, TOLEFT_PROP=5, CENTERLEFT=6))
    modules['evetypes'] = SimpleNamespace(Exists=lambda i: i == 34, GetIconID=lambda i: 1)
    modules['fsdBuiltData.common.iconIDs'] = SimpleNamespace(GetIconFile=lambda i: 'res:/icon.dds')
    modules['eve.client.script.ui.services.evePhotosvc'] = SimpleNamespace(GetRenderPath=lambda *a: None)
    modules['uthread'] = SimpleNamespace(new=lambda f, *a: f(*a))
    return modules


def element(kind, key, **kwargs):
    return dict(kind=kind, id=key, enabled=True, text='<url=bad>&', **kwargs)


class RendererTest(unittest.TestCase):
    def test_fixed_renderer(self):
        events = {}
        calls = []

        def remote(service):
            self.assertEqual(service, 'modWindows')
            return SimpleNamespace(Ready=lambda v: calls.append(v), Answer=lambda *args: calls.append(args),
                                   Closed=lambda token: calls.append(token), Failed=lambda token: self.fail(token))

        manager = SimpleNamespace(RemoteSvc=remote, RegisterForNotifyEvent=lambda h, e: events.update({e: h}),
                                  UnregisterForNotifyEvent=lambda h, e: events.pop(e))
        source = Path(__file__).parents[1] / 'src' / 'mod_windows.py'
        source.read_bytes().decode('ascii')
        Widget.made.clear()
        with patch.dict(sys.modules, controls()):
            runpy.run_path(str(source), init_globals={'sm': manager, '__builtins__': vars(builtins).copy()})
        handler = events['OnModWindow']
        notify = handler.OnModWindow
        notify('{"op":"hello"}')
        self.assertEqual(calls, [1])
        first, second = 'abcdef123456', 'abcdef123457'
        form = dict(id='form', title='<b>&', width=420, height=320, elements=[])
        message = dict(op='show', token=first, window=form)
        nested = element('Text', 'nested')
        for i in range(6):
            nested = element('Row', 'r' + str(i), children=[nested])
        for invalid in [nested, element('Number', 'x', value='8', min=1, max=3),
                        element('Choice', 'x', options=['one'], value='0'),
                        element('Icon', 'x', typeId='https://invalid'), element('Progress', 'x', value='101'),
                        element('TextInput', 'x', value='long', maxLength=2),
                        element('Column', 'x', children=[element('Text', 'x')])]:
            form['elements'] = [invalid]
            notify(json.dumps(message))
        for raw in ['[1]', '{', '{}', 'x' * 70000, '{"op":"close","token":12}']:
            notify(raw)
        self.assertFalse(Widget.made)
        form['elements'] = [
            element('Unknown', 'ignored'), element('Header', 'head'), element('Icon', 'icon', typeId=34),
            element('Progress', 'bar', value='50'), element('TextInput', 'name', value='a', maxLength=8),
            element('Number', 'n', min=1, max=5, value='2'), element('Checkbox', 'check', value='true'),
            element('Choice', 'choice', value='1', options=['<b>']), element('List', 'list', value='1', options=['A', 'B']),
            element('Row', 'buttons', children=[element('Button', 'send')])]
        notify(json.dumps(message))
        self.assertTrue(any(getattr(w, 'texturePath', None) == 'res:/icon.dds' for w in Widget.made))
        window = Widget.made[0]
        self.assertEqual(window.title, '&lt;b&gt;&amp;')
        self.assertTrue(any(getattr(w, 'text', None) == '&lt;url=bad&gt;&amp;' for w in Widget.made))
        next(w for w in Widget.made if w.value == 'a').value = 'draft'
        row = next(w for w in Widget.made if getattr(w, 'label', '') == '[ ] B')
        row.func(*row.args)
        message.update(previous=first, token=second, changed='head')
        notify(json.dumps(message))
        submit = Widget.made[-1]
        submit.func(*submit.args)
        token, key, values = calls[-1]
        self.assertEqual((token, key), (second, 'send'))
        self.assertEqual(json.loads(values), dict(name='draft', n='2', check='true', choice='1', list='2'))
        notify(json.dumps(dict(op='close', token=second)))
        self.assertTrue(window.closed)
        submit.func(*submit.args)
        self.assertEqual(len(calls), 2)
        message.pop('previous')
        message.pop('changed')
        message['token'] = first
        notify(json.dumps(message))
        reopened = next(w for w in reversed(Widget.made) if hasattr(w, 'windowID'))
        reopened.Close()
        self.assertEqual(calls[-1], first)
        message.update(previous=first, token=second, changed='head')
        notify(json.dumps(message))
        self.assertEqual(calls[-1], second)
        handler.stop()
        notify('{"op":"hello"}')
        self.assertEqual(len(calls), 4)
        self.assertFalse(events)
        with patch.dict(sys.modules, controls()):
            runpy.run_path(str(source), init_globals={'sm': manager, '__builtins__': vars(builtins).copy()})
        self.assertIsNot(events['OnModWindow'], handler)
        events['OnModWindow'].OnModWindow('{"op":"hello"}')
        self.assertEqual(calls, [1, calls[1], first, second, 1])


if __name__ == '__main__':
    unittest.main()
