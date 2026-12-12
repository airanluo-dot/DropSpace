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
subprocess.run(['/usr/bin/codesign', '-s', '-', '--force', '--timestamp=none', app], check=True)
review = root / 'build/window-review'
review.mkdir(exist_ok=True)
with tempfile.TemporaryDirectory(prefix='DropSpaceReview-') as isolated:
    profile = Path(isolated)
    (profile / 'settings.json').write_text(json.dumps({
        'privacyChoicesCompleted': True, 'clipboardPaused': True, 'language': 'zh-CN',
        'startAtLogin': False, 'autoCheckForUpdates': False, 'showFileRelaySettingsPage': True,
        'islandAppearance': {'resident': True, 'avoidNativeIsland': False, 'idleContent': 'clock'},
        'overlayMotion': 'reduced', 'automaticDownloadConnections': True,
        'islandActivity': {'useMediaSourceAllowList': True, 'allowedMediaSourceAppIDs': []},
        'lyrics': {'localOnly': True, 'aiTranslationEnabled': False},
    }))
    env = dict(os.environ, DROPSPACE_DATA_DIRECTORY=isolated, DROPSPACE_WINDOW_OUTPUT=str(review),
               DROPSPACE_VALIDATION_PASTEBOARD='DropSpace.Validation.' + uuid.uuid4().hex)
    subprocess.run([contents / 'MacOS/DropSpace'], env=env, check=True, timeout=120)
    if not (review / 'result.txt').exists():
        raise SystemExit('Review did not complete.')
    result = (review / 'result.txt').read_text().strip()
    print(result)
    if not result.startswith('OK '):
        raise SystemExit('Native window review needs attention.')
