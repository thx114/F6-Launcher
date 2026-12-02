"""Publisher-only: make the single portable four-game overlay; no tooling is shipped to recipients."""

import argparse
import base64
import configparser
import hashlib
import json
from pathlib import Path
import re
import shutil
import urllib.request
import zipfile


BUILD = 'OptiScaler/F6/v5.3/'
BASE_HASH = 'bbed909c7ebef228dc7bf08cd62005d28e7e4a52abaeefbc9572b7590eb8ac12'
MFG = 'plugins/MFGUnlocker.asi'
MFG_HASH = 'a9b1c01727fa72763bef8f604e44ec165ce1c98272de00719572b766a11cf28f'
TEMPLATES = {
    'hk4e': ('GamePack/V4/hk4e', 'YS', '66dd39b4aca7c3501e71ede576257047c05e7db08ef09cde532c6d87f47b14c6'),
    'hkrpg': ('GamePack/hkrpg', 'SR', '165d6b1ac8ff24af8a4bae35ee8185a78281e132006c2e3e914697822b59e233'),
    'nap': ('GamePack/nap', None, '4b01f1c2b4e891bd0f84961b4aaa5784767823b4b263b2faf581c6a3e1178c5a'),
    'azur': ('GamePack/V4', 'AP', '5d885d0eb09f493c8bba91b55a5729232101242d80d509d6a2364a010221cc58')}
NOTICES = {'LICENSE': 'c17ab9cd33fe7ece2a9d49dc31ca7b0807d3a754', 'NOTICE.md': 'dd8ad2d3e2916942f91100f274cbfee9baa5f7e0',
           'source/native/proxy_generated/LICENSE-UAL.txt': '3f48ab3d3b25bd9023c54e7cda30242a3aa4f1ab',
           'source/native/third_party/imgui_backends/LICENSE-ImGui.txt': '00ae473abe62bf1c53b333613bd9e05aa72e2ca0',
           'source/native/third_party/minhook/LICENSE.txt': '74dea27229c05b53b095aa22b9ee7ee9f549e414',
           'source/native/xess/XEFG-PROGRAMS-NOTICE.txt': 'fb45bd7e5298c94fbb8dd15305d14dded5fd1c3d'}
SELECTOR = 'exe:AzurPromilia.exe'


def encode(obj):
    return (json.dumps(obj, ensure_ascii=False, indent=2) + '\n').encode()


def fingerprint(stream):
    return hashlib.file_digest(stream, 'sha256').hexdigest()


def notices(folder):
    result = {}
    for name, blob in NOTICES.items():
        path = folder / name
        if not path.is_file():
            path.parent.mkdir(parents=True, exist_ok=True)
            for attempt in range(3):
                try:
                    url = 'https://api.github.com/repos/dashdogy/MFG-Unlocker/git/blobs/' + blob
                    with urllib.request.urlopen(url, timeout=15) as response:
                        data = base64.b64decode(json.load(response)['content'])
                    break
                except OSError:
                    if attempt == 2:
                        raise
        else:
            data = path.read_bytes()
        if hashlib.sha1(b'blob %d\0' % len(data) + data).hexdigest() != blob:
            raise ValueError('Upstream notice differs: ' + name)
        if not path.exists():
            path.write_bytes(data)
        result[BUILD + 'Licenses/MFGUnlocker/' + name] = data
    result[BUILD + 'Licenses/MFGUnlocker/SOURCE.txt'] = b'https://github.com/dashdogy/MFG-Unlocker/releases/tag/v1.7.2\nMFGUnlocker.dll installed unchanged as plugins/MFGUnlocker.asi\nSHA256: ' + MFG_HASH.encode() + b'\n'
    return result


def make(args):
    with args.base.open('rb') as stream:
        if fingerprint(stream) != BASE_HASH:
            raise ValueError('Unexpected source payload')
    generated = notices(args.notices)
    generated[BUILD + MFG] = args.mfg.read_bytes()
    if hashlib.sha256(generated[BUILD + MFG]).hexdigest() != MFG_HASH:
        raise ValueError('Wrong ASI')
    with zipfile.ZipFile(args.base) as source:
        manifest = json.loads(source.read('filelist.json'))
        rows = {row['path']: row for row in manifest['files'] if not row['path'].startswith(BUILD + 'profiles/')}
        manifest.update(name='F6 v5.3 四游戏离线覆盖包', version='f6-v5.3-offline-four', bundledMfg='1.7.2', note='配套 Full；MFG 随包安装；蓝原按已定位的 AzurPromilia.exe 匹配。')
        azur, = [pack for pack in manifest['gamePacks'] if pack['path'] == 'GamePack/V4']
        old = azur['game']; azur['game'] = SELECTOR
        metadata = json.loads(source.read(BUILD + 'build.json'))
        metadata['assetName'] = args.output.name
        metadata['asi'] = ['F6Mod.asi', MFG]
        metadata['requiresLauncherCapabilities'] += ['recipient_game_selector', 'portable_mods']
        metadata['gameNr'][SELECTOR] = metadata['gameNr'].pop(old)
        generated[BUILD + 'build.json'] = encode(metadata)
        main = source.read(BUILD + 'OptiScaler.ini')
        main, count = re.subn(rb'(?im)^(\s*Path\s*=)[^\r\n]*[\\/]F6[\\/]v5\.3[\\/]plugins[ \t]*\r?$', rb'\1 auto\r', main)
        if count != 1:
            raise ValueError('Cannot normalize the main INI')
        generated[BUILD + 'OptiScaler.ini'] = main
        for game, (root, rocket, expected) in TEMPLATES.items():
            original = (args.templates / (game + '.ini')).read_bytes()
            if hashlib.sha256(original).hexdigest() != expected:
                raise ValueError('Wrong config: ' + game)
            text = original.decode('utf-8-sig')
            prefix = '${ROCKET}/backing/Mods/' + rocket if rocket else '${ZZZ_MODS}'
            text = text.replace(prefix + '/.', '${F6_MODS}').replace(prefix, '${F6_MODS}')
            if rocket:
                text = text.replace('${ROCKET}/backing/Config/' + rocket + '/d3dx.ini', '${F6_CORE}')
            if game != 'azur':
                text += '\r\n[F6MI]\r\nSource=' + ('XXMI' if not rocket else 'Rocket') + '\r\nModsRoot=${F6_MODS}\r\n'
            ini = configparser.ConfigParser(interpolation=None); ini.read_string(text)
            if any(re.search(r'\$\{(?:ROCKET|ZZZ_MODS)\}|[a-zA-Z]:[\\/]|^\\\\', value) for section in ini.sections() for value in ini[section].values()):
                raise ValueError('Machine path in ' + game)
            generated[root + '/F6-v5.3-' + game + '.ini'] = text.encode('utf-8-sig' if original.startswith(b'\xef\xbb\xbf') else 'utf-8')
            auto = json.loads(source.read(root + '/auto.json'))
            steps = auto['actions'][0]['steps']; step = steps[1]
            if step['action'] != 'import_opt_config_with_asi' or step['asi_file'] != MFG:
                raise ValueError('ASI binding contract differs')
            step['portable_mods'] = True
            generated[root + '/auto.json'] = encode(auto)
        for name in rows:
            if name.endswith('README-F6-v5.3.md'):
                generated[name] = '使用配套 F6 Launcher Full，定位游戏，拖入本 ZIP 并确认应用。MFG v1.7.2 已包含，无需联网、脚本或单独插件。原神和蓝原 V4、崩铁和绝区零 SF。个人 MOD 不在包内。\n'.encode()
        args.output.parent.mkdir(parents=True, exist_ok=True)
        if args.output.exists():
            raise FileExistsError(args.output)
        part = args.output.with_suffix('.partial')
        target = zipfile.ZipFile(part, 'x', zipfile.ZIP_DEFLATED, compresslevel=2)
        try:
            with target as out:
                for name in rows:
                    if name not in generated:
                        with source.open(name) as incoming, out.open(name, 'w', force_zip64=True) as outgoing:
                            shutil.copyfileobj(incoming, outgoing, 1024 * 1024)
                for name, data in generated.items():
                    out.writestr(name, data)
                    rows[name] = {'path': name, 'size': len(data), 'sha256': hashlib.sha256(data).hexdigest()}
                manifest['files'] = list(rows.values())
                out.writestr('filelist.json', encode(manifest))
            with zipfile.ZipFile(part) as check:
                names = check.namelist()
                if len(set(n.casefold() for n in names)) != len(names) or set(names) != set(rows) | {'filelist.json'} or any(old in n for n in names):
                    raise ValueError('Unexpected final ZIP member')
                for name, row in rows.items():
                    with check.open(name) as stream:
                        if check.getinfo(name).file_size != row['size'] or fingerprint(stream) != row['sha256']:
                            raise ValueError('Final member differs: ' + name)
            part.rename(args.output)
        finally:
            part.unlink(missing_ok=True)
    with args.output.open('rb') as stream:
        print(f'{fingerprint(stream)}  {args.output} ({len(names)} verified entries)')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    for field in ('base', 'templates', 'mfg', 'notices', 'output'):
        parser.add_argument('--' + field, required=True, type=Path)
    make(parser.parse_args())
