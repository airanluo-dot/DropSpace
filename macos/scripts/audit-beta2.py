#!/usr/bin/env python3
"""Pin the complete production tree, settings surface and local command catalog.

Run from a checkout containing the Windows release tag. This reads the tagged
blobs rather than the working tree (which already includes new Mac notes).
"""
import argparse
import collections
import hashlib
import io
import json
from pathlib import Path
import re
import subprocess

repo = Path(__file__).resolve().parents[2]
mac = repo / 'macos'
output = mac / 'docs/beta2'
tag = 'v1.4.0-beta.1'
commit = '5bc2a79ebeb024bd0ddedbd14368f20086b1395b'
roots = ('src', 'modules', 'tools', 'share-worker', 'branding', 'identity', 'installer', 'localization')
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--check', action='store_true', help='Report drift without editing the inventory')
parser.add_argument('--sources-only', action='store_true', help='Skip the human-reviewed mapping')
args = parser.parse_args()


def git(*command, data=None):
    return subprocess.check_output(['git', '-C', str(repo), *command], input=data)


def save(name, value):
    text = json.dumps(value, indent=2, ensure_ascii=False) + '\n'
    path = output / name
    if args.check:
        if not path.is_file() or text != path.read_text(encoding='utf-8'):
            raise SystemExit(f'Stale inventory: {name}')
    else:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding='utf-8')


def inventory():
    if git('rev-parse', tag + '^{}').decode().strip() != commit:
        raise SystemExit('Windows release tag moved')
    files = []
    for row in git('ls-tree', '-rz', commit, '--', *roots).split(b'\0'):
        if not row:
            continue
        metadata, path = row.decode().split('\t', 1)
        _, kind, digest = metadata.split()
        if kind != 'blob':
            raise SystemExit('Unsupported source entry: ' + path)
        files.append((path, digest))
    packed = io.BytesIO(git('cat-file', '--batch', data=''.join(oid + '\n' for _, oid in files).encode()))
    table, source = [], {}
    for path, oid in files:
        actual, kind, size = packed.readline().decode().split()
        if (oid, 'blob') != (actual, kind):
            raise SystemExit('Unexpected Git object for ' + path)
        blob = packed.read(int(size))
        if packed.read(1) != b'\n':
            raise SystemExit('Truncated Git response')
        table.append(dict(path=path, bytes=len(blob), sha256=hashlib.sha256(blob).hexdigest()))
        if path.endswith('.cs'):
            source[path] = blob.decode('utf-8-sig')
    counts = collections.Counter(x['path'].split('/')[0] for x in table)
    print(len(table), 'tagged files', dict(counts))
    save('baseline-inventory.json', dict(tag=tag, baseline=commit, counts=counts, files=table))
    return source


def commands(source):
    declarations = {}
    pattern = re.compile(r'Add\("([a-z0-9_.]+)",\s*"(?:[^"\\]|\\.)*",\s*(true|false),\s*"([^"]*)"')
    for path, code in source.items():
        if path.endswith('AgentDomain.cs'):
            for name, mutation, arguments in pattern.findall(code):
                declarations[name] = (mutation, arguments)
    catalog = (mac / 'Sources/DropSpaceCore/AgentCatalog.swift').read_text()
    exposed = {name: (mutation, arguments) for name, arguments, mutation in re.findall(
        r'\.init\(\.\w+, "([a-z0-9_.]+)", "([^"]*)", (true|false),', catalog)}
    if not declarations or exposed != declarations:
        raise SystemExit('Command or parameter drift: ' + str(sorted(
            name for name in set(declarations) | set(exposed) if exposed.get(name) != declarations.get(name))))
    implementations = {}
    for path in sorted((mac / 'App').glob('Agent*.swift')):
        for name in re.findall(r'"([a-z0-9_]+\.[a-z0-9_.]+)"', path.read_text()):
            if name in declarations:
                implementations.setdefault(name, []).append(path.name)
    missing = declarations.keys() - implementations.keys()
    if missing:
        raise SystemExit('Review commands with no literal in native adapters: ' + str(sorted(missing)))
    print(len(exposed), 'matching command signatures and mutation flags, native adapter references located')


def settings(source):
    rows = {}
    for line in (output / 'SETTINGS.md').read_text().splitlines():
        if not re.match(r'^\|\s*\w+Settings\.\w+\s*\|', line):
            continue
        identity, mapping, status, detail = (cell.strip() for cell in line.split('|')[1:-1])
        if identity in rows or not all((mapping, status, detail)):
            raise SystemExit('Duplicate or incomplete row: ' + identity)
        rows[identity] = dict(macMapping=None if mapping == '—' else mapping, status=status, difference=detail)
    entries = []
    for filename in ('AppSettings.cs', 'NativeIslandSettings.cs', 'RecentItems.cs'):
        path = 'src/DropSpace.Core/Models/' + filename
        owner = ''
        lines = source[path].splitlines()
        for index, line in enumerate(lines):
            record = re.search(r'public sealed record (\w+)', line)
            if record:
                owner = record[1]
            member = re.search(r'public (.+?) (\w+) \{ get; init; \}', line)
            if not member or not owner.endswith('Settings'):
                continue
            key = owner + '.' + member[2]
            if key not in rows:
                raise SystemExit('Missing field mapping: ' + key)
            entries.append(dict(id=key, source=path, line=index+1, type=member[1],
                                ignored='JsonIgnore' in lines[index-1], **rows.pop(key)))
    if rows:
        raise SystemExit('Unknown settings fields: ' + str(sorted(rows)))
    save('settings-inventory.json', dict(tag=tag, baseline=commit, fields=entries))
    print(len(entries), 'mapped settings', dict(collections.Counter(x['status'] for x in entries)))


sources = inventory()
commands(sources)
if not args.sources_only:
    settings(sources)
