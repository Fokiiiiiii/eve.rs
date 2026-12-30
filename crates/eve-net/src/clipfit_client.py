# Fixed Python 2.7 login payload, as mod_windows.py: it reads the clipboard only when a game master runs /clipfit.
def _install_clipfit(manager):
    import base64
    import uthread

    # The steps of the client's own fittingSvc.ImportFittingFromClipboard. The text itself never leaves the client.
    def read():
        from carbonui.util.various_unsorted import GetClipboardData
        from shipfitting.importFittingUtil import FindShipAndFittingName
        text = GetClipboardData()
        if not text or len(text) > 65536:
            return None, []
        ship, name = FindShipAndFittingName(text)
        importer = manager.GetService('fittingSvc').GetImportFittingUtil()
        ship_type = ship and importer.GetTypeIDFromName(ship.lower())
        if not ship_type:
            return None, []
        lines, unread = importer.GetAllItems(text)
        items = ['%d:%d:%d' % row for row in importer.CreateFittingData(lines, ship_type) if row[1] is not None]
        if not items:
            return None, []
        encoded = base64.b64encode(name[:100].encode('utf-8')).decode('ascii')
        return '/clipfit %d %s %s' % (ship_type, ','.join(items), encoded), unread

    def run():
        from player_messaging.client.ui_message import prompt_player_fsd_dialog
        try:
            command, unread = read()
        except Exception:
            command = None
        if command is None:
            prompt_player_fsd_dialog('ImportingErrorFromClipboard', modal=False)
            return
        reply = manager.RemoteSvc('slash').SlashCmd(command)
        if unread:
            reply += '\n%d line(s) of the fitting could not be read.' % len(unread)
        prompt_player_fsd_dialog('CustomInfo', {'info': reply.replace('\n', '<br>')}, modal=False)

    class ClipFit(object):
        __guid__ = 'svc.eveClipFit'
        __notifyevents__ = ['OnClipFit']

        def OnClipFit(self):
            uthread.new(run)

    old = __builtins__.pop('__eveClipFit', None)
    if old is not None:
        manager.UnregisterForNotifyEvent(old, 'OnClipFit')
    handler = ClipFit()
    manager.RegisterForNotifyEvent(handler, 'OnClipFit')
    return handler


__builtins__['__eveClipFit'] = _install_clipfit(sm)
