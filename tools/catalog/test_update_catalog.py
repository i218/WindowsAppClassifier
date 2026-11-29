import io
import json
from pathlib import Path
import tarfile
import tempfile
import unittest
from unittest.mock import patch

from import_catalog import REPOSITORIES, build_catalog
from update_catalog import CATALOG_FILES, prepare_patch, write_patch


def make_sources(directory, extras_sha, description):
    directory.mkdir()
    revisions = {"scoop-main": "1" * 40, "scoop-extras": extras_sha, "winget": "3" * 40}
    (directory / "revisions.json").write_text(json.dumps(revisions), encoding="utf-8")
    for name, repository in REPOSITORIES.items():
        root = f"{repository.split('/')[-1]}-{revisions[name]}"
        members = {"LICENSE": b"Test license\r\nSecond line\r\n"}
        if name == "scoop-extras":
            members["bucket/example.json"] = json.dumps({
                "description": description, "shortcuts": [["ExampleBrowser.exe", "Example App"]],
            }).encode()
        if name == "winget":
            members["manifests/e/Example/Notes/1.0/Example.Notes.yaml"] = b"""
ManifestType: singleton
PackageIdentifier: Example.Notes
PackageName: Example Notes
Publisher: Example
Tags: [note-taking]
"""
        with tarfile.open(directory / f"{name}.tar.gz", "w:gz") as archive:
            folder = tarfile.TarInfo(root)
            folder.type = tarfile.DIRTYPE
            archive.addfile(folder)
            for relative, data in members.items():
                file = tarfile.TarInfo(f"{root}/{relative}")
                file.size = len(data)
                archive.addfile(file, io.BytesIO(data))
    return revisions


class UpdateCatalogTests(unittest.TestCase):
    def test_unchanged_revisions_do_not_download_or_write_patch(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            revisions = make_sources(root / "sources", "2" * 40, "A web browser")
            build_catalog(root / "sources", root / "catalog")
            output = root / "catalog.patch"
            with patch("update_catalog.latest_revisions", return_value=revisions), \
                    patch("update_catalog.fetch_archives") as fetch:
                result = prepare_patch(root / "catalog", output)
            self.assertEqual(result["status"], "unchanged")
            fetch.assert_not_called()
            self.assertFalse(output.exists())

    def test_changed_revision_produces_patch_without_writing_current_catalog(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            make_sources(root / "before", "2" * 40, "A web browser")
            make_sources(root / "after", "4" * 40, "A messaging app")
            catalog = root / "catalog"
            build_catalog(root / "before", catalog)
            prior = {name: (catalog / name).read_bytes() for name in CATALOG_FILES}
            self.assertNotIn(b"\r", prior["THIRD-PARTY-NOTICES.txt"])

            output = root / "catalog.patch"
            result = prepare_patch(catalog, output, offline_sources=root / "after")
            contents = output.read_text(encoding="utf-8")

            self.assertEqual(result["status"], "patch-created")
            self.assertEqual(result["rules"], {"added": 0, "removed": 0, "changed": 1})
            self.assertEqual(list(result["updatedSources"]), ["scoop-extras"])
            self.assertIn("--- a/catalog/rules.json", contents)
            self.assertIn('+"category": "Communication"', contents.replace("  ", ""))
            self.assertIn("+++ b/catalog/sources.json", contents)
            self.assertNotIn("THIRD-PARTY-NOTICES.txt", contents)
            self.assertEqual(prior, {name: (catalog / name).read_bytes() for name in CATALOG_FILES})

    def test_patch_ignores_line_endings_when_the_content_is_identical(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            before, after = root / "before", root / "after"
            before.mkdir()
            after.mkdir()
            for name in CATALOG_FILES:
                (before / name).write_bytes(b"same\r\n")
                (after / name).write_bytes(b"same\n")
            (after / "rules.json").write_bytes(b"changed\n")
            output = root / "catalog.patch"
            write_patch(before, after, output)
            contents = output.read_bytes()
            self.assertIn(b"+changed\r\n", contents)
            self.assertNotIn(b"sources.json", contents)
            self.assertNotIn(b"THIRD-PARTY-NOTICES.txt", contents)


if __name__ == "__main__":
    unittest.main()
