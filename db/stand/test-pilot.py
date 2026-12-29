"""Synthetic offline tests; no Oracle, Docker, credentials or application data."""
import hashlib
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

from rehearse import digest, verify, ROOT


class PackageTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(dir=Path.home())
        self.addCleanup(tmp.cleanup)
        self.tmp = Path(tmp.name)
        self.folder = self.tmp / "package"
        self.folder.mkdir()
        (self.folder / "jack.dmp").write_bytes(b"sample")
        (self.folder / "jack.log").write_bytes(b"synthetic test")
        (self.folder / "snapshot.txt").write_text(
            "format=avers-jack-1\nschema=JACK\ndb=TEST\ndbid=123\nversion=10.2.0.1.0\n"
            "charset=CL8MSWIN1251\ntime=2026-12-28T15:00:00+06:00\nscn=456\ntables=3\nmb=1\n")
        self.seal()

    def seal(self):
        path = self.folder / "SHA256SUMS"
        path.write_text("".join(f"{digest(self.folder / name)}  {name}\n"
                                for name in ("jack.dmp", "jack.log", "snapshot.txt")))
        self.checksum = digest(path)

    def test_delivery(self):
        target = self.tmp / "copy.dmp"
        self.assertEqual(verify(self.folder, self.checksum.upper(), "123", target)["scn"], "456")
        self.assertEqual(target.read_bytes(), b"sample")
        with self.assertRaises(FileExistsError):
            verify(self.folder, self.checksum, "123", target)

    def test_bad_files(self):
        for name in ("jack.dmp", "jack.log", "snapshot.txt", "SHA256SUMS"):
            path = self.folder / name
            original = path.read_bytes()
            for replacement in (b"", original + b"x"):
                path.write_bytes(replacement)
                with self.assertRaises(ValueError):
                    verify(self.folder, self.checksum, "123")
            path.write_bytes(original)

    def test_wrong_source(self):
        with self.assertRaises(ValueError):
            verify(self.folder, self.checksum, "999")
        path = self.folder / "snapshot.txt"
        path.write_text(path.read_text().replace("schema=JACK", "schema=OTHER"))
        self.seal()
        with self.assertRaises(ValueError):
            verify(self.folder, self.checksum, "123")

    def test_extra_file(self):
        (self.folder / "other.sql").touch()
        with self.assertRaises(ValueError):
            verify(self.folder, self.checksum, "123")

    def test_collector(self):
        # Shell stubs only; replace the OS probe on a Windows Git Bash test host.
        stub = self.tmp / "tools.sh"
        stub.write_text("""uname() { echo Linux; }
stat() { if [[ $2 == %a ]]; then echo 700; else echo 1; fi; }
df() { echo 'disk 99999999 0 99999999 0% /'; }
sqlplus() {
  printf 'db=TEST\\ndbid=123\\ninstance=DEMO\\nversion=10.2\\ncharset=CL8MSWIN1251\\ntime=2026-12-28T15:00:00+06:00\\ntables=3\\nmb=1\\nscn=456\\ndirectory=%s\\n' "$PWD" >probe.txt
}
expdp() {
  [[ "$*" == *"SCHEMAS=JACK"* && "$*" == *"FLASHBACK_SCN=456"* ]] || return 1
  echo 'sample' >"${5#DUMPFILE=}"
  echo 'done' >"${6#LOGFILE=}"
  return "$RC"
}
""", encoding="ascii", newline="\n")
        env = dict(os.environ, ORACLE_SID="DEMO", BASH_ENV=stub.as_posix(), TWO_TASK="", LOCAL="")
        for case, mode, confirm, rc, success in (("ready", "check", "", 0, True), ("wrong", "export", "9", 0, False),
                                                ("warn", "export", "123", 5, False), ("ok", "export", "123", 0, True)):
            out = (self.tmp / case).as_posix()
            if os.name == "nt":
                out = "/" + out[0].lower() + out[2:]
            result = subprocess.run(["bash", "collect.sh", mode, "pilot", out],
                                    cwd=ROOT / "db/legacy/pilot", env=dict(env, RC=str(rc)),
                                    input=(confirm + "\n").encode(), capture_output=True)
            self.assertEqual(result.returncode == 0, success, (result.stdout + result.stderr).decode(errors="replace"))
            manifests = list((self.tmp / case).rglob("SHA256SUMS"))
            self.assertEqual(len(manifests), int(case == "ok"))
            if manifests:
                verify(manifests[0].parent, hashlib.sha256(manifests[0].read_bytes()).hexdigest(), "123")


if __name__ == "__main__":
    unittest.main()
