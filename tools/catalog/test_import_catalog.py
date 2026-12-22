from collections import Counter
import io
import json
from pathlib import Path
import tarfile
import tempfile
import unittest
from unittest.mock import patch

from import_catalog import Candidate, merge, portable_executables, scoop_candidates, winget_candidates


class ImportCatalogTests(unittest.TestCase):
    def test_scoop_shortcut_is_a_real_exe_not_the_shim(self):
        manifest = {
            "description": "A messaging app",
            "bin": [["helper.cmd", "chat"]],
            "architecture": {"64bit": {"shortcuts": [["bin\\ChatApp.exe", "Chat App"]]}},
        }
        data = json.dumps(manifest).encode()
        with tempfile.TemporaryDirectory() as temp:
            filename = Path(temp, "scoop.tar.gz")
            with tarfile.open(filename, "w:gz") as archive:
                item = tarfile.TarInfo("Extras-revision/bucket/chat.json")
                item.size = len(data)
                archive.addfile(item, io.BytesIO(data))
            rules = list(scoop_candidates("scoop-extras", filename, Counter(), {}))
        self.assertEqual(rules, [Candidate("scoop-extras", "Chat App", "Communication", executable="ChatApp.exe")])

    def test_winget_installer_is_not_a_runtime_exe(self):
        installer = {"InstallerType": "exe", "InstallerUrl": "https://example.com/sampletool.exe"}
        self.assertEqual(list(portable_executables({}, installer)), [])
        installer["InstallerType"] = "portable"
        self.assertEqual(list(portable_executables({}, installer)), ["sampletool.exe"])

    def test_winget_keeps_tabby_identity_without_naming_its_shared_llama_server(self):
        locale = {"PackageName": "Tabby", "Publisher": "TabbyML", "Tags": ["coding-assistant"]}
        installer = {
            "InstallerType": "zip",
            "NestedInstallerType": "portable",
            "NestedInstallerFiles": [
                {"RelativeFilePath": "bin\\LLAMA-SERVER.EXE"},
                {"RelativeFilePath": "bin\\tabby.exe"},
            ],
        }
        stats = Counter()
        with patch("import_catalog.winget_packages", return_value=[(locale, installer)]):
            rules = merge(winget_candidates(None, stats, {}), stats)
        self.assertCountEqual(rules, [
            {"category": "Tool.Coding", "displayName": "Tabby", "executable": "tabby.exe"},
            {"category": "Tool.Coding", "displayName": "Tabby", "productName": "Tabby", "companyName": "TabbyML"},
        ])

    def test_conflicting_executable_identity_is_discarded(self):
        stats = Counter()
        candidates = [
            Candidate("scoop-extras", "Example App", "Browser", executable="example.exe"),
            Candidate("winget", "Other App", "Communication", executable="EXAMPLE.EXE"),
            Candidate("winget", "Other App", "Communication", product="Other App", company="Other Inc"),
        ]
        self.assertEqual(merge(candidates, stats), [
            {"displayName": "Other App", "category": "Communication", "productName": "Other App", "companyName": "Other Inc"}
        ])
        self.assertEqual(stats["ambiguousIdentities"], 1)

    def test_export_excludes_contact_addresses_and_local_paths(self):
        stats = Counter()
        address = "sample" + "@" + "example.invalid"
        path = "X:" + "\\" + "Private"
        rules = merge([
            Candidate("winget", "Example App", "Browser", product="Example App", company=address),
            Candidate("winget", "Other App", "Communication", product="Other App", company=path),
        ], stats)
        self.assertEqual(rules, [])
        self.assertEqual(stats["privateMetadataExcluded"], 2)


if __name__ == "__main__":
    unittest.main()
