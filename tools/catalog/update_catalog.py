"""Fetch public catalog revisions and prepare a reviewable patch without applying it."""

import argparse
from difflib import diff_bytes, unified_diff
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import tarfile
import tempfile
from urllib.request import Request, urlopen

from import_catalog import REPOSITORIES, build_catalog


CATALOG_FILES = ("rules.json", "sources.json", "THIRD-PARTY-NOTICES.txt")
GITHUB_HEADERS = {"User-Agent": "WindowsAppClassifier-catalog-updater"}


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def validate_revisions(revisions):
    if not isinstance(revisions, dict) or any(
            not isinstance(revisions.get(name), str) or not re.fullmatch(r"[a-f0-9]{40}", revisions[name])
            for name in REPOSITORIES):
        raise ValueError("Each catalog needs a full Git commit SHA.")
    return revisions


def latest_revisions():
    headers = {**GITHUB_HEADERS, "Accept": "application/vnd.github+json"}
    if token := os.environ.get("GITHUB_TOKEN"):
        headers["Authorization"] = f"Bearer {token}"
    revisions = {}
    for name, repo in REPOSITORIES.items():
        request = Request(f"https://api.github.com/repos/{repo}/commits/master", headers=headers)
        with urlopen(request, timeout=30) as response:
            revisions[name] = json.load(response)["sha"]
    return validate_revisions(revisions)


def archive_sha(path):
    with path.open("rb") as archive:
        return hashlib.file_digest(archive, "sha256").hexdigest()


def download_archive(destination, url):
    request = Request(url, headers=GITHUB_HEADERS)
    with tempfile.NamedTemporaryFile(dir=destination.parent, delete=False) as output:
        temporary = Path(output.name)
    try:
        with urlopen(request, timeout=120) as response, temporary.open("wb") as output:
            shutil.copyfileobj(response, output)
            received = output.tell()
            expected = response.headers.get("Content-Length")
            if expected and received != int(expected):
                raise OSError("The upstream archive download was incomplete.")
        temporary.replace(destination)
    finally:
        temporary.unlink(missing_ok=True)


def fetch_archives(destination, revisions, baseline, cache):
    destination.mkdir()
    for name, repo in REPOSITORIES.items():
        sha = revisions[name]
        target = destination / f"{name}.tar.gz"
        if cache is None:
            archive = target
        else:
            archive = cache / f"{name}-{sha}.tar.gz"
        current = baseline[name]
        expected = current["sha256"] if current["revision"] == sha else None
        if not archive.is_file() or (expected and archive_sha(archive) != expected):
            download_archive(archive, f"https://codeload.github.com/{repo}/tar.gz/{sha}")
            if expected and archive_sha(archive) != expected:
                raise ValueError(f"The pinned archive checksum changed for {repo}.")
        if cache is not None:
            shutil.copyfile(archive, target)
    (destination / "revisions.json").write_text(json.dumps(revisions), encoding="utf-8")


def rule_changes(previous, current):
    def index(rules):
        def key(rule):
            return tuple((rule.get(field) or "").lower() for field in ("executable", "productName", "companyName"))
        return {key(rule): rule for rule in rules}

    old, new = index(previous), index(current)
    return {
        "added": len(new.keys() - old.keys()),
        "removed": len(old.keys() - new.keys()),
        "changed": sum(old[key] != new[key] for key in old.keys() & new.keys()),
    }


def write_patch(original, generated, output):
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=output.parent, delete=False) as placeholder:
        temporary = Path(placeholder.name)
    try:
        with temporary.open("wb") as stream:
            for name in CATALOG_FILES:
                old = (original / name).read_bytes()
                new = (generated / name).read_bytes().replace(b"\r\n", b"\n")
                if old.replace(b"\r\n", b"\n") == new:
                    continue
                if b"\r\n" in old and b"\n" not in old.replace(b"\r\n", b""):
                    new = new.replace(b"\n", b"\r\n")
                path = f"catalog/{name}".encode()
                stream.write(b"diff --git a/" + path + b" b/" + path + b"\n")
                for line in diff_bytes(unified_diff, old.splitlines(keepends=True), new.splitlines(keepends=True),
                                       fromfile=b"a/" + path, tofile=b"b/" + path):
                    stream.write(line)
                    if not line.endswith(b"\n"):
                        stream.write(b"\n\\ No newline at end of file\n")
        temporary.replace(output)
    finally:
        temporary.unlink(missing_ok=True)


def prepare_patch(catalog, patch, cache=None, offline_sources=None):
    baseline = read_json(catalog / "sources.json")["sources"]
    before = validate_revisions({name: baseline[name]["revision"] for name in REPOSITORIES})
    revisions = (validate_revisions(read_json(offline_sources / "revisions.json"))
                 if offline_sources is not None else latest_revisions())
    updated = {name: {"before": before[name], "after": revisions[name]}
               for name in REPOSITORIES if before[name] != revisions[name]}
    if not updated:
        return {"status": "unchanged", "updatedSources": {}}

    if cache is not None:
        cache.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="wac-catalog-") as temporary:
        workspace = Path(temporary)
        archives = offline_sources
        if archives is None:
            archives = workspace / "sources"
            fetch_archives(archives, revisions, baseline, cache)
        generated = workspace / "catalog"
        build_catalog(archives, generated)
        counts = rule_changes(read_json(catalog / "rules.json"), read_json(generated / "rules.json"))
        write_patch(catalog, generated, patch)
    return {"status": "patch-created", "patch": str(patch), "updatedSources": updated, "rules": counts}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--patch", required=True, type=Path, help="Path to the Git patch to write")
    inputs = parser.add_mutually_exclusive_group()
    inputs.add_argument("--cache", type=Path, help="Reuse archives stored by source and Git SHA")
    inputs.add_argument("--offline-sources", type=Path, help="Use existing archives and revisions instead of GitHub")
    options = parser.parse_args()
    if options.patch.suffix.lower() != ".patch":
        parser.error("--patch must point to a .patch file")
    catalog = Path(__file__).resolve().parents[2] / "catalog"
    try:
        print(json.dumps(prepare_patch(catalog, options.patch.resolve(), options.cache, options.offline_sources), indent=2))
    except (OSError, ValueError, KeyError, tarfile.TarError) as error:
        parser.error(str(error))


if __name__ == "__main__":
    main()
