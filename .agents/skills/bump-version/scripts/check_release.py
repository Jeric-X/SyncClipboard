"""Check the current bilingual release block from the SyncClipboard repository root."""

import argparse
import re
from pathlib import Path
from xml.etree import ElementTree


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def entries(text):
    return [line for line in text.splitlines() if line.lstrip().startswith("- ")]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("version", help="Target version, e.g. v3.4.0-beta1 or 3.4.0")
    target = parser.parse_args().version.removeprefix("v")
    props = ElementTree.parse("src/Directory.Build.props")
    prefix = props.findtext("./PropertyGroup/VersionPrefix")
    suffix = props.findtext("./PropertyGroup/VersionSuffix")
    require(re.fullmatch(r"\d+\.\d+\.\d+(?:\.\d)?", prefix or ""), "Invalid VersionPrefix")
    require(suffix is not None and re.fullmatch(r"(?:beta\d+)?", suffix), "Invalid VersionSuffix")
    version = prefix + ("-" + suffix if suffix else "")
    require(version == target, f"Expected {target}, got {version} in Directory.Build.props")

    notes = Path("Changes.md").read_text(encoding="utf-8")
    tag = "v" + version
    lines = notes.splitlines()
    require(lines and lines[0] == tag, f"Changes.md must start with {tag}")
    require(lines.count(tag) == 1, f"Duplicate release heading {tag}")

    # PreRelease.bat ends the release body at the first empty line.
    block, _, older = notes.partition("\n\n")
    require(not older or re.match(r"v\d+\.", older), "Unexpected blank line inside the release")
    require(not re.search(r"\nv\d+\.", block), "Missing blank line before the previous release")
    parts = block.split("\n---\n")
    require(len(parts) == 2, "Separate Chinese and English notes with a single --- line")
    zh, en = map(entries, parts)
    require(zh and len(zh) == len(en), f"Item counts differ or are empty: zh={len(zh)}, en={len(en)}")
    for index, (left, right) in enumerate(zip(zh, en), 1):
        refs = r"#\d+|by\s*@[\w-]+"
        require(not re.search(r"\bby\s*@(?![\w-])", left + "\n" + right), f"Missing author in item {index}")
        require(re.findall(refs, left) == re.findall(refs, right), f"Check references and authors in item {index}")
    print(f"{tag}: {len(zh)} items per language, references and credits match.")


if __name__ == "__main__":
    main()
