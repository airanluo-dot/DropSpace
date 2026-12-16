from pathlib import Path
import json,hashlib,subprocess
from contract import COMPONENT_TAG as tag, MANIFEST, COMPONENT_DESCRIPTOR
folder=Path('cuda')
def inventory():
    release=json.loads(subprocess.check_output(['gh','api','repos/airanluo-dot/DropSpace/releases/485288947']))
    assert release['draft'] and release['prerelease'] and release['tag_name']==tag and release['target_commitish']=='2e259915e9c5f5726eb20a1d0fe3a852f1b9fd2f'
    return {i['name']:i for i in release['assets']}
d=json.loads((folder/COMPONENT_DESCRIPTOR).read_bytes())
expected={d[k]['name']:d[k]['sha256'] for k in ('download','worker','libraries','manifest')}
expected[COMPONENT_DESCRIPTOR]=hashlib.sha256((folder/COMPONENT_DESCRIPTOR).read_bytes()).hexdigest()
assert set(expected)=={f.name for f in folder.iterdir()} and len(expected)==5
for name,sha in expected.items():
    path=folder/name
    with path.open('rb') as f:assert hashlib.file_digest(f,'sha256').hexdigest()==sha
    if name not in inventory():subprocess.run(['gh','release','upload',tag,str(path)],check=True)
    asset=inventory()[name]
    assert asset['state']=='uploaded' and asset['size']==path.stat().st_size and asset['digest']=='sha256:'+sha
    print('Verified staged asset',name,sha,flush=True)
assert set(inventory())==set(expected)
