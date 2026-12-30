# Fixed Python 2.7 login payload, as mod_windows.py. The client draws player corporation logos from three shapes only;
# this shows the picture the image server has for the corporation instead, and leaves the shapes when it has none.
def _install_corp_pictures(manager):
    import trinity
    import uthread
    from eve.client.script.ui.control.eveIcon import CorpIcon

    if hasattr(CorpIcon, '_evePictures'):
        return
    original = CorpIcon.__dict__['DoLayout']

    def show(icon, corp_id):
        photo = manager.GetService('photo')
        if photo.corpLogos is None:
            photo.GetCorporationLogo(corp_id, 128, orderIfMissing=False)
        path = photo.corpLogos.GetImage(corp_id, 128)
        # The download takes time: the icon can be closed or show another corporation by now.
        if not path or icon.destroyed or icon.corpID != corp_id or icon._evePictureFor != corp_id:
            return
        layers = icon.children[:3]
        for layer in layers[1:]:
            layer.display = False
        layers[0].SetTexturePath(path)
        layers[0].SetSecondaryTexturePath(None)
        layers[0].spriteEffect = trinity.TR2_SFX_COPY
        layers[0].SetRGBA(1.0, 1.0, 1.0, 1.0)

    def layout(self, corpID, attributes):
        if getattr(self, '_evePictureFor', None) and not self.destroyed:
            for layer in self.children[:3]:
                layer.display = True
                layer.SetRGBA(1.0, 1.0, 1.0, 0.0)
        # logoData is the logo editor's preview: it stays as drawn. Player corporations start at 98000000.
        wanted = (corpID or 0) >= 98000000 and attributes.get('logoData', None) is None
        self._evePictureFor = corpID if wanted else None
        result = original(self, corpID, attributes)
        if wanted:
            uthread.new(show, self, corpID)
        return result

    CorpIcon.DoLayout = layout
    CorpIcon._evePictures = True


_install_corp_pictures(sm)
