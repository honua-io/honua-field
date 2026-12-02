import hashlib
import importlib.util
import io
import json
import tempfile
import unittest
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path


script = Path(__file__).with_name("verify-public-android-packages.py")
spec = importlib.util.spec_from_file_location("public_android_packages", script)
verifier = importlib.util.module_from_spec(spec)
spec.loader.exec_module(verifier)


class AndroidPackageProofTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.apk = self.root / "installed.apk"
        with zipfile.ZipFile(self.apk, "w") as apk:
            apk.writestr("lib/x86_64/libapp.so", b"app")
        self.props = ET.fromstring("""<Project><PropertyGroup>
            <HonuaSdkDotNetTrainVersion>6.3.0</HonuaSdkDotNetTrainVersion>
            <HonuaMobileVersion>0.1.0-alpha.4</HonuaMobileVersion>
            <HonuaMobileVersion Condition="experimental">9</HonuaMobileVersion>
        </PropertyGroup></Project>""")
        self.assets = {"targets": {verifier.TARGET: {}}, "libraries": {}, "packageFolders": {str(self.root): {}}}
        self.core = {}
        self.public_bytes = {}
        for name in ("Honua.Sdk.Field", "Honua.Mobile.Offline", "Honua.Mobile.Offline.Tasks"):
            version = "6.3.0" if name.startswith("Honua.Sdk.") else "0.1.0-alpha.4"
            key = f"{name}/{version}"
            path = self.root / key.lower()
            path.mkdir(parents=True)
            data = f"signed archive {name}".encode()
            filename = f"{name}.{version}.nupkg".lower()
            (path / filename).write_bytes(data)
            self.public_bytes[f"{verifier.FLAT_CONTAINER}/{key.lower()}/{filename}"] = data
            self.assets["targets"][verifier.TARGET][key] = {}
            self.assets["libraries"][key] = {"path": key.lower(), "sha512": "nuget-content-hash"}
            (path / ".nupkg.metadata").write_text(json.dumps({
                "source": verifier.PUBLIC_SOURCE, "contentHash": "nuget-content-hash"}))
            self.core[name] = {"resolved": version, "contentHash": "nuget-content-hash"}
        self.lock = {"dependencies": {"net11.0": self.core}}

    def verify(self):
        def fetch(url, *, timeout):
            return io.BytesIO(self.public_bytes[url])
        return verifier.verify(self.apk, self.assets, self.lock, self.props, fetch)

    def test_receipt_covers_apk_and_signed_archives(self):
        receipt = self.verify()
        self.assertEqual(receipt["apkSha256"], hashlib.sha256(self.apk.read_bytes()).hexdigest())
        sdk = receipt["packages"]["Honua.Sdk.Field"]
        self.assertEqual(sdk["archiveSha256"], hashlib.sha256(b"signed archive Honua.Sdk.Field").hexdigest())
        self.assertEqual(sdk["nugetContentHash"], "nuget-content-hash")

    def test_rejects_cached_archive_that_differs_from_public(self):
        next(self.root.rglob("*.nupkg")).write_bytes(b"substituted")
        with self.assertRaisesRegex(ValueError, "differs from the NuGet.org archive"):
            self.verify()

    def test_rejects_private_feed_and_stale_lock(self):
        self.core["Honua.Sdk.Field"]["contentHash"] = "stale"
        with self.assertRaisesRegex(ValueError, "committed Core lock"):
            self.verify()
        metadata = next(self.root.rglob(".nupkg.metadata"))
        metadata.write_text(json.dumps({"source": "local-feed", "contentHash": "nuget-content-hash"}))
        with self.assertRaisesRegex(ValueError, "Unexpected package source"):
            self.verify()

    def test_rejects_a_different_mobile_train(self):
        self.props.find(".//HonuaMobileVersion").text = "0.1.0-alpha.5"
        with self.assertRaisesRegex(ValueError, "committed Honua.Mobile. version"):
            self.verify()


if __name__ == "__main__":
    unittest.main()
