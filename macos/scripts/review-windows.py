#!/usr/bin/env python3
"""Prepare an isolated, manually requested native review. Never ships in the product."""
import json
import os
import plistlib
import shutil
import subprocess
import tempfile
import uuid
from pathlib import Path

root = Path(__file__).resolve().parents[1]
app = root / 'build/Review.app'
contents = app / 'Contents'
resources = contents / 'Resources'
products = Path(subprocess.check_output(['swift', 'build', '--show-bin-path'], cwd=root, text=True).strip())
for bundle in products.glob('*_DropSpaceCore.bundle'):
    shutil.copytree(bundle, resources / bundle.name, dirs_exist_ok=True)
info = plistlib.loads((root / 'App/Info.plist').read_bytes())
info.update(CFBundleExecutable='DropSpace', CFBundleIdentifier='io.github.airanluo-dot.DropSpace.WindowReview',
            CFBundleName='DropSpace Window Review')
info.pop('NSServices', None)
info.pop('CFBundleDocumentTypes', None)
(contents / 'Info.plist').write_bytes(plistlib.dumps(info))
subprocess.run(['python3', root / 'scripts/embed-branding.py', '--app', app], check=True)
helper = contents / 'Helpers/DropSpaceAgentClient'
helper.parent.mkdir(exist_ok=True)
shutil.copy2(products / helper.name, helper)
subprocess.run(['/usr/bin/codesign', '-s', '-', '--force', '--timestamp=none', helper], check=True)
subprocess.run(['/usr/bin/codesign', '-s', '-', '--force', '--timestamp=none', app], check=True)
review = root / 'build/window-review'
review.mkdir(exist_ok=True)
with tempfile.TemporaryDirectory(prefix='DropSpaceReview-') as isolated:
    profile = Path(isolated).resolve()
    (profile / '南岸 - 海风来信.lrc').write_text(
        '[ti:海风来信]\n[ar:南岸]\n[al:夏至]\n'
        '[00:12.00]天色渐渐亮起\n[00:25.00]旧木船停靠在桥边\n'
        '[00:44.00]我们听见海面上的回声\n[00:57.00]云把影子寄往岸边\n'
        '[01:03.00]六月的海风穿过窗台\n[01:13.00]我们把星光收进口袋\n'
        '[01:21.00]翻开落着沙粒的信\n[01:31.00]写下下一次的归期\n'
        '[02:11.00]南方的港湾依然明亮\n[03:36.00]风声低下来\n', encoding='utf-8')
    (profile / 'settings.json').write_text('{"incomplete":')
    (profile / 'restored.json').write_text(json.dumps({
        'privacyChoicesCompleted': True, 'clipboardPaused': True, 'language': 'zh-CN',
        'startAtLogin': False, 'autoCheckForUpdates': False, 'showFileRelaySettingsPage': True,
        'theme': 'light',
        'islandAppearance': {'theme': 'light', 'resident': True, 'idleContent': 'clock'},
        'overlayMotion': 'reduced', 'automaticDownloadConnections': True,
        'islandActivity': {'useMediaSourceAllowList': True, 'allowedMediaSourceAppIDs': []},
        'lyrics': {'enabled': True, 'localOnly': True, 'localLrcDirectory': isolated, 'aiTranslationEnabled': False},
    }))
    env = dict(os.environ, DROPSPACE_DATA_DIRECTORY=str(profile), DROPSPACE_WINDOW_OUTPUT=str(review),
               DROPSPACE_REVIEW_AUDIO=str(root.parent / 'website/_source/src/assets/lyrics-demo.wav'),
               DROPSPACE_VALIDATION_PASTEBOARD='DropSpace.Validation.' + uuid.uuid4().hex)
    subprocess.run([contents / 'MacOS/DropSpace'], env=env, check=True, timeout=120)
    if not (review / 'result.txt').exists():
        raise SystemExit('Review did not complete.')
    result = (review / 'result.txt').read_text().strip()
    print(result)
    if not result.startswith('OK '):
        raise SystemExit('Native window review needs attention.')
