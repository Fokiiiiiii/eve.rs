"""The academy export must preserve the client's fitting IDs, stacks and online state."""

import json
import runpy
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import mock_open, patch


class AcademyShipExportTests(unittest.TestCase):
    def test_export_uses_only_listed_fittings_and_preserves_stacks(self):
        export = runpy.run_path(str(Path(__file__).with_name("extract-client-sde.py")))
        fittings = {
            41: SimpleNamespace(ship_type_id=10, should_online_modules=True,
                                modules=[SimpleNamespace(type_id=13, amount=2), SimpleNamespace(type_id=12, amount=3)],
                                cargo=[SimpleNamespace(type_id=15, amount=120)]),
            42: SimpleNamespace(ship_type_id=11, should_online_modules=False,
                                modules=[SimpleNamespace(type_id=14, amount=1)], cargo=[]),
        }
        loaders = {
            "academyships.common.data": SimpleNamespace(get_academy_ships=lambda: [42, 41]),
            "evefitting.storage": SimpleNamespace(get_fitting_by_id=fittings.__getitem__),
        }
        output = mock_open()
        with patch.dict(sys.modules, loaders), patch("os.open", return_value=1) as create, patch("os.fdopen", output):
            export["export_academy_ships"]("export")
            self.assertEqual(Path(create.call_args.args[0]), Path("export/academyShipAuthority.json"))
            data = json.loads(output().write.call_args.args[0])
            self.assertEqual(data["offers"], [
                {"fittingID": 41, "shipTypeID": 10, "shouldOnlineModules": True,
                 "modules": [{"typeID": 13, "amount": 2}, {"typeID": 12, "amount": 3}],
                 "cargo": [{"typeID": 15, "amount": 120}]},
                {"fittingID": 42, "shipTypeID": 11, "shouldOnlineModules": False,
                 "modules": [{"typeID": 14, "amount": 1}], "cargo": []},
            ])
            create.side_effect = FileExistsError
            with self.assertRaises(FileExistsError):
                export["export_academy_ships"]("export")

    def test_missing_fitting_never_writes_a_partial_catalogue(self):
        export = runpy.run_path(str(Path(__file__).with_name("extract-client-sde.py")))
        fitting = SimpleNamespace(ship_type_id=10, should_online_modules=False, modules=[], cargo=[])
        loaders = {
            "academyships.common.data": SimpleNamespace(get_academy_ships=lambda: [41, 42]),
            "evefitting.storage": SimpleNamespace(get_fitting_by_id={41: fitting}.__getitem__),
        }
        with patch.dict(sys.modules, loaders), patch("os.open") as create:
            with self.assertRaises(KeyError):
                export["export_academy_ships"]("export")
            create.assert_not_called()


if __name__ == "__main__":
    unittest.main()
