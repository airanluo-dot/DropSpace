// Offline resource check for the Windows build. Artwork review remains visual.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const app = path.join(root, 'src/DropSpace.App');
const read = file => fs.readFileSync(path.join(app, file), 'utf8').replaceAll('\r\n', '\n');
const catalog = 'Controls/SymbolPaths.cs';
const lines = read(catalog).split('\n');
const keys = new Set();
for (const [index, line] of lines.entries()) {
  const entry = line.match(/^\s*"([^"]+)" => "([^"]+)",$/);
  if (!entry) continue;
  const [, key, drawing] = entry;
  assert(!keys.has(key), `Duplicate symbol: ${key}`);
  keys.add(key);
  const sources = lines[index - 1].trim().replace(/^\/\/ /, '').split(' — ')[0].split(' + ');
  for (const source of sources) {
    assert.match(source, /^(?:2\.3\.1\/|5\.0\.5\/f7\/)[a-z0-9_]+$/, `${key}: document the Framework7 base`);
  }
  assert.match(drawing, /^M[MLQCZ0-9. -]+Z$/, `${key}: expected a closed, absolute outline`);
  for (const command of drawing.matchAll(/([MLQCZ])([.\d -]*)/g)) {
    const coords = command[2].trim().split(/ +/).filter(Boolean).map(Number);
    assert.equal(coords.length, {M:2, L:2, Q:4, C:6, Z:0}[command[1]], `${key}: invalid ${command[1]}`);
    // Quadratic control points can sit outside the ink bounds of rounded corners.
    assert(coords.every(Number.isFinite) && coords.slice(-2).every(n => n >= 0 && n <= 24), `${key}: coordinate outside the 24 DIP grid`);
  }
}
assert(keys.size && keys.size === lines.filter(l => l.includes('=> "')).length, 'Malformed symbol catalog entry');

const referenced = new Set();
for (const file of fs.readdirSync(app, {recursive:true})) {
  if (!/\.(cs|xaml)$/.test(file) || /^(obj|bin)[/\\]/.test(file) || file.replaceAll('\\','/') === catalog) continue;
  const source = read(file);
  const rule = `${file}: use DropSpaceSymbol with a Framework7 base`;
  assert.doesNotMatch(source, /\b(?:(?:FontIcon|SymbolIcon|BitmapIcon)(?:Source)?|PathIconSource|SymbolThemeFontFamily)\b/, rule);
  assert.doesNotMatch(source, /(?:\\u|&#x)(?:[Ee][0-9a-fA-F]|[Ff][0-8])[0-9a-fA-F]{2}|[\uE000-\uF8FF]/, rule);
  assert.doesNotMatch(source, /(?:<|new\s+)(?:[\w.]+[.:])?(?:PathIcon|ImageIcon)\b|\b(?:QueryIcon|Icon)\s*=\s*["'][A-Za-z]/, rule);
  // Validate literal assignments and collect references, including state variants.
  for (const [, key] of source.matchAll(/\bSymbolKey\s*=\s*"([^"{]+)"/g)) {
    assert(keys.has(key), `${file}: unknown symbol ${key}`);
  }
  for (const [, key] of source.matchAll(/"([a-z][a-z0-9.]+)"/g)) {
    if (keys.has(key)) referenced.add(key);
  }
}
// Existing Windows actions and widgets use the same semantic key as their Mac equivalents.
// A Mac-only action is not a requirement to add that action to Windows.
function compareKeys(windowsFile, windowsType, macFile, aliases = {}) {
  const mac = new Map([...read('../../macos/App/' + macFile).matchAll(/case \.(\w+): "([a-z][a-z0-9.]+)"/g)]
    .map(([, id, key]) => [id.toLowerCase(), key]));
  const entries = [...read(windowsFile).matchAll(/(\w+)\.(\w+) => "([a-z][a-z0-9.]+)"/g)]
    .filter(([, type]) => type === windowsType);
  assert(entries.length && mac.size, `Missing symbol map for ${windowsType}`);
  let matched = 0;
  for (const [, , id, key] of entries) {
    assert(keys.has(key), `${windowsType}.${id}: missing drawing for ${key}`);
    const counterpart = mac.get((aliases[id] ?? id).toLowerCase());
    if (!counterpart) continue; // A Windows-only action does not require a new Mac feature.
    matched++;
    assert.equal(key, counterpart, `${windowsType}.${id}: conflicting symbol keys`);
  }
  assert(matched, `No shared Mac and Windows symbols for ${windowsType}`);
  return matched;
}
const actions = compareKeys('ViewModels/QuickActionButtonViewModel.cs', 'ItemActionId', 'QuickActionLabels.swift', {
  CreateNearbyLink: 'nearbyLink', CreateSecureInternetLink: 'internetLink',
});
const widgets = compareKeys('Services/Widgets/NativeWidgetIcons.cs', 'NativeWidgetId', 'WidgetViews.swift');
for (const key of keys) assert(referenced.has(key), `Unreferenced Windows artwork: ${key}`);
assert(read('DropSpace.App.csproj').includes('Licenses\\framework7-icons-MIT.txt'));
assert(read('../../docs/licenses/framework7-icons-MIT.txt').includes('Copyright (c) 2016 Vladimir Kharlampidi'));
console.log(`Checked ${keys.size} Windows vector outlines, ${actions} actions, ${widgets} widgets, Framework7 source labels and bundled notice.`);
