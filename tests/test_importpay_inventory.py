from io import BytesIO
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import unittest

from db.legacy.importpay.inventory import GROUPS, inspect_header, inventory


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
