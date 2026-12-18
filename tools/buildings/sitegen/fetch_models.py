"""Install only the pinned model components needed by the LC-39A generators."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import os
from pathlib import Path
import shutil
import time

import requests


def download(root, item):
    file = root / item['path']
    file.parent.mkdir(parents=True, exist_ok=True)
    url = 'https://huggingface.co/{repo}/resolve/{revision}/{name}'.format(**item)
    part = file.with_suffix(file.suffix + '.part')
    for n in range(6):
        try:
            if not file.exists():
                offset = part.stat().st_size if part.exists() else 0
                if offset < item['size']:
                    headers = {'Range': f'bytes={offset}-'} if offset else {}
                    with requests.get(url, stream=True, headers=headers, timeout=(15, 120)) as response:
                        if response.status_code not in (200, 206):
                            raise RuntimeError(f'HTTP {response.status_code}')
                        if response.status_code == 206 and not response.headers['Content-Range'].startswith(f'bytes {offset}-'):
                            raise RuntimeError('Unexpected byte range')
                        with part.open('ab' if response.status_code == 206 else 'wb') as out:
                            for data in response.iter_content(2**20):
                                out.write(data)
            test = file if file.exists() else part
            if test.stat().st_size != item['size']:
                raise RuntimeError('Incomplete download')
            digest = (hashlib.sha256() if item['sha256'] else
                      hashlib.sha1(('blob %d' % item['size']).encode() + bytes([0])))
            with test.open('rb') as stream:
                while block := stream.read(2**22):
                    digest.update(block)
            if digest.hexdigest() != (item['sha256'] or item['blob']):
                raise ValueError(f'Hash mismatch for {test}')
            if test == part:
                part.rename(file)
            print('Verified', file, flush=True)
            return
        except (requests.RequestException, RuntimeError) as exc:
            print('Retry', file, type(exc).__name__, flush=True)
            time.sleep(2+n*3)
    raise RuntimeError(item['path'])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, default=Path(os.environ.get('EARTHSTREAM_DATA') or 'D:/KSAData')/'sitegen',
                        help='where the models go (default <EARTHSTREAM_DATA or D:/KSAData>/sitegen)')
    parser.add_argument('--model', choices=['sdxl', 'klein', 'both'], default='both')
    args = parser.parse_args()
    args.root.mkdir(exist_ok=True, parents=True)
    for model, folder in [('sdxl', 'fullplate'), ('klein', 'klein4b')]:
        if args.model not in (model, 'both'):
            continue
        dest = args.root / folder
        manifest = Path(__file__).with_name(folder+'.json')
        items = json.loads(manifest.read_bytes())
        need = sum(i['size'] for i in items if not (dest/i['path']).exists())
        if shutil.disk_usage(args.root).free < need + 2**30:
            raise RuntimeError(f'Insufficient space on {args.root.drive}')
        with ThreadPoolExecutor(4) as pool:
            list(pool.map(lambda item: download(dest, item), sorted(items, key=lambda i: -i['size'])))
        shutil.copyfile(manifest, dest/'manifest.json')


if __name__ == '__main__':
    main()
