"""Compare public Minecraft client launch metadata with the bundled signatures."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass
from io import BytesIO
import json
import os
from pathlib import Path
import re
import sys
from urllib.error import HTTPError, URLError
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener
from xml.etree import ElementTree
from zipfile import BadZipFile, ZipFile


ALLOWED_HOSTS = {
    "piston-meta.mojang.com", "meta.fabricmc.net", "meta.quiltmc.org",
    "files.minecraftforge.net", "maven.minecraftforge.net", "maven.neoforged.net",
    "raw.githubusercontent.com",
}
MOJANG_MANIFEST = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json"
FORGE_PROMOTIONS = "https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json"
FORGE_MAVEN = "https://maven.minecraftforge.net/net/minecraftforge/forge"
NEOFORGE_MAVEN = "https://maven.neoforged.net/releases/net/neoforged/neoforge"
PRISM_SOURCE = ("https://raw.githubusercontent.com/PrismLauncher/PrismLauncher/develop/"
                "launcher/minecraft/launch/LauncherPartLaunch.cpp")
MULTIMC_SOURCE = ("https://raw.githubusercontent.com/MultiMC/Launcher/develop/"
                  "launcher/minecraft/launch/LauncherPartLaunch.cpp")
MAX_RESPONSE = 24 * 1024 * 1024
MAX_PROFILE = 1024 * 1024


def check_url(url):
    uri = urlsplit(url)
    if uri.scheme != "https" or uri.netloc not in ALLOWED_HOSTS:
        raise ValueError("unexpected upstream host")


class UpstreamRedirect(HTTPRedirectHandler):
    def redirect_request(self, request, fp, code, message, headers, new_url):
        check_url(new_url)
        return super().redirect_request(request, fp, code, message, headers, new_url)


def fetch(url, limit=MAX_PROFILE):
    check_url(url)
    request = Request(url, headers={"User-Agent": "WindowsAppClassifier-MinecraftMetadataWatch/1.0"})
    with build_opener(UpstreamRedirect()).open(request, timeout=15) as response:
        data = response.read(limit + 1)
    if len(data) > limit:
        raise ValueError("response exceeds the size limit")
    return data


def get_json(url):
    return json.loads(fetch(url, 4 * MAX_PROFILE))


def token(value):
    if not isinstance(value, str) or not re.fullmatch(r"[a-zA-Z0-9_.$+-]{1,140}", value):
        raise ValueError("unexpected upstream identifier")
    return value


def numbers(version):
    return tuple(map(int, version.split(".")))


@dataclass(frozen=True)
class Observation:
    version: str
    main_class: str
    args: tuple[str, ...] = ()


def profile(version, document):
    args = document.get("arguments", {}).get("game", [])
    if not isinstance(args, list):
        raise ValueError("invalid version profile arguments")
    return Observation(token(version), token(document["mainClass"]),
                       tuple(item for item in args if isinstance(item, str)))


def mojang():
    manifest = get_json(MOJANG_MANIFEST)
    for channel in ("release", "snapshot"):
        version = manifest["latest"][channel]
        entry = next(item for item in manifest["versions"] if item["id"] == version)
        yield profile(version, get_json(entry["url"]))


def loader_profiles(base):
    game = token(next(row["version"] for row in get_json(base + "/game") if row["stable"]))
    candidates = get_json(base + "/loader/" + game)
    loader = next((row["loader"]["version"] for row in candidates
                   if row["loader"].get("stable") or
                   re.fullmatch(r"\d+(?:\.\d+)+", row["loader"]["version"])), None)
    if loader is None:
        raise ValueError("no release loader for the newest supported game")
    version = token(loader)
    yield profile(game + "+" + version, get_json(f"{base}/loader/{game}/{version}/profile/json"))


def installer_profile(base, artifact, version):
    version = token(version)
    data = fetch(f"{base}/{version}/{artifact}-{version}-installer.jar", MAX_RESPONSE)
    with ZipFile(BytesIO(data)) as archive:
        entry = archive.getinfo("version.json")
        if entry.file_size > MAX_PROFILE:
            raise ValueError("installer profile exceeds the size limit")
        return profile(version, json.loads(archive.read(entry)))


def forge():
    promotions = get_json(FORGE_PROMOTIONS)["promos"]
    game = max((key[:-7] for key in promotions if re.fullmatch(r"\d+(?:\.\d+)+-latest", key)), key=numbers)
    yield installer_profile(FORGE_MAVEN, "forge", game + "-" + token(promotions[game + "-latest"]))


def neoforge():
    versioning = ElementTree.fromstring(fetch(NEOFORGE_MAVEN + "/maven-metadata.xml")).find("versioning")
    release = token(versioning.findtext("release"))
    latest = max((entry.text for entry in versioning.findall("versions/version")
                  if entry.text and re.fullmatch(r"\d+(?:\.\d+)+", entry.text)), key=numbers)
    for version in dict.fromkeys((latest, release)):
        yield installer_profile(NEOFORGE_MAVEN, "neoforge", version)


def launcher_source(url):
    code = fetch(url).decode("utf-8")
    main_classes = set(re.findall(r'(?m)^\s*args\s*<<\s*"([a-zA-Z0-9_.$]+)"\s*;', code))
    entry_points = sorted(value for value in main_classes if "." in value)
    if len(entry_points) != 1:
        raise ValueError("launcher source no longer exposes a single entry point")
    yield Observation("develop", token(entry_points[0]))


PROVIDERS = {
    "mojang": mojang,
    "forge": forge,
    "neoforge": neoforge,
    "fabric": lambda: loader_profiles("https://meta.fabricmc.net/v2/versions"),
    "quilt": lambda: loader_profiles("https://meta.quiltmc.org/v3/versions"),
    "prism": lambda: launcher_source(PRISM_SOURCE),
    "multimc": lambda: launcher_source(MULTIMC_SOURCE),
}


def option_values(args, flag):
    values = []
    for i, arg in enumerate(args):
        if arg == flag:
            values.append(args[i + 1] if i + 1 < len(args) else "")
        elif arg.startswith(flag + "="):
            values.append(arg[len(flag) + 1:])
    return values


def covered(signatures, provider, observation):
    for rule in signatures:
        if provider not in rule["sources"] or observation.main_class not in rule["mainClasses"]:
            continue
        flag = rule.get("clientOption")
        if flag is None:
            return True
        values = option_values(observation.args, flag)
        return (bool(values) and (len(values) == 1 or rule.get("allowMultiple", False))
                and not (set(rule.get("rejectedValues", ())) & set(values))
                and bool(set(rule["clientValues"]) & set(values)))
    return False


def inspect_provider(entry, signatures):
    name, collect = entry
    lines = []
    healthy = True
    try:
        for observation in collect():
            matched = covered(signatures, name, observation)
            healthy &= matched
            mode = (option_values(observation.args, "--launchTarget") +
                    option_values(observation.args, "--tweakClass"))
            detail = observation.main_class
            if mode:
                detail += " / " + ", ".join(token(value) for value in mode)
            lines.append((name, observation.version, "Matched" if matched else "Review needed", detail))
        if not lines:
            raise ValueError("provider returned no client profiles")
    except (HTTPError, URLError, OSError, ValueError, KeyError, TypeError, AttributeError,
            BadZipFile, StopIteration, RuntimeError, ElementTree.ParseError) as error:
        healthy = False
        status = f"HTTP {error.code}" if isinstance(error, HTTPError) else type(error).__name__
        lines.append((name, "—", "Unavailable or schema changed", status))
    return healthy, lines


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--catalog", type=Path,
                        default=Path(__file__).resolve().parents[2] / "catalog/minecraft-java.json")
    options = parser.parse_args()
    signatures = json.loads(options.catalog.read_text(encoding="utf-8"))["signatures"]
    if {source for rule in signatures for source in rule["sources"]} != PROVIDERS.keys():
        raise SystemExit("Minecraft launch signatures and monitored providers do not match.")

    with ThreadPoolExecutor(max_workers=4) as executor:
        results = list(executor.map(lambda source: inspect_provider(source, signatures), PROVIDERS.items()))
    lines = ["## Minecraft Java upstream metadata", "",
             "| Source | Version or branch | Result | Client evidence |", "| --- | --- | --- | --- |"]
    for _, rows in results:
        for row in rows:
            lines.append("| " + " | ".join(row) + " |")
    report = "\n".join(lines) + "\n"
    print(report, end="")
    if summary := os.environ.get("GITHUB_STEP_SUMMARY"):
        with Path(summary).open("a", encoding="utf-8") as stream:
            stream.write(report)
    return 0 if all(healthy for healthy, _ in results) else 1


if __name__ == "__main__":
    sys.exit(main())
