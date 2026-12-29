from io import BytesIO
import json
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest

from db.legacy.importpay.inventory import GROUPS, inspect_header, inventory, load_rules, routes_for


def sample(columns):
    names = columns.split()
    header = bytearray(32)
    header[0] = 3
    struct.pack_into("<IHH", header, 4, 1, 33 + 32 * len(names), 1 + 12 * len(names))
    for name in names:
        field = bytearray(32)
        field[:len(name)] = name.encode("ascii")
        field[11], field[16] = ord("C"), 12
        header.extend(field)
    return bytes(header) + b"\r"


class ImportPayTests(unittest.TestCase):
    def test_folder_boundaries_and_filename_override(self):
        rules = [("bank/branch", "default", "", 1), ("bank/branch", "prefix", "alt_", 35),
                 ("bank/branch", "contains", "_special", 8)]
        self.assertEqual((1,), routes_for(Path("bank/branch/alt_folder/report.dbf"), rules))
        self.assertEqual((35,), routes_for(Path("BANK/BRANCH/ALT_REPORT.DBF"), rules))
        self.assertEqual((8, 35), routes_for(Path("bank/branch/alt_special.dbf"), rules))
        self.assertEqual((), routes_for(Path("bank/branch-old/alt_report.dbf"), rules))

    def test_path_conflict_does_not_expose_filename(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            script = root / "inventory.py"
            shutil.copyfile(Path(__file__).resolve().parents[1] / "db/legacy/importpay/inventory.py", script)
            rules = root / "routes.local.json"
            rules.write_text(json.dumps([["bank", "prefix", "private", 4]]))
            bank = root / "bank"
            bank.mkdir()
            (bank / "private.dbf").write_bytes(sample("LS DAT PERIOD IDEN SUMM6") + b" " * 61)
            run = subprocess.run([sys.executable, "-I", "-B", "-X", "utf8", str(script), folder],
                                 capture_output=True, timeout=15)
            self.assertEqual(2, run.returncode)
            self.assertIn("не хватает полей", run.stdout.decode("utf8"))
            self.assertNotIn(b"private", run.stdout + run.stderr)
            rules.write_text(json.dumps([["bank", "prefix", "", 999]]))
            with self.assertRaises(ValueError):
                load_rules(rules)

    def test_all_profiles_without_access_to_records(self):
        self.assertEqual(list(range(1, 36)), sorted(n for ids in GROUPS for n in ids))
        for ids, columns in GROUPS.items():
            with self.subTest(ids=ids):
                header = sample(columns)
                stream = BytesIO(header)
                _, matches = inspect_header(stream, len(header) + 1 + len(columns.split()) * 12)
                self.assertEqual(stream.tell(), len(header))
                self.assertTrue(set(ids) <= set(matches))

    def test_same_fields_do_not_determine_account_mapping(self):
        data = sample("LS DAT PERIOD IDEN SUMM6")
        self.assertEqual((19, 31), inspect_header(BytesIO(data), len(data) + 61)[1])

    def test_rejects_bad_size_duplicate_field_and_terminator(self):
        data = sample("LS DAT")
        for raw in [data[:-1] + b"X", sample("LS LS"), data[:-5], b"\x30" + data[1:]]:
            with self.assertRaises(ValueError):
                inspect_header(BytesIO(raw), len(data) + 25)
        with self.assertRaises(ValueError):
            inspect_header(BytesIO(data), len(data) + 24)

    def test_no_payment_or_path_disclosure_and_unknown_layout_is_not_success(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / "nested").mkdir()
            (root / "nested" / "secret-path.DBF").write_bytes(sample("PRIVATE") + b" secret-value")
            (root / "other.dbf").write_bytes(b"broken")
            groups, issues = inventory(root)
            self.assertEqual((1, 1), (groups.total(), issues.total()))
            script = Path(__file__).resolve().parents[1] / "db/legacy/importpay/inventory.py"
            run = subprocess.run([sys.executable, "-I", "-B", "-X", "utf8", str(script), folder],
                                 capture_output=True, timeout=15)
            self.assertEqual(2, run.returncode)
            for value in (b"secret", b"PRIVATE", root.name.encode()):
                self.assertNotIn(value, run.stdout + run.stderr)


if __name__ == "__main__":
    unittest.main()
