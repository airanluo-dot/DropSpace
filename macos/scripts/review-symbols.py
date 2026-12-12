#!/usr/bin/env python3
"""Check SF Symbols in native controls and their string mappings on this Mac.

--list only prints the source inventory. Artwork, file thumbnails, application
identities, QR codes and keyboard shortcut text are not system symbol names.
"""
import argparse
from collections import defaultdict
from pathlib import Path
import re
import subprocess

ROOT = Path(__file__).resolve().parents[1]
APPKIT = """
import AppKit
for name in CommandLine.arguments.dropFirst() {
    if NSImage(systemSymbolName: name, accessibilityDescription: nil) == nil { print(name) }
}
"""


def scan(file, symbols, unresolved):
    text = file.read_text(encoding="utf-8")
    text = re.sub(r'(?s:/\*.*?\*/)|(?m:^[ \t]*//.*)', lambda m: "\n" * m[0].count("\n"), text)

    def site(offset):
        return f"{file.relative_to(ROOT)}:{text.count(chr(10), 0, offset) + 1}"

    # SwiftUI Image, Button, Label, Toggle, Menu and AppKit NSImage use these
    # labels. Include named helper arguments and local symbol assignments.
    starts = [r'\bsystem(?:Image|Name|SymbolName)\s*:',
              r'\b(?:icon|symbol)\s*:\s*(?=")', r'\bsymbol\s*=(?!=)\s*(?!\s*switch\b)']
    # Derive positional slots per file: several unrelated action(...) helpers
    # pass a symbol after one or two other arguments, including navigation.
    for method, args in re.findall(r'\bfunc\s+(\w+)\(([^)]*?)_\s+(?:symbol|icon)\s*:\s*String', text):
        starts.append(rf'\b{method}\(\s*(?:[^,()\n]+,\s*){{{args.count(",")}}}(?!\s*_\s)')
    for call in re.finditer(r'(?:' + '|'.join(starts) + r')\s*([^,\n)};]+)', text):
        value = call[1].strip()
        # Only collect result arms. The conditions also contain strings such
        # as module types and page names that are not symbol identifiers.
        for arm in re.split(r'\s+[?:]\s+', value):
            if re.fullmatch(r'"[^"]*"', arm):
                symbols[arm[1:-1]].add(site(call.start(1)))
        if '"' not in value and not re.fullmatch(r'(?:\w+\.)*(?:symbol|icon|deviceSymbol|batteryIcon)', value):
            unresolved.add(f"{site(call.start(1))} {value}")

    # Computed symbol properties and local switch expressions, including
    # cases with string keys. Battery icons interpolate the five charge levels.
    blocks = r'\b(?:var\s+\w*(?:[Ss]ymbol|Icon)\s*:\s*String\s*\{|let\s+symbol\s*=)\s*switch\s+\w+\s*\{([^}]*)\}'
    for block in re.finditer(blocks, text):
        for result in re.finditer(r':\s*(?:return\s+)?"([^"]+)"', block[1]):
            symbols[result[1]].add(site(block.start(1) + result.start(1)))
    for battery in re.finditer(r'"battery\.\\\(fraction \* 25\)percent"', text):
        for level in range(0, 101, 25):
            symbols[f"battery.{level}percent"].add(site(battery.start()))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--list", action="store_true", help="Skip AppKit and list the source inventory")
    args = parser.parse_args()
    symbols, unresolved = defaultdict(set), set()
    for folder in ("App", "Sources/DropSpacePlatform"):
        for file in (ROOT / folder).rglob("*.swift"):
            scan(file, symbols, unresolved)
    names = sorted(symbols)
    if not names:
        raise SystemExit("No system symbols found")
    failures = [] if args.list else subprocess.check_output(
        ["xcrun", "swift", "-", *names], input=APPKIT, text=True).splitlines()
    for name in names if args.list else failures:
        print(f"{name}  {', '.join(sorted(symbols[name]))}")
    for item in sorted(unresolved):
        print("Unresolved symbol expression at", item)
    status = "static inventory only" if args.list else f"{len(failures)} unavailable in AppKit"
    print(f"{len(names)} SF Symbols, {sum(map(len, symbols.values()))} source entries, {len(unresolved)} unresolved, {status}")
    return int(bool(failures or unresolved))


if __name__ == "__main__":
    raise SystemExit(main())
