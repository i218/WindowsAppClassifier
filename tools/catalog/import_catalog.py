"""Build an offline WindowsAppClassifier catalog from public GitHub source archives."""

import argparse
from collections import Counter, defaultdict
from dataclasses import dataclass
import hashlib
import json
from pathlib import Path, PureWindowsPath
import re
import tarfile
import tempfile
from urllib.parse import unquote, urlsplit

from yaml import CSafeLoader, YAMLError, load


REPOSITORIES = {
    "scoop-main": "ScoopInstaller/Main",
    "scoop-extras": "ScoopInstaller/Extras",
    "winget": "microsoft/winget-pkgs",
}
# Package tags contribute exact, category-specific evidence. Descriptions use narrower phrases.
SIGNALS = {
    "Browser": ("browser web-browser internet-browser", r"\b(?:web|internet) browser\b"),
    "Communication": ("messaging messenger chat instant-messaging video-conferencing",
                      r"\b(?:instant messaging|messaging (?:app|client|service)|video conferencing|chat client|voice chat)\b"),
    "Tool.Drawing": ("drawing painting digital-painting illustration vector-graphics",
                     r"\b(?:digital paint(?:ing)?|drawing (?:app|program|tool)|vector graphics editor|pixel art editor)\b"),
    "Tool.Coding": ("ide code-editor source-code-editor debugger code-assistant coding-assistant compiler",
                    r"\b(?:source code editor|integrated development environment|coding agent|code editor|version control system|programming language compiler)\b"),
    "Tool.Capture": ("screen-capture screenshot screenshots screen-recorder screen-recording",
                     r"\b(?:screenshot tool|screen captur(?:e|ing)|screen record(?:er|ing))\b"),
    "Tool.Customization": ("desktop-customization live-wallpaper wallpapers window-management",
                           r"\b(?:live wallpaper|desktop customization|window management utility)\b"),
    "Tool.Networking": ("vpn vpn-client network-monitor packet-analyzer network-scanner",
                        r"\b(?:vpn (?:client|service|tunnel)|network (?:scanner|protocol analyzer)|virtual private network)\b"),
    "Tool.Security": ("antivirus anti-malware malware-protection password-manager ad-blocker adblocker adblock",
                      r"\b(?:ad[- ]?block(?:er|ing)|anti[- ]?virus|anti[- ]?malware|password manager)\b"),
    "Tool.Launcher": ("game-launcher gaming-platform",
                      r"\b(?:game launcher|launcher for (?:pc )?games|digital distribution (?:platform|service) for (?:video )?games|(?:video )?game (?:digital )?distribution (?:platform|service))\b"),
    "Tool.Utilities": ("system-utilities system-monitor task-manager disk-usage file-manager archiver",
                       r"\b(?:system utilities|utilities for power users|system monitoring tool|task manager|disk usage analyzer|file manager|file archiver)\b"),
    "Media": ("media-player audio-player video-player audio-editor video-editor",
              r"\b(?:media player|audio player|video player|audio editor|video editor|audio editing software)\b"),
    "Productivity": ("office-suite spreadsheet word-processor markdown-editor note-taking",
                     r"\b(?:office suite|spreadsheet (?:app|editor)|word processor|markdown editor|note[- ]taking (?:app|tool))\b"),
    "Game": ("video-game", r"\b(?:first[- ]person shooter game|role[- ]playing video game|real[- ]time strategy game|open[- ]source video game)\b"),
}
GENERIC_EXECUTABLES = {
    "app", "application", "client", "console", "editor", "electron", "game",
    "java", "javaw", "launcher", "manager", "node", "python", "pythonw",
    "runtime", "service", "start", "update", "updater",
    # Shipped by standalone llama.cpp and as a component of other applications.
    "llama-server",
}
MAX_METADATA_SIZE = 1024 * 1024
PRIVATE_METADATA = re.compile(
    r"\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b|\b[A-Z]:[\\/]|\\\\[^\s\\]+\\|(?<![\w/])/(?:home|users)/",
    re.IGNORECASE,
)


@dataclass(frozen=True)
class Candidate:
    source: str
    name: str
    category: str
    executable: str = ""
    product: str = ""
    company: str = ""

    @property
    def key(self):
        return tuple(value.lower() for value in (self.executable, self.product, self.company))

    def rule(self):
        rule = {"category": self.category, "displayName": self.name}
        if self.executable:
            rule["executable"] = self.executable
        else:
            rule.update(productName=self.product, companyName=self.company)
        return rule


def clean(value):
    return value.strip() if isinstance(value, str) and len(value) <= 4096 else ""


def identity(value):
    return re.sub(r"[\W_]+", "", value.lower())


def display(value):
    return value if value and len(value) <= 256 and value.isprintable() else ""


def sequence(value):
    return value if isinstance(value, list) else []


def exe_name(value):
    name = PureWindowsPath(clean(value)).name
    stem = name[:-4].lower()
    if (not name.lower().endswith(".exe") or not re.fullmatch(r"[\w .()+-]{1,100}\.exe", name, re.I)
            or stem in GENERIC_EXECUTABLES
            or re.search(r"(?:install|updat|uninstall|bootstrap|launcher|helper|crash|redist|setup|unins)", stem)):
        return ""
    return name


def category(tags, description):
    names = {clean(tag).lower().replace("_", "-").replace(" ", "-") for tag in sequence(tags)}
    with_tags = {name for name, (keywords, _) in SIGNALS.items() if names.intersection(keywords.split())}
    with_description = {name for name, (_, phrase) in SIGNALS.items() if re.search(phrase, description, re.I)}
    if len(with_tags) == 1 and (not with_description or with_tags.intersection(with_description)):
        return next(iter(with_tags))
    if len(with_description) == 1 and (not with_tags or with_description.intersection(with_tags)):
        return next(iter(with_description))
    return ""


def archive_entries(archive):
    # Streaming mode plus removing consumed TarInfo keeps historical manifest data out of memory.
    for item in iter(archive.next, None):
        archive.members.clear()
        if item.isfile() and item.size <= MAX_METADATA_SIZE:
            yield item, item.name.split("/")


def member_bytes(archive, member):
    with archive.extractfile(member) as stream:
        return stream.read()


def scoop_candidates(source, filename, stats, notices):
    with tarfile.open(filename, "r|gz") as archive:
        for member, parts in archive_entries(archive):
            if len(parts) == 2 and parts[1] == "LICENSE":
                notices[source] = member_bytes(archive, member).decode("utf-8-sig").strip()
            if len(parts) != 3 or parts[1] != "bucket" or not parts[2].endswith(".json"):
                continue

            stats[f"{source}:manifests"] += 1
            try:
                manifest = json.loads(member_bytes(archive, member).decode("utf-8-sig"))
            except (ValueError, UnicodeError):
                stats[f"{source}:malformed"] += 1
                continue

            bucket_id = parts[2][:-5]
            detected = category([], clean(manifest.get("description")))
            if not detected:
                continue

            architecture = manifest.get("architecture")
            variants = architecture.values() if isinstance(architecture, dict) else ()
            seen = set()
            for variant in [manifest, *(item for item in variants if isinstance(item, dict))]:
                shortcuts = {}
                for shortcut in sequence(variant.get("shortcuts")):
                    if isinstance(shortcut, list) and len(shortcut) >= 2:
                        executable = exe_name(shortcut[0])
                        title = display(clean(shortcut[1]))
                        if executable and title:
                            shortcuts[executable] = title
                if not shortcuts:
                    bins = variant.get("bin")
                    for entry in ([bins] if isinstance(bins, str) else sequence(bins)):
                        original = entry[0] if isinstance(entry, list) and entry else entry
                        executable = exe_name(original)
                        if executable and identity(executable[:-4]) == identity(bucket_id):
                            shortcuts[executable] = executable[:-4]
                for executable, title in shortcuts.items():
                    if executable.lower() not in seen:
                        seen.add(executable.lower())
                        yield Candidate(source, title, detected, executable=executable)


def version_key(value):
    pre_release = re.search(r"(?:alpha|beta|preview|nightly|insider|rc\d*)", value, re.I)
    tokens = tuple((1, int(part)) if part.isdigit() else (0, part.lower())
                   for part in re.split(r"(\d+)", value))
    return not bool(pre_release), tokens, value


def winget_packages(filename, stats, notices):
    # GitHub's tree archive is traversed without extracting any file to disk.
    packages = {}
    with tarfile.open(filename, "r|gz") as archive:
        for member, parts in archive_entries(archive):
            if len(parts) == 2 and parts[1] == "LICENSE":
                notices["winget"] = member_bytes(archive, member).decode("utf-8-sig").strip()
            if len(parts) < 6 or parts[1] != "manifests" or not parts[-1].endswith(".yaml"):
                continue

            package = tuple(parts[2:-2])
            version, name = parts[-2:]
            version_id = version_key(version)
            prior = packages.get(package)
            if prior is None or prior[0] < version_id:
                prior = (version_id, {})
                packages[package] = prior
            if prior[0] == version_id:
                prior[1][name] = member_bytes(archive, member)

    stats["winget:packages"] = len(packages)
    for _, files in packages.values():
        docs = {}
        for contents in files.values():
            try:
                node = load(contents, Loader=CSafeLoader)
            except (YAMLError, UnicodeError):
                stats["winget:malformed"] += 1
                continue
            if isinstance(node, dict):
                kind = node.get("ManifestType")
                if isinstance(kind, str):
                    docs[kind.lower()] = node

        locale = docs.get("defaultlocale") or docs.get("singleton")
        installer = docs.get("installer") or docs.get("singleton") or {}
        if locale and (not installer or locale.get("PackageIdentifier") == installer.get("PackageIdentifier")):
            stats["winget:localized"] += 1
            yield locale, installer


def portable_executables(root, entry):
    kind = clean(entry.get("InstallerType") or root.get("InstallerType")).lower()
    nested = clean(entry.get("NestedInstallerType") or root.get("NestedInstallerType")).lower()
    if kind == "zip" and nested == "portable":
        files = entry.get("NestedInstallerFiles") or root.get("NestedInstallerFiles")
        for item in sequence(files):
            if isinstance(item, dict):
                yield exe_name(item.get("RelativeFilePath"))
    elif kind == "portable":
        try:
            url = urlsplit(clean(entry.get("InstallerUrl")))
        except ValueError:
            return
        if url.scheme == "https":
            yield exe_name(unquote(url.path))


def winget_candidates(filename, stats, notices):
    for locale, root in winget_packages(filename, stats, notices):
        title = display(clean(locale.get("PackageName")))
        publisher = display(clean(locale.get("Publisher")))
        detected = category(locale.get("Tags"), clean(locale.get("ShortDescription")))
        if not title or not detected:
            continue

        product_pairs = {(title, publisher)} if publisher else set()
        executables = set()
        for entry in [root, *(item for item in sequence(root.get("Installers")) if isinstance(item, dict))]:
            executables.update(portable_executables(root, entry))
            for arp in sequence(entry.get("AppsAndFeaturesEntries")):
                if not isinstance(arp, dict):
                    continue
                product = display(clean(arp.get("DisplayName")))
                company = display(clean(arp.get("Publisher"))) or publisher
                if product and company:
                    product_pairs.add((product, company))
        for exe in sorted(executables - {""}):
            yield Candidate("winget", title, detected, executable=exe)
        for product, company in sorted(product_pairs):
            yield Candidate("winget", title, detected, product=product, company=company)


def merge(candidates, stats):
    groups = defaultdict(set)
    for candidate in candidates:
        groups[candidate.key].add(candidate)
        stats[f"{candidate.source}:candidates"] += 1

    rules = []
    for key, bucket in sorted(groups.items()):
        if len({item.category for item in bucket}) != 1 or (
                key[0] and len({identity(item.name) for item in bucket}) != 1):
            stats["ambiguousIdentities"] += 1
            continue
        chosen = min(bucket, key=lambda item: (item.source, item.name, item.executable, item.product, item.company))
        rule = chosen.rule()
        if any(PRIVATE_METADATA.search(value) for value in rule.values()):
            stats["privateMetadataExcluded"] += 1
            continue
        rules.append(rule)
        for source in {item.source for item in bucket}:
            stats[f"{source}:used"] += 1
    return rules


def write_json(path, value):
    with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", newline="\n",
                                     dir=path.parent, delete=False) as output:
        json.dump(value, output, ensure_ascii=False, indent=2)
        output.write("\n")
    Path(output.name).replace(path)


def build_catalog(source_directory, output_directory):
    revisions = json.loads((source_directory / "revisions.json").read_text(encoding="utf-8-sig"))
    stats = Counter()
    notices = {}
    candidates = []
    sources = {}
    for source, repository in REPOSITORIES.items():
        path = source_directory / f"{source}.tar.gz"
        revision = revisions.get(source, "")
        if not re.fullmatch(r"[a-f0-9]{40}", revision):
            raise ValueError(f"Missing Git commit SHA for {repository}")
        with tarfile.open(path, "r|gz") as archive:
            expected_root = f"{repository.split('/')[-1]}-{revision}"
            if archive.next().name.rstrip("/") != expected_root:
                raise ValueError(f"Archive root does not match the supplied Git revision for {repository}")
        with path.open("rb") as archive:
            digest = hashlib.file_digest(archive, "sha256").hexdigest()
        sources[source] = {"repository": f"https://github.com/{repository}", "revision": revision, "sha256": digest}
        if source == "winget":
            candidates.extend(winget_candidates(path, stats, notices))
        else:
            candidates.extend(scoop_candidates(source, path, stats, notices))

    if set(notices) != set(REPOSITORIES):
        raise ValueError("A source archive did not contain its repository license.")
    rules = merge(candidates, stats)
    stats["rules"] = len(rules)
    stats["executableRules"] = sum("executable" in rule for rule in rules)
    stats["versionMetadataRules"] = len(rules) - stats["executableRules"]
    output_directory.mkdir(parents=True, exist_ok=True)
    write_json(output_directory / "rules.json", rules)
    write_json(output_directory / "sources.json", {"sources": sources, "counts": dict(sorted(stats.items()))})
    notice = "\n\n".join(f"{REPOSITORIES[source]}\n{notices[source]}" for source in REPOSITORIES) + "\n"
    (output_directory / "THIRD-PARTY-NOTICES.txt").write_text(
        notice.replace("\r\n", "\n").replace("\r", "\n"), encoding="utf-8", newline="\n")
    return dict(sorted(stats.items()))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--sources", required=True, type=Path, help="Directory with the three tar.gz files and revisions.json")
    parser.add_argument("--output", required=True, type=Path, help="Project catalog directory")
    options = parser.parse_args()
    try:
        print(json.dumps(build_catalog(options.sources, options.output), indent=2))
    except (OSError, ValueError, tarfile.TarError) as error:
        parser.error(str(error))


if __name__ == "__main__":
    main()
