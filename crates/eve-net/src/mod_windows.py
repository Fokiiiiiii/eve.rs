# Fixed Python 2.7 login payload. GPS evaluates with separate globals and locals,
# so event callbacks close over their dependencies instead of using module state.
def _install_mod_windows(manager):
    import json
    import re
    import uthread
    from carbonui import uiconst as ui
    from carbonui.control.window import Window
    from carbonui.control.button import Button
    from carbonui.control.checkbox import Checkbox
    from carbonui.control.combo import Combo
    from carbonui.control.scrollContainer import ScrollContainer
    from carbonui.control.singlelineedits.singleLineEditInteger import SingleLineEditInteger
    from carbonui.control.singlelineedits.singleLineEditText import SingleLineEditText
    from carbonui.primitives.container import Container
    from carbonui.primitives.containerAutoSize import ContainerAutoSize
    from carbonui.primitives.layoutGrid import LayoutGrid
    from carbonui.primitives.fill import Fill
    from eve.client.script.ui.control.eveLabel import EveLabelMedium, EveLabelMediumBold
    import evetypes
    from carbonui.primitives.sprite import Sprite
    from fsdBuiltData.common.iconIDs import GetIconFile
    from eve.client.script.ui.services.evePhotosvc import GetRenderPath

    try:
        strings = (basestring,)
        integers = (int, long)
    except NameError:
        strings = (str,)
        integers = (int,)

    event = 'OnModWindow'
    fields = ('TextInput', 'Number', 'Choice', 'List', 'Checkbox')
    known = fields + ('Row', 'Column', 'Progress', 'Button', 'Text', 'Header', 'Icon')
    identifier = re.compile(r'^[A-Za-z0-9_-]{1,48}\Z')
    revision = re.compile(r'^[0-9a-f]{12}\Z')

    def require(ok):
        if not ok:
            raise ValueError('Invalid mod window')

    def string(value, limit):
        return isinstance(value, strings) and len(value) <= limit

    def integer(value, low, high):
        return type(value) in integers and low <= value <= high

    def escape(text):
        return text.replace('&', '&amp;').replace('<', '&lt;').replace('>', '&gt;')

    def parse(raw):
        require(string(raw, 66560))
        data = json.loads(raw)
        require(type(data) is dict)
        if data['op'] == 'hello':
            return data
        require(data['op'] in ('show', 'close') and revision.match(data['token']))
        if data['op'] == 'close':
            return data
        if data.get('previous') is not None:
            require(revision.match(data['previous']) and identifier.match(data['changed']))
        form = data['window']
        require(identifier.match(form['id']) and string(form['title'], 120))
        require(integer(form['width'], 300, 1600) and integer(form['height'], 200, 1200))
        seen = set()
        buttons = []

        def visit(items, depth, enabled):
            require(type(items) is list and len(items) <= 96 and depth <= 6)
            result = []
            for item in items:
                if type(item) is not dict or item.get('kind') not in known:
                    continue
                key, kind = item['id'], item['kind']
                require(identifier.match(key) and key not in seen and len(seen) < 96)
                seen.add(key)
                require(string(item['text'], 2048) and type(item['enabled']) is bool)
                item['enabled'] = enabled and item['enabled']
                if kind in ('Row', 'Column'):
                    require(type(item['children']) is list)
                    if item['children']:
                        item['children'] = visit(item['children'], depth + 1, item['enabled'])
                elif kind == 'Icon':
                    require(integer(item['typeId'], 1, 2147483647))
                elif kind == 'Button' and item['enabled']:
                    buttons.append(key)
                elif kind in fields or kind == 'Progress':
                    v = item['value']
                    require(string(v, 512))
                    if kind == 'Checkbox':
                        require(v in ('true', 'false'))
                    elif kind == 'TextInput':
                        require(integer(item['maxLength'], 1, 512) and len(v) <= item['maxLength'])
                    else:
                        require(len(v) <= 11 and str(int(v)) == v)
                        if kind == 'Number':
                            require(integer(item['min'], -2147483648, int(v)) and integer(item['max'], int(v), 2147483647))
                        elif kind == 'Progress':
                            require(0 <= int(v) <= 100)
                        else:
                            options = item['options']
                            require(type(options) is list and 1 <= int(v) <= len(options) <= 64)
                            require(all(string(label, 256) for label in options))
                result.append(item)
            return result

        form['elements'] = visit(form['elements'], 1, True)
        data['buttons'] = buttons
        return data

    class ModForm(Window):
        default_windowID = 'eveModWindow'
        default_minSize = (300, 200)
        token = None

        def Close(self, *args, **kwargs):
            token = self.token
            self.token = None
            if token and windows.pop(token, None) is self:
                uthread.new(report_close, token)
            return Window.Close(self, *args, **kwargs)

        def submit(self, token, key, *args):
            if windows.get(token) is self:
                values = dict((name, get()) for name, get in self.inputs.items())
                manager.RemoteSvc('modWindows').Answer(token, key, json.dumps(values, ensure_ascii=True))

        def draw(self, data):
            form = data['window']
            old = getattr(self, 'inputs', {})
            drafts = dict((key, get()) for key, get in old.items())
            self.inputs = {}
            self.token = data['token']
            self.SetCaption(escape(form['title']))
            self.content.Flush()
            scroll = ScrollContainer(parent=self.content, align=ui.TOALL)
            for item in form['elements']:
                self.element(scroll, item, data, drafts, form['width'] - 60)

        def action(self, parent, label, key):
            Button(parent=parent, align=ui.TOTOP, label=label, func=self.submit, args=(self.token, key))

        def element(self, parent, item, data, drafts, width):
            key, kind = item['id'], item['kind']
            if data.get('changed') == key:
                drafts = {}
            box = ContainerAutoSize(parent=parent, align=ui.TOTOP, padBottom=6)
            if not item['enabled']:
                box.state = ui.UI_DISABLED
                box.opacity = 0.5
            label = escape(item['text'])
            if label and kind not in ('Checkbox', 'Button'):
                control = EveLabelMediumBold if kind == 'Header' else EveLabelMedium
                control(parent=box, align=ui.TOTOP, text=label, state=ui.UI_DISABLED)
            if kind in ('Row', 'Column'):
                children = item['children']
                if kind == 'Row' and children:
                    grid = LayoutGrid(parent=box, align=ui.TOTOP, columns=len(children), cellSpacing=(6, 0))
                    size = max(1, (width + 6) // len(children) - 6)
                    for child in children:
                        cell = ContainerAutoSize(parent=grid, align=ui.TOPLEFT, width=size)
                        self.element(cell, child, data, drafts, size)
                else:
                    for child in children:
                        self.element(box, child, data, drafts, width)
            elif kind == 'Button':
                self.action(box, label, key)
            elif kind == 'Icon':
                slot = Container(parent=box, align=ui.TOTOP, height=48)
                type_id = item['typeId']
                path = None
                if evetypes.Exists(type_id):
                    path = GetIconFile(evetypes.GetIconID(type_id))
                    if not path and evetypes.GetGraphicID(type_id):
                        path = GetRenderPath(evetypes.GetGraphicID(type_id), 64, None)
                if not path or not path.lower().startswith('res:/'):
                    path = 'res:/UI/Texture/notavailable.dds'
                Sprite(parent=slot, align=ui.CENTERLEFT, width=48, height=48, state=ui.UI_DISABLED, texturePath=path)
            elif kind == 'Progress':
                bar = Container(parent=box, align=ui.TOTOP, height=12)
                Fill(parent=bar, align=ui.TOALL, color=(1, 1, 1, 0.12))
                Fill(parent=bar, align=ui.TOLEFT_PROP, width=int(item['value']) / 100.0, color=(0.2, 0.7, 0.9, 1))
            elif kind in fields:
                value = drafts.get(key, item['value'])
                if kind == 'Checkbox':
                    widget = Checkbox(parent=box, align=ui.TOTOP, text=label, checked=value == 'true')
                    get = lambda: 'true' if widget.GetValue() else 'false'
                elif kind == 'TextInput':
                    widget = SingleLineEditText(parent=box, align=ui.TOTOP, maxLength=item['maxLength'], setvalue=value)
                    widget.registerHistory = False
                    get = lambda: widget.GetValue(registerHistory=False, raw=1)
                elif kind == 'Number':
                    widget = SingleLineEditInteger(parent=box, align=ui.TOTOP, minValue=item['min'], maxValue=item['max'], setvalue=int(value))
                    widget.registerHistory = False
                    get = lambda: str(widget.GetValue())
                else:
                    options = [(escape(text), str(i + 1)) for i, text in enumerate(item['options'])]
                    if kind == 'Choice':
                        widget = Combo(parent=box, align=ui.TOTOP, options=options, select=value)
                        get = widget.GetValue
                    else:
                        selected = [value]
                        rows = []

                        def choose(number, *args):
                            selected[0] = number
                            for row, text, index in rows:
                                row.label = ('[x] ' if number == index else '[ ] ') + text

                        for text, index in options:
                            row = Button(parent=box, align=ui.TOTOP, label=text, func=choose, args=(index,))
                            rows.append((row, text, index))
                        choose(value)
                        get = lambda: selected[0]
                if item['enabled']:
                    self.inputs[key] = get
                    if not data['buttons']:
                        self.action(box, 'Apply', key)

    windows = {}

    def report_close(token):
        manager.RemoteSvc('modWindows').Closed(token)

    def dismiss(token):
        wnd = windows.pop(token, None)
        if wnd is not None:
            wnd.token = None
            wnd.Close()

    class Receiver(object):
        __guid__ = 'svc.eveModWindows'
        __notifyevents__ = [event]
        active = True

        def stop(self):
            self.active = False
            manager.UnregisterForNotifyEvent(self, event)
            for token in list(windows):
                dismiss(token)

        def OnModWindow(self, raw):
            if not self.active:
                return
            try:
                data = parse(raw)
            except (TypeError, ValueError, KeyError, IndexError, RuntimeError, OverflowError):
                return
            if data['op'] == 'hello':
                for token in list(windows):
                    dismiss(token)
                manager.RemoteSvc('modWindows').Ready(1)
            elif data['op'] == 'close':
                dismiss(data['token'])
            else:
                token = data['token']
                previous = data.get('previous')
                wnd = windows.pop(previous, None)
                if previous and wnd is None:
                    # The player closed the old revision while its update was in flight.
                    report_close(token)
                    return
                try:
                    if wnd is None:
                        wnd = ModForm.Open(windowID='eveModWindow', windowInstanceID=token)
                        wnd.width = data['window']['width']
                        wnd.height = data['window']['height']
                    windows[token] = wnd
                    wnd.draw(data)
                except Exception:
                    dismiss(token)
                    manager.RemoteSvc('modWindows').Failed(token)

    handler = Receiver()
    manager.RegisterForNotifyEvent(handler, event)
    return handler


__builtins__['__eveModWindows'] = _install_mod_windows(sm)
