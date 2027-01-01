"""Run with: BEPINEX_ZIP=<be.794 linux zip> python3 -m unittest test_install

Close Stage Tour first: the script refuses to install while it runs.
"""
import hashlib
import os
import subprocess
import sys
import tempfile
import time
import unittest
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
ZIP = os.environ["BEPINEX_ZIP"]
POSIX = "Facepunch.Steamworks.Posix".encode("utf-16-le")
PATCHED = "97a14fbe8ec064d3876bf34b2a3f6328bf1f3127fd9512bd1c09ac08381779c6"


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def tree(root):
    return {str(p.relative_to(root)): sha(p) for p in Path(root).rglob("*") if p.is_file()}


def processes(name):
    found = []
    for proc in Path("/proc").glob("[0-9]*"):
        try:
            if (proc / "comm").read_text().strip() == name:
                found.append(int(proc.name))
        except OSError:
            pass
    return found


class Install(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if processes("StageTour") or processes("StageTour.exe"):
            raise RuntimeError("Close Stage Tour before running these tests.")

    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.tmp = Path(self._tmp.name)
        self.game = self.tmp / "STAGE TOUR"
        self.game.mkdir()
        for name in ("StageTour", "GameAssembly.so", "UnityPlayer.so"):
            (self.game / name).write_bytes(b"\x7fELF")
        self.dll = self.tmp / "StageTourEnhanced.dll"
        self.dll.write_bytes(b"MZ new " + POSIX)
        self.home = self.tmp / "home"
        self.home.mkdir()

    def run_script(self, *args, game=True):
        cmd = [sys.executable, "-I", str(HERE / "install.py"), "--bepinex", ZIP, "--mod", str(self.dll)]
        if game:
            cmd += ["--game", str(self.game)]
        return subprocess.run(cmd + list(args), capture_output=True, text=True, env={**os.environ, "HOME": str(self.home)})

    def refused(self, r, word):
        self.assertNotEqual(r.returncode, 0, r.stdout)
        self.assertIn(word, r.stderr)
        self.assertNotIn("Traceback", r.stderr)

    def halfway(self, r, word):
        self.refused(r, word)
        self.assertNotIn("Nothing was changed", r.stderr)

    def leftovers(self):
        return [p.name for p in self.game.iterdir() if p.name.startswith(".ste")]

    def test_installs_everything(self):
        r = self.run_script()
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertEqual(sha(self.game / "BepInEx/core/libdobby.so"), PATCHED)
        self.assertEqual((self.game / "BepInEx/plugins/StageTourEnhanced/StageTourEnhanced.dll").read_bytes(), self.dll.read_bytes())
        self.assertTrue(os.access(self.game / "run_bepinex.sh", os.X_OK))
        self.assertTrue((self.game / "dotnet/libcoreclr.so").is_file())
        self.assertIn("./run_bepinex.sh %command%", r.stdout)
        self.assertEqual((self.game / "StageTour").read_bytes(), b"\x7fELF")

    def test_second_run_changes_nothing(self):
        self.run_script()
        before = tree(self.game)
        r = self.run_script()
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertEqual(tree(self.game), before)

    def test_keeps_settings_and_songs_and_backs_up_the_old_mod(self):
        mod = self.game / "BepInEx/plugins/StageTourEnhanced/StageTourEnhanced.dll"
        cfg = self.game / "BepInEx/config/com.reuben.stagetourenhanced.cfg"
        song = self.game / "CustomSongs/a/song.ini"
        for p, data in ((mod, b"old"), (cfg, b"mine"), (song, b"song")):
            p.parent.mkdir(parents=True)
            p.write_bytes(data)
        r = self.run_script()
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertEqual(cfg.read_bytes(), b"mine")
        self.assertEqual(song.read_bytes(), b"song")
        kept = list(self.game.glob("ste-backup-*/BepInEx/plugins/StageTourEnhanced/StageTourEnhanced.dll"))
        self.assertEqual([p.read_bytes() for p in kept], [b"old"])

    def test_moves_windows_bepinex_aside(self):
        for name in ("winhttp.dll", "dotnet/coreclr.dll", "BepInEx/core/old.dll", "BepInEx/interop/x.dll"):
            p = self.game / name
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_bytes(b"windows")
        cfg = self.game / "BepInEx/config/com.reuben.stagetourenhanced.cfg"
        cfg.parent.mkdir(parents=True)
        cfg.write_text("Folders = Z:/home/u/Songs\n")
        r = self.run_script()
        self.assertEqual(r.returncode, 0, r.stderr)
        for name in ("winhttp.dll", "dotnet/coreclr.dll", "BepInEx/core/old.dll", "BepInEx/interop/x.dll"):
            self.assertFalse((self.game / name).exists(), name)
            self.assertEqual(len(list(self.game.glob("ste-backup-*/" + name))), 1, name)
        self.assertIn("Folders", r.stdout)

    def test_refusals_change_nothing(self):
        cases = []
        bad_zip = self.tmp / "bad.zip"
        with zipfile.ZipFile(bad_zip, "w") as z:
            z.writestr("../evil", "x")
        cases.append((["--bepinex", str(bad_zip)], "BepInEx"))
        altered = self.tmp / "altered.zip"
        altered.write_bytes(Path(ZIP).read_bytes())
        with zipfile.ZipFile(altered, "a") as z:
            z.writestr("extra", "x")
        cases.append((["--bepinex", str(altered)], "expected BepInEx zip"))
        old = self.tmp / "old.dll"
        old.write_bytes(b"MZ Win64 only")
        cases.append((["--mod", str(old)], "native Linux"))
        cases.append((["--mod", str(self.tmp / "none.dll")], "not found"))
        before = tree(self.tmp)
        for args, word in cases:
            with self.subTest(args=args):
                self.refused(self.run_script(*args), word)
                self.assertEqual(tree(self.tmp), before)

    def windows_install(self):
        names = ("winhttp.dll", "dotnet/coreclr.dll", "BepInEx/core/old.dll", "BepInEx/interop/x.dll",
                 "BepInEx/unity-libs/u.dll", "BepInEx/cache/c.dat")
        for name in names:
            p = self.game / name
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_bytes(b"windows")
        return names

    def run_failing(self, func, after, action="raise OSError(28, 'No space left on device')", then=()):
        """Runs the script and does this action at each call to func after the first ones. From then on, the
        functions in `then` fail too."""
        code = (
            "import sys, runpy, shutil, os, pathlib, subprocess\n"
            "owners = {'shutil': shutil, 'os': os, 'Path': pathlib.Path}\n"
            f"left = {after}\n"
            "def replace(path, make):\n"
            "    owner, name = path.split('.')\n"
            "    setattr(owners[owner], name, make(getattr(owners[owner], name)))\n"
            "def failing(real):\n"
            "    def fake(*a, **k):\n"
            "        global left\n"
            "        left -= 1\n"
            "        if left < 0:\n"
            f"            {action}\n"
            "        return real(*a, **k)\n"
            "    return fake\n"
            "def failing_then(real):\n"
            "    def fake(*a, **k):\n"
            "        if left < 0: raise OSError(30, 'Read-only file system')\n"
            "        return real(*a, **k)\n"
            "    return fake\n"
            f"replace({func!r}, failing)\n"
            f"for f in {tuple(then)!r}: replace(f, failing_then)\n"
            "sys.argv = sys.argv[1:]\n"
            "runpy.run_path(sys.argv[0], run_name='__main__')\n")
        return subprocess.run([sys.executable, "-I", "-c", code, str(HERE / "install.py"), "--bepinex", ZIP,
                               "--mod", str(self.dll), "--game", str(self.game)],
                              capture_output=True, text=True, env={**os.environ, "HOME": str(self.home)})

    def test_running_again_finishes_an_interrupted_install(self):
        full, ctrl_c, killed = "raise OSError(28, 'No space left on device')", "raise KeyboardInterrupt", "os._exit(9)"
        for n, (after, action) in enumerate([(0, full), (1, full), (3, full), (5, full), (8, full), (100, full),
                                             (4, ctrl_c), (50, ctrl_c), (4, killed), (50, killed)], 1):
            with self.subTest(after=after, action=action):
                names = self.windows_install()
                r = self.run_failing("shutil.move", after, action)
                if action == killed:
                    self.assertEqual(r.returncode, 9)
                else:
                    self.halfway(r, "run it again")
                    self.assertIn("interrupted" if action == ctrl_c else "No space left", r.stderr)
                r = self.run_script()
                self.assertEqual(r.returncode, 0, r.stderr)
                for name in names:
                    self.assertFalse((self.game / name).exists(), name)
                    kept = [p for p in self.game.glob("ste-backup-*/" + name) if p.read_bytes() == b"windows"]
                    self.assertEqual(len(kept), n, name)
                self.assertEqual(sha(self.game / "BepInEx/core/libdobby.so"), PATCHED)
                self.assertEqual(self.leftovers(), [])

    def test_disk_turning_read_only_halfway_is_reported_as_such(self):
        self.windows_install()
        r = self.run_failing("shutil.move", 3, then=("os.unlink", "os.rmdir"))
        self.halfway(r, "run it again")
        self.assertIn("ste-backup-", r.stderr)
        self.assertEqual(self.run_script().returncode, 0)
        self.assertEqual(self.leftovers(), [])

    def test_failed_cleanup_is_not_a_failed_install(self):
        r = self.run_failing("os.rmdir", 0)
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertIn("%command%", r.stdout)

    def test_ctrl_c_before_the_install_changes_nothing(self):
        self.windows_install()
        before = tree(self.game)
        self.refused(self.run_failing("Path.write_bytes", 60, "raise KeyboardInterrupt"), "nterrupted")
        self.assertEqual(tree(self.game), before)

    def test_refuses_if_the_game_starts_in_the_meantime(self):
        fake = self.tmp / "StageTour"
        fake.write_bytes(Path("/usr/bin/sleep").resolve().read_bytes())
        fake.chmod(0o755)
        before = tree(self.game)
        start = f"left = 10**6; subprocess.Popen([{str(fake)!r}, '30'], stdout=-3, stderr=-3)"
        try:
            r = self.run_failing("Path.write_bytes", 5, start)
        finally:
            for pid in processes("StageTour"):
                if Path(f"/proc/{pid}/exe").resolve() == fake.resolve():
                    os.kill(pid, 9)
            while processes("StageTour"):
                time.sleep(0.05)
        self.refused(r, "running")
        self.assertEqual(tree(self.game), before)

    def test_makes_the_launch_script_executable_again(self):
        self.run_script()
        (self.game / "run_bepinex.sh").chmod(0o644)
        self.assertEqual(self.run_script().returncode, 0)
        self.assertTrue(os.access(self.game / "run_bepinex.sh", os.X_OK))

    def test_unreadable_mod_is_refused(self):
        self.dll.chmod(0)
        self.refused(self.run_script(), "Nothing was changed")

    def test_broken_link_in_the_way_is_refused(self):
        (self.game / "BepInEx").symlink_to(self.tmp / "nowhere")
        self.refused(self.run_script(), "in the way")

    def test_moves_windows_bepinex_aside_without_its_winhttp(self):
        self.windows_install()
        (self.game / "winhttp.dll").unlink()
        self.assertEqual(self.run_script().returncode, 0)
        self.assertFalse((self.game / "BepInEx/interop/x.dll").exists())
        self.assertEqual(len(list(self.game.glob("ste-backup-*/BepInEx/interop/x.dll"))), 1)

    def test_full_disk_changes_nothing(self):
        self.windows_install()
        before = tree(self.game)
        r = self.run_failing("Path.write_bytes", 60)
        self.refused(r, "Nothing was changed")
        self.assertEqual(tree(self.game), before)
        self.assertEqual(sorted(p.name for p in self.game.iterdir() if p.name.startswith((".ste", "ste"))), [])

    def test_read_only_folder_is_refused(self):
        self.game.chmod(0o555)
        try:
            self.refused(self.run_script(), "Nothing was changed")
        finally:
            self.game.chmod(0o755)

    def test_file_in_the_way_is_refused(self):
        (self.game / "BepInEx").mkdir()
        (self.game / "BepInEx/plugins").write_bytes(b"x")
        before = tree(self.game)
        self.refused(self.run_script(), "in the way")
        self.assertEqual(tree(self.game), before)

    def test_unreadable_settings_still_end_well(self):
        cfg = self.game / "BepInEx/config/com.reuben.stagetourenhanced.cfg"
        cfg.parent.mkdir(parents=True)
        cfg.write_text("Folders = /mnt/z:/a\n")
        r = self.run_script()
        self.assertNotIn("Windows paths", r.stdout)
        cfg.chmod(0)
        r = self.run_script()
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertIn("%command%", r.stdout)

    def test_refuses_the_windows_build(self):
        for name in ("StageTour", "GameAssembly.so"):
            (self.game / name).unlink()
        (self.game / "StageTour.exe").write_bytes(b"MZ")
        self.refused(self.run_script(), "Proton")
        self.assertFalse((self.game / "BepInEx").exists())

    def test_refuses_another_folder(self):
        for name in ("StageTour", "GameAssembly.so"):
            (self.game / name).unlink()
        self.refused(self.run_script(), "Stage Tour")
        self.assertFalse((self.game / "BepInEx").exists())

    def test_finds_the_game_in_a_steam_library(self):
        steam = self.home / ".local/share/Steam/steamapps"
        lib = self.tmp / "lib"
        common = lib / "steamapps/common"
        common.mkdir(parents=True)
        steam.mkdir(parents=True)
        self.game.rename(common / "STAGE TOUR")
        self.game = common / "STAGE TOUR"
        (steam / "libraryfolders.vdf").write_text('"libraryfolders"\n{\n\t"0"\n\t{\n\t\t"path"\t\t"%s"\n\t}\n}\n' % lib)
        (lib / "steamapps/appmanifest_4452700.acf").write_text('"AppState"\n{\n\t"installdir"\t\t"STAGE TOUR"\n}\n')
        r = self.run_script(game=False)
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertTrue((self.game / "run_bepinex.sh").is_file())

    def test_says_so_when_the_game_is_not_found(self):
        self.refused(self.run_script(game=False), "--game")

    def test_refuses_while_the_game_runs(self):
        fake = self.tmp / "StageTour"
        fake.write_bytes(Path("/usr/bin/sleep").resolve().read_bytes())
        fake.chmod(0o755)
        p = subprocess.Popen([str(fake), "30"])
        try:
            self.refused(self.run_script(), "running")
        finally:
            p.kill()
            p.wait()
        self.assertFalse((self.game / "BepInEx").exists())


if __name__ == "__main__":
    unittest.main()
