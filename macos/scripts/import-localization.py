#!/usr/bin/env python3
"""Build the Mac offline catalog, the Mac-only archive and shared brand gradients."""
import json
import re
import xml.etree.ElementTree as ET
from pathlib import Path

root = Path(__file__).resolve().parents[2]
source = root / 'src/DropSpace.App/Strings'
local = root / 'macos/localization'
resources = root / 'macos/Sources/DropSpaceCore/Resources'
languages = ['en-US', 'zh-CN', 'zh-TW', 'ja-JP', 'ko-KR', 'de-DE', 'fr-FR', 'es-ES', 'pt-BR', 'ru-RU']
catalog = {}


def save(name, data):
    (resources / name).write_text(json.dumps(data, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')


def load(file):
    return json.loads(file.read_text(encoding='utf-8'))


def add(key, values):
    if set(values) != set(languages) or any(not value.strip() for value in values.values()):
        raise ValueError(f'Incomplete translation: {key}')
    placeholders = {tuple(sorted(re.findall(r'\{\d+\}', value))) for value in values.values()}
    if len(placeholders) > 1:
        raise ValueError(f'Inconsistent placeholders: {key}')
    catalog[key] = {'localizations': {
        lang: {'stringUnit': {'state': 'translated', 'value': values[lang]}} for lang in languages}}


translated = {}
for lang in languages:
    for node in ET.parse(source / lang / 'Resources.resw').findall('data'):
        key, value = node.get('name'), node.findtext('value')
        if key == 'IslandAppearanceFollow':
            value = value.replace('Windows', 'macOS')
        translated.setdefault(key, {})[lang] = value
for key, values in translated.items():
    add(key, values)

# Keep platform wording explicit. Do not replace Windows in release descriptions.
for key, values in load(local / 'platform-overrides.json').items():
    if key not in translated:
        raise ValueError(f'Unknown override: {key}')
    add(key, values)
for file in [local / 'native-additions.json', *sorted(local.glob('beta2-*.json'))]:
    for key, values in load(file).items():
        if key in catalog or not key.startswith('Mac.'):
            raise ValueError(f'Invalid or duplicate key in {file.name}: {key}')
        add(key, values)

history = [item for item in load(root / 'localization/release-history.json') if item['tag'].startswith('macos-v')]
if not history or history[0]['tag'] != 'macos-' + (root / 'macos/RELEASE_VERSION').read_text().strip():
    raise ValueError('Missing release history for this Mac build')
for entry in history:
    if len({len(entry[lang]) for lang in ['en', 'zh-CN', 'zh-TW']}) != 1:
        raise ValueError(f'Unaligned highlights in {entry["tag"]}')
save('Localizable.xcstrings', {'sourceLanguage': 'en-US', 'strings': catalog, 'version': '1.0'})
save('release-history.json', history)
save('text-gradients.json', load(root / 'branding/text-gradients.json'))
print(f'Imported {len(translated)} Windows keys, {len(catalog) - len(translated)} Mac keys × '
      f'{len(languages)} languages and {len(history)} Mac releases.')
