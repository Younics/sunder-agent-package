"""The shipped distribution, rather than a source build, owns the test boundary."""
import hashlib
import io
from pathlib import Path
import stat
import sys
import tempfile
import unittest
from unittest.mock import patch
from urllib.parse import urlsplit
from zipfile import ZipFile, ZipInfo

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "release"))
import published_app as app
from test_native_runtime_evidence import fixture_app_release


class PublishedAppTests(unittest.TestCase):
    def test_independent_provenance_reads_request_fresh_redirects_for_the_same_asset(self):
        with patch.object(app.subprocess, "check_output", return_value=b"{}") as curl:
            for _ in range(2):
                app.release_provenance.__wrapped__("1.2.0")
        first, second = [urlsplit(call.args[0][-1]) for call in curl.call_args_list]
        for url in (first, second):
            self.assertEqual(app.DISTRIBUTION + "/app/v1.2.0/release-provenance.json", url._replace(query="").geturl())
            self.assertTrue(url.query)
        self.assertNotEqual(first.query, second.query)

    @patch.object(app, "release_provenance", fixture_app_release)
    def test_wrong_distribution_bytes_never_reach_the_platform_extractor(self):
        with tempfile.TemporaryDirectory() as temporary:
            target = Path(temporary) / "native"
            rid = "linux-arm64"
            approved = dict(app.selection(rid), size=4, sha256=hashlib.sha256(b"good").hexdigest())

            class Response:
                stdout = io.BytesIO(b"bad!")

                def wait(self):
                    return 0

                def poll(self):
                    return 0

            with patch.object(app, "current_rid", return_value=rid), \
                 patch.object(app, "selection", return_value=approved), \
                 patch.object(app.subprocess, "Popen", return_value=Response()) as command, \
                 patch.object(app, "download_from_api") as fallback, \
                 self.assertRaisesRegex(ValueError, "downloaded bytes differ"):
                app.prepare(target)
            command.assert_called_once()
            fallback.assert_not_called()
            download_url = urlsplit(command.call_args.args[0][-1])
            self.assertEqual(approved["url"], download_url._replace(query="").geturl())
            self.assertTrue(download_url.query)
            self.assertFalse((target / "app-input.json").exists())
            self.assertFalse((target / approved["name"]).exists())

    @patch.object(app, "release_provenance", fixture_app_release)
    def test_dns_failure_cannot_select_a_different_api_asset(self):
        import subprocess
        with tempfile.TemporaryDirectory() as temporary:
            target = Path(temporary) / "native"
            approved = dict(app.selection("linux-arm64"), size=4, sha256="a" * 64)
            dns = subprocess.CalledProcessError(6, ["curl"])
            with patch.object(app, "current_rid", return_value="linux-arm64"), \
                 patch.object(app, "selection", return_value=approved), \
                 patch.object(app.read_retry, "verified_download", side_effect=dns) as download, \
                 patch.object(app, "api_asset", return_value=(app.RELEASE_API + "/assets/123", 4, "b" * 64)), \
                 self.assertRaisesRegex(ValueError, "asset API differs"):
                app.prepare(target)
            download.assert_called_once()
            self.assertFalse((target / approved["name"]).exists())

    def test_velopack_projects_the_app_and_its_bundled_host_without_installing(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            archive = root / "full.nupkg"
            host = "RuntimeHost/RuntimeHost/Sunder.Runtime.Host.dll"
            with ZipFile(archive, "w") as package:
                package.writestr("lib/app/Sunder.App.dll", b"shipped App")
                package.writestr("lib/app/" + host, b"bundled Host")
                package.writestr("other/update.exe", b"not part of the payload")
            app.extract_full(archive, root / "app")
            self.assertEqual(b"shipped App", (root / "app/Sunder.App.dll").read_bytes())
            self.assertEqual(b"bundled Host", (root / "app" / host).read_bytes())
            self.assertFalse((root / "app/other").exists())

    def test_mac_qualification_requires_one_managed_entry_and_the_bundle_launcher(self):
        with tempfile.TemporaryDirectory() as temporary:
            bundle = Path(temporary).resolve() / "Sunder.app"
            native = bundle / "Contents/MacOS"
            managed = bundle / "Contents/Resources"
            native.mkdir(parents=True)
            managed.mkdir()
            launcher = native / "Sunder.App"
            launcher.touch()
            (native / "Sunder.App.dll").touch()
            self.assertEqual(native, app.macos_app_directory(bundle))
            (managed / "Sunder.App.dll").touch()
            with self.assertRaisesRegex(ValueError, "ambiguous"):
                app.macos_app_directory(bundle)
            (native / "Sunder.App.dll").unlink()
            self.assertEqual(managed, app.macos_app_directory(bundle))
            launcher.unlink()
            with self.assertRaisesRegex(ValueError, "Not a regular input"):
                app.macos_app_directory(bundle)

    def test_ambiguous_or_linked_windows_payload_cannot_create_partial_projection(self):
        for path, mode in (("sunder.App.dll", stat.S_IFREG), ("Linked.dll", stat.S_IFLNK)):
            with self.subTest(path=path), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                archive = root / "full.nupkg"
                with ZipFile(archive, "w") as package:
                    package.writestr("lib/app/Sunder.App.dll", b"published")
                    member = ZipInfo("lib/app/" + path)
                    member.create_system = 3
                    member.external_attr = (mode | 0o644) << 16
                    package.writestr(member, b"ambiguous")
                with self.assertRaises(ValueError):
                    app.extract_full(archive, root / "app")
                self.assertFalse((root / "app").exists())


if __name__ == "__main__":
    unittest.main()
