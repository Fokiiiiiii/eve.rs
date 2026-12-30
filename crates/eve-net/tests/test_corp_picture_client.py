"""Run with plain Python, without a client or service connection."""
import runpy
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch


class Layer:
    display, path, alpha = True, None, 0.0

    def SetTexturePath(self, path):
        self.path = path

    def SetSecondaryTexturePath(self, path):
        pass

    def SetRGBA(self, r, g, b, a):
        self.alpha = a


class CorpPictureTest(unittest.TestCase):
    def test_a_picture_replaces_the_shapes_only_for_corporations_that_have_one(self):
        class CorpIcon:
            destroyed = False

            def __init__(self):
                self.children = [Layer(), Layer(), Layer()]

            def Load(self, corp, **attributes):
                self.corpID = corp
                self.DoLayout(corp, attributes)

            def DoLayout(self, corp, attributes):
                for layer in self.children:
                    layer.SetTexturePath('shape')
                    layer.SetRGBA(1, 1, 1, 1)

        asked, tasks = [], []
        pictures = {98000003: 'cache:/98000003_128.png'}
        photo = SimpleNamespace(corpLogos=None)

        def prepare(corp, size, orderIfMissing):
            photo.corpLogos = SimpleNamespace(GetImage=lambda corp, size: asked.append((corp, size)) or pictures.get(corp))
        photo.GetCorporationLogo = prepare
        modules = {'trinity': SimpleNamespace(TR2_SFX_COPY=1), 'uthread': SimpleNamespace(new=lambda f, *a: tasks.append((f, a))),
                   'eve.client.script.ui.control.eveIcon': SimpleNamespace(CorpIcon=CorpIcon)}
        source = Path(__file__).parents[1] / 'src' / 'corp_picture_client.py'
        source.read_bytes().decode('ascii')
        with patch.dict(sys.modules, modules):
            for _ in range(2):  # a second login in the same process does not wrap it again
                runpy.run_path(str(source), init_globals={'sm': SimpleNamespace(GetService=lambda name: photo)})

        def drawn(icon):
            while tasks:
                f, a = tasks.pop(0)
                f(*a)
            return [layer.path for layer in icon.children if layer.display and layer.alpha]

        icon, shapes = CorpIcon(), ['shape'] * 3
        icon.Load(98000003)
        self.assertEqual(drawn(icon), ['cache:/98000003_128.png'])
        self.assertEqual(asked, [(98000003, 128)])
        icon.Load(99000001)
        self.assertEqual(drawn(icon), shapes)
        icon.Load(98000003, logoData='preview')
        self.assertEqual(drawn(icon), shapes)
        icon.Load(1000125)
        icon.Load(None)
        self.assertEqual(drawn(icon), shapes)
        self.assertEqual(len(asked), 2)
        icon.Load(98000003)  # shows another corporation before the picture arrives
        icon.Load(1000125)
        self.assertEqual(drawn(icon), shapes)


if __name__ == '__main__':
    unittest.main()
