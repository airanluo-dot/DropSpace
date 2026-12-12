#!/usr/bin/env python3
"""Run one local DropLink review against the already built native Swift modules."""
import os
import platform
import shutil
import subprocess
import tempfile
from pathlib import Path


def main():
    if platform.system() != 'Darwin' or platform.machine() != 'arm64':
        raise SystemExit('The DropLink review requires an Apple Silicon Mac with the macOS 26 SDK.')
    root = Path(__file__).resolve().parents[1]
    products = Path(subprocess.check_output(
        ['swift', 'build', '--show-bin-path'], cwd=root, text=True).strip())
    objects = []
    for name in ('DropSpaceCore', 'DropSpaceInfrastructure', 'DropSpacePlatform', 'CSpectrumBuffer'):
        built = sorted((products / (name + '.build')).glob('*.o'))
        if not built:
            raise SystemExit('Build DropSpacePlatform with macos/scripts/check-native.sh before this review.')
        objects.extend(built)

    sdk = subprocess.check_output(['xcrun', '--sdk', 'macosx', '--show-sdk-path'], text=True).strip()
    with tempfile.TemporaryDirectory(prefix='DropSpaceLink-') as directory:
        profile = Path(directory).resolve()
        executable = profile / 'ReviewDropLink'
        for bundle in products.glob('*_DropSpaceCore.bundle'):
            shutil.copytree(bundle, profile / bundle.name)
        subprocess.run([
            'xcrun', 'swiftc', '-swift-version', '6', '-strict-concurrency=complete', '-parse-as-library',
            '-sdk', sdk, '-target', 'arm64-apple-macosx26.0',
            '-I', products / 'Modules', '-I', 'Sources/CSQLite', '-I', 'Sources/CZlib',
            '-Xcc', f'-fmodule-map-file={products}/CSpectrumBuffer.build/module.modulemap',
            '-I', 'Sources/CSpectrumBuffer/include', 'scripts/ReviewDropLink.swift', *objects,
            '-lsqlite3', '-lz', '-o', executable,
        ], cwd=root, check=True)
        subprocess.run(['/usr/bin/codesign', '-s', '-', '--force', '--timestamp=none', executable], check=True)
        # No app settings, user data directory, proxy settings or service URL
        # enter the child. The two HTTPS listeners bind only to 127.0.0.1.
        env = {'HOME': str(profile), 'TMPDIR': str(profile) + os.sep, 'PATH': '/usr/bin:/bin',
               'LANG': 'en_US.UTF-8', 'NO_PROXY': '127.0.0.1'}
        subprocess.run([executable], cwd=profile, env=env, check=True, timeout=60)


if __name__ == '__main__':
    main()
