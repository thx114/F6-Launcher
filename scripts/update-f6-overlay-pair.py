"""Replace the verified DLL/ASI pair in an existing four-game offline overlay."""

import argparse
import hashlib
import json
from pathlib import Path
import re
import shutil
import tempfile
import zipfile


BUILD = 'OptiScaler/F6/v5.3/'
MANIFEST = 'filelist.json'
METADATA = BUILD + 'build.json'
PAIR = ('OptiScaler.dll', 'F6Mod.asi')


def encode_json(value):
    return (json.dumps(value, ensure_ascii=False, indent=2) + '\n').encode()


def hash_file(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def artifacts(receipt):
    commit = receipt['Commit']
    if receipt['Status'] != 'BUILT_NOT_DEPLOYED' or not re.fullmatch('[a-f0-9]{40}', commit):
        raise ValueError('Expected a standard Release build receipt')
    candidate = Path(receipt['Candidate']).resolve(strict=True)
    if candidate.name != 'Candidate-' + commit[:8]:
        raise ValueError('Candidate directory does not match the commit')
    result = {}
    for artifact in receipt['Artifacts']:
        path = Path(artifact['Path']).resolve(strict=True)
        if path.parent != candidate or path.name not in PAIR or path.name in result:
            raise ValueError(f'Unexpected candidate artifact: {path}')
        size = artifact['Bytes']
        digest = artifact['SHA256'].lower()
        if path.stat().st_size != size or hash_file(path) != digest:
            raise ValueError(f'Candidate artifact differs from build receipt: {path}')
        result[path.name] = (path, {'size': size, 'sha256': digest})
    if set(result) != set(PAIR):
        raise ValueError('Both artifacts from the same candidate build are required')
    return result


def verify_members(archive, rows, manifest):
    with zipfile.ZipFile(archive) as result:
        names = result.namelist()
        if len({name.casefold() for name in names}) != len(names) or set(names) != rows.keys() | {MANIFEST}:
            raise ValueError('ZIP members differ from the manifest')
        if json.loads(result.read(MANIFEST)) != manifest:
            raise ValueError('ZIP manifest differs from the expected manifest')
        for name, row in rows.items():
            with result.open(name) as stream:
                if (result.getinfo(name).file_size != row['size']
                        or hashlib.file_digest(stream, 'sha256').hexdigest() != row['sha256'].lower()):
                    raise ValueError(f'ZIP member differs from the manifest: {name}')
        return len(names)


def update(archive, old_hash, receipt, release_version=None):
    archive = archive.resolve(strict=True)
    if hash_file(archive) != old_hash:
        raise ValueError('Existing ZIP SHA-256 does not match the expected source')
    if release_version is not None and not re.fullmatch(r'v5\.3\.[1-9]\d*', release_version):
        raise ValueError('Release version must be a v5.3 patch; the existing build slot does not change')
    target = archive if release_version is None else archive.with_name(f'F6-{release_version}.zip')
    if target != archive and target.exists():
        raise FileExistsError(target)
    pair = artifacts(receipt)
    replacements = {BUILD + name: artifact for name, artifact in pair.items()}
    changed_entries = []
    with tempfile.NamedTemporaryFile(dir=archive.parent, prefix=archive.stem + '-', suffix='.partial', delete=False) as staging:
        staged = Path(staging.name)
    try:
        with zipfile.ZipFile(archive) as source:
            manifest = json.loads(source.read(MANIFEST))
            if (manifest.get('optiscaler') != {'sourceId': 'F6', 'version': 'v5.3', 'select': False}
                    or manifest.get('requiresF6ModAsi') is not True or len(manifest.get('gamePacks', [])) != 4):
                raise ValueError('Expected the original four-game offline overlay')
            if release_version is not None:
                manifest.update(name='F6 四游戏离线覆盖包', version=release_version)
            rows = {row['path']: row for row in manifest['files']}
            if len(rows) != len(manifest['files']) or set(source.namelist()) != rows.keys() | {MANIFEST}:
                raise ValueError('Existing ZIP members differ from the manifest')
            for name, (_, fingerprint) in replacements.items():
                if any(rows[name][key] != value for key, value in fingerprint.items()):
                    changed_entries.append(name)
                rows[name].update(fingerprint)
            metadata = json.loads(source.read(METADATA))
            metadata['assetName'] = target.name
            if release_version is not None:
                metadata['packageVersion'] = release_version
            metadata['main'].update(pair['OptiScaler.dll'][1])
            metadata['sourceCommit'] = receipt['Commit']
            metadata['f6Mod'] = pair['F6Mod.asi'][1]
            updated_metadata = encode_json(metadata)
            metadata_hash = hashlib.sha256(updated_metadata).hexdigest()
            if rows[METADATA]['sha256'] != metadata_hash:
                changed_entries.append(METADATA)
            rows[METADATA].update(size=len(updated_metadata), sha256=metadata_hash)

            with zipfile.ZipFile(staged, 'w', zipfile.ZIP_DEFLATED, compresslevel=2) as destination:
                for name in rows:
                    if name == METADATA:
                        destination.writestr(name, updated_metadata)
                    elif name in replacements:
                        destination.write(replacements[name][0], name)
                    else:
                        with source.open(name) as incoming, destination.open(name, 'w', force_zip64=True) as outgoing:
                            shutil.copyfileobj(incoming, outgoing, 1024 * 1024)
                destination.writestr(MANIFEST, encode_json(manifest))

        member_count = verify_members(staged, rows, manifest)
        new_hash = hash_file(staged)
        if hash_file(archive) != old_hash:
            raise ValueError('Existing ZIP changed while building the update')
        if target != archive and target.exists():
            raise FileExistsError(target)
        staged.replace(archive)
        if target != archive:
            archive.rename(target)
        return {'archive': str(target), 'sha256': new_hash, 'previousSha256': old_hash,
                'commit': receipt['Commit'], 'verifiedEntries': member_count,
                'packageVersion': metadata['packageVersion'], 'buildId': 'F6/v5.3',
                'changedEntries': changed_entries + [MANIFEST],
                'artifacts': {name: pair[name][1] for name in PAIR}}
    finally:
        staged.unlink(missing_ok=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('archive', type=Path)
    parser.add_argument('--base-sha256', required=True)
    parser.add_argument('--build-receipt', required=True, type=Path)
    parser.add_argument('--release-version')
    args = parser.parse_args()
    receipt = json.loads(args.build_receipt.read_text(encoding='utf-8-sig'))
    print(encode_json(update(args.archive, args.base_sha256.lower(), receipt, args.release_version)).decode(), end='')
