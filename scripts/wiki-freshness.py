#!/usr/bin/env python3
"""Which pages of docs/wiki may be out of date?

scripts/wiki-freshness/sources.json says what each page describes: the feature documents and the
code that hold its facts. This script compares two git refs and lists the pages whose sources
changed between them, with the commits to look at. It judges nothing: a person or an AI agent reads
the commits and corrects the page, or finds that nothing has to change.

Run it before a release, from the tag of the previous one:

  python3 scripts/wiki-freshness.py --since server-v3.46.0

Pages written by scripts/wiki-reference.py are not listed: regenerate them.

  python3 scripts/wiki-freshness.py --check

only checks the map: every page is in it, and every path in it exists. Exit code 1 if not.
"""
import argparse
import json
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
WIKI = ROOT / "docs" / "wiki"
SOURCES = ROOT / "scripts" / "wiki-freshness" / "sources.json"
GENERATOR = ROOT / "scripts" / "wiki-reference.py"


def git(*args):
    run = subprocess.run(["git", "-C", str(ROOT), *args], capture_output=True, text=True, encoding="utf-8")
    if run.returncode:
        sys.exit(f"git {' '.join(args)}: {run.stderr.strip()}")
    return run.stdout


def load_map():
    groups = json.loads(SOURCES.read_text(encoding="utf-8"))
    return {page: paths for group in groups.values() if isinstance(group, dict) for page, paths in group.items()}


def generated_pages():
    """The pages wiki-reference.py writes, read from its own list."""
    return set(re.findall(r'"(Reference-[A-Za-z-]+)\.md": page_', GENERATOR.read_text(encoding="utf-8")))


def check(pages, ref):
    problems = []
    generated = generated_pages()
    existing = {p.stem for p in WIKI.glob("*.md") if not p.stem.startswith("_")}
    for page in sorted(existing - generated - pages.keys()):
        problems.append(f"{page}: not in the map, add what it describes")
    for page in sorted(pages.keys() - existing):
        problems.append(f"{page}: in the map, but there is no such page")
    for page in sorted(pages.keys() & generated):
        problems.append(f"{page}: is generated, remove it from the map")
    for page in sorted(page for page, paths in pages.items() if not paths):
        problems.append(f"{page}: has no sources in the map, add what it describes")
    for path in sorted({path for paths in pages.values() for path in paths}):
        if not git("ls-tree", "--name-only", ref, "--", path).strip():
            users = ", ".join(sorted(page for page, paths in pages.items() if path in paths))
            problems.append(f"{path}: does not exist in {ref} (used by {users})")
    return problems


def main():
    # Commit subjects can hold characters a Windows console's code page cannot print.
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--since", help="The ref the wiki was last checked against, usually the previous release tag.")
    ap.add_argument("--to", default="HEAD", help="The ref to compare with. Default: HEAD.")
    ap.add_argument("--check", action="store_true", help="Only check that the map is complete.")
    args = ap.parse_args()
    if not args.check and not args.since:
        ap.error("pass --since <ref>, or --check")

    pages = load_map()
    problems = check(pages, args.to)
    if problems:
        print("scripts/wiki-freshness/sources.json needs an update:")
        for problem in problems:
            print(f"  {problem}")
    if args.check:
        if not problems:
            print(f"The map is complete: {len(pages)} pages, {len(generated_pages())} more are generated.")
        return 1 if problems else 0

    changed, fresh = [], []
    for page, paths in pages.items():
        if not paths:  # reported by check(); git log without a path would list every commit
            continue
        log = git("log", "--no-merges", "--format=%h %s", f"{args.since}..{args.to}", "--", *paths).splitlines()
        if not log:
            fresh.append(page)
            continue
        changed.append(page)
        print(f"\n{page}  ({len(log)} commits)")
        for line in log:
            print(f"  {line}")
    print(f"\n{len(changed)} pages to look at, {len(fresh)} unchanged: {', '.join(fresh) or 'none'}")
    print("Also run scripts/wiki-reference.py against the new server for the generated pages.")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
