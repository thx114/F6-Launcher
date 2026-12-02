"""Package the selected F6 ASI and FSR Bridge installation without changing it."""
from __future__ import annotations

import argparse
import configparser
import datetime as dt
import hashlib
import importlib.util
from io import StringIO
import json
import os
from pathlib import Path
import re
import stat
import zipfile

ROOT = Path(__file__).resolve().parents[1]
BRIDGE = 'Modules/genshin-fsr-bridge/'
GAMES = {
    'hk4e': ('原神', 'hk4e_cn'),
    'hkrpg': ('崩铁', 'hkrpg_bilibili'),
    'nap': ('绝区零', 'nap_cn'),
}
GENSHIN_NR_FILE = 'NR/nvngx_dlssnr.dll'
MFG_ASI_FILE = 'plugins/MFGUnlocker.asi'
F6_MOD_ASI_FILE = 'F6Mod.asi'
ASI_IMPORT_ACTION = 'import_opt_config_with_asi'
MIN_LAUNCHER_VERSION = '1.4.9.1'
BUNDLED_MI_MIN_LAUNCHER_VERSION = '1.5.0'
SPEC = importlib.util.spec_from_file_location('portable_opti_ini', Path(__file__).with_name('package-f5-v3.py'))
PORTABLE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(PORTABLE)


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def encode(value):
    return (json.dumps(value, ensure_ascii=False, indent=2) + '\n').encode('utf-8')


def check_path(path):
    for node in (path, *path.parents):
        if node.is_symlink() or getattr(node.lstat(), 'st_file_attributes', 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError('Refusing reparse point: ' + str(node))


def excluded(name):
    n = name.casefold()
    return (n in {'logs', 'log', 'ngx', 'cache', 'captures', 'current-output-captures', '__pycache__'}
            or n.startswith('.') or n.endswith(('.log', '.cache', '.dmp', '.bak', '.pending', '.zip', '.tmp'))
            or '.before' in n or 'backup' in n or 'profile-recovery' in n)


def files_under(root):
    check_path(root)
    selected, omitted = [], []
    for current, directories, names in os.walk(root, followlinks=False):
        for n in directories:
            check_path(Path(current) / n)
        for n in list(directories):
            if excluded(n):
                omitted.append(str((Path(current) / n).relative_to(root)) + '/')
        directories[:] = sorted(n for n in directories if not excluded(n))
        for n in sorted(names):
            p = Path(current) / n
            check_path(p)
            if excluded(n):
                omitted.append(p.relative_to(root).as_posix())
            else:
                selected.append(p)
    return sorted(selected), omitted


def read_ini(data):
    c = configparser.ConfigParser(interpolation=None, strict=True)
    c.read_string(data.decode('utf-8-sig'))
    return c


def release_file(relative, *, allow_mod_asi=False):
    if relative == F6_MOD_ASI_FILE:
        return allow_mod_asi
    parts = relative.casefold().split('/')
    path = Path(relative)
    return (not any(part in {'mods', 'test', 'tests', 'micore', 'configs'} or 'phoenix' in part
                    for part in parts)
            and path.stem.casefold() != 'f6mod' and path.suffix.casefold() != '.asi'
            and parts[0] != 'plugins')


def runtime_inputs(manifest_path):
    """Map ZIP runtime paths to explicitly pinned files without staging copies."""
    check_path(manifest_path)
    entries = json.loads(manifest_path.read_text(encoding='utf-8-sig'))['files']
    files, pins, seen = {}, {}, set()
    for relative, row in entries.items():
        parts = relative.split('/')
        if (any(not part or excluded(part) or part.endswith(('.', ' ')) or
                re.search(r'[<>:"\\|?*\x00-\x1f]', part) or Path(part).is_reserved() for part in parts)
                or relative.casefold() in seen or relative.casefold() == 'build.json'
                or not release_file(relative, allow_mod_asi=True)):
            raise ValueError('Invalid runtime payload path: ' + relative)
        path = Path(row['path'])
        if not path.is_absolute():
            raise ValueError('Expected an absolute runtime input path: ' + str(path))
        check_path(path)
        digest = row['sha256'].lower()
        if not re.fullmatch(r'[0-9a-f]{64}', digest) or not path.is_file() or sha(path) != digest:
            raise ValueError('Pinned runtime input missing or changed: ' + relative)
        files[relative] = path
        pins[str(path)] = {'size': path.stat().st_size, 'sha256': digest}
        seen.add(relative.casefold())
    if not {'OptiScaler.dll', F6_MOD_ASI_FILE} <= files.keys():
        raise ValueError('The runtime manifest requires OptiScaler.dll and F6Mod.asi')
    dll, asi = files['OptiScaler.dll'], files[F6_MOD_ASI_FILE]
    if dll.name != 'OptiScaler.dll' or asi.name != F6_MOD_ASI_FILE or dll.parent != asi.parent:
        raise ValueError('Select the DLL and ASI directly from the same build directory')
    return files, pins


GIMI_PORTABLE = {'enabled': 'false', 'ini': '', 'hostroot': '', 'component': '',
                 'libraries': '', 'namespaceroot': '', 'importroot': '', 'modsroot': '', 'scanroot': '',
                 'launchsource': '', 'launchscanroot': ''}


def load_mi_core(manifest_path, runtime_sha):
    check_path(manifest_path)
    manifest = json.loads(manifest_path.read_text(encoding='utf-8-sig'))
    if manifest['runtimeSha256'].lower() != runtime_sha.lower():
        raise ValueError('MI verification must identify the same OptiScaler DLL')
    pins = {}
    for importer in ('GIMI', 'SRMI', 'ZZMI'):
        game = manifest['games'][importer]
        if not game['source'] or game['nativePackageVerified'] is not True:
            raise ValueError(importer + ' core needs a pinned source and a passed native package probe')
        for relative, digest in game['files'].items():
            parts = relative.split('/')
            if any(not part or part.startswith('.') or part.lower() in ('mods', 'test', 'tests', 'examples') or
                   re.search(r'[<>:"\\|?*\x00-\x1f]', part) for part in parts):
                raise ValueError('Invalid MI core path: ' + relative)
            if relative not in ('d3dx.ini', 'LICENSE', 'NOTICE.md') and (parts[0] != 'Core' or len(parts) < 2):
                raise ValueError('Only MI runtime core files can be packaged: ' + relative)
            if Path(relative).suffix.lower() in ('.dll', '.exe', '.asi', '.zip') or 'phoenix' in relative.lower():
                raise ValueError('External loader or test Mod in MI core: ' + relative)
            source = manifest_path.parent / importer / relative
            check_path(source)
            if sha(source) != digest.lower():
                raise ValueError('MI core changed: ' + str(source))
            pins[f'{importer}/{relative}'] = source
        for relative in ('d3dx.ini', 'LICENSE'):
            if f'{importer}/{relative}' not in pins:
                raise ValueError('Missing MI core payload: ' + importer + '/' + relative)
        # F6's native ZZMI loads the host INI directly. Its executable core is
        # in OptiScaler.dll and F6Mod.asi, with no external Core include tree.
        if importer != 'ZZMI' and not any(path.startswith(f'{importer}/Core/') and path.endswith('.ini') for path in pins):
            raise ValueError('Missing MI core declarations: ' + importer)
    return pins


def v53_ini(data, source):
    config = read_ini(data)
    for section in ('GIMI', 'F6MI', 'Plugins', 'HoYoShade'):
        if not config.has_section(section):
            config.add_section(section)
    config['GIMI'].update(GIMI_PORTABLE)
    config['F6MI'].update({'BundledCore': 'true', 'Source': '', 'ModsRoot': ''})
    config['Plugins']['LoadAsiPlugins'] = 'false'
    config['HoYoShade']['RocketMode'] = 'false'
    output = StringIO()
    config.write(output, space_around_delimiters=False)
    return portable(output.getvalue().encode('utf-8'), source)


def has_local_gimi(c):
    return c.has_section('GIMI') and any(
        re.match(r'^[A-Za-z]:[\\/]|^\\\\', c.get('GIMI', key, fallback=''))
        for key in ('ini', 'hostroot', 'libraries', 'namespaceroot', 'importroot'))


def portable(data, source, *, require_asi=False):
    before = read_ini(data)
    local_gimi = has_local_gimi(before)
    if local_gimi:
        section, lines = '', []
        for line in data.splitlines(keepends=True):
            text = line.decode('utf-8-sig')
            header = re.match(r'^\s*\[([^]]+)\]', text)
            if header:
                section = header[1].strip().casefold()
            match = re.match(r'^([ \t]*([^;#=]+?)[ \t]*=[ \t]*)([^\r\n]*)(\r?\n)?$', text)
            if match and section == 'gimi' and match[2].strip().casefold() in GIMI_PORTABLE:
                line = (match[1] + GIMI_PORTABLE[match[2].strip().casefold()]
                        + (match[4] or '')).encode('utf-8')
            lines.append(line)
        data = b''.join(lines)
    result = PORTABLE.portable_ini(data, source)
    after = read_ini(result)
    allowed = {('Log', 'logfilename'), ('Plugins', 'path'), ('Libraries', 'optidllpath')}
    if local_gimi:
        allowed.update(('GIMI', key) for key in GIMI_PORTABLE)
    if before.sections() != after.sections():
        raise ValueError('INI sections changed')
    for section in before.sections():
        if set(before[section]) != set(after[section]):
            raise ValueError('INI keys changed: ' + section)
        for key in before[section]:
            if (section, key) not in allowed and before[section][key] != after[section][key]:
                raise ValueError('Functional INI value changed: ' + section + '.' + key)
    if require_asi and after.get('Plugins', 'LoadAsiPlugins').lower() != 'true':
        raise ValueError('ASI loading must remain enabled')
    return result


def portable_bridge_ini(data):
    text = data.decode('utf-16')
    text = re.sub(r'(?im)^([ \t]*NgxFeatureDirs[ \t]*=[ \t]*)[^\r\n]*', r'\1', text)
    return text.encode('utf-16')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    runtime_source = parser.add_mutually_exclusive_group(required=True)
    runtime_source.add_argument('--source', type=Path)
    runtime_source.add_argument('--runtime-inputs', type=Path, help='v5.3 runtime path → absolute source file and SHA256 manifest')
    parser.add_argument('--configuration-root', type=Path, help='冻结副本 INI 中的原安装目录，只用于便携路径核对')
    parser.add_argument('--version', default='v5', help='覆盖包及启动器构建版本，例如 v5.1')
    parser.add_argument('--runtime-sha256', required=True, help='已核对的当前 OptiScaler.dll 完整 SHA256')
    parser.add_argument('--bridge', type=Path, required=True)
    parser.add_argument('--bridge-dll', help='Bridge source DLL filename; installed under the canonical module name')
    parser.add_argument('--bridge-sha256', required=True, help='已核对的当前 Bridge DLL 完整 SHA256')
    parser.add_argument('--bridge-version', required=True, help='当前 Bridge DLL 的 PE 文件版本')
    parser.add_argument('--genshin-nr', type=Path, required=True,
                        help='当前已核对的原神 NR DLL，按显式指纹校验后随包离线导入')
    parser.add_argument('--genshin-nr-version', required=True, help='启动器当前使用的 NR 版本标签')
    parser.add_argument('--genshin-nr-sha256', required=True, help='已核对的当前模型完整 SHA256')
    parser.add_argument('--bridge-notices', type=Path, default=Path('D:/CODE/genshin_fsr_brigde/Dx11FsrBridge'))
    parser.add_argument('--hoyoshade-source', type=Path, help='F6 内置滤镜核心与着色器来源')
    parser.add_argument('--hoyoshade-config', type=Path, help='F6 配套 ReShade.ini 与 Presets 目录')
    parser.add_argument('--mi-core-manifest', type=Path, help='随包 MI 核心的来源及 SHA256 清单，v5.3 必填')
    parser.add_argument('--mod-asi-sha256', help='随包 F6Mod.asi 的 SHA256，v5.3 必填')
    parser.add_argument('--mod-asi-license', type=Path, help='该版 F6Mod.asi 使用的 Monocypher LICENCE.md，v5.3 必填')
    parser.add_argument('--min-launcher-version',
                        help=f'覆盖包要求的最低启动器版本（v5.3 默认 {BUNDLED_MI_MIN_LAUNCHER_VERSION}）')
    parser.add_argument('--default-nr-version', help='随包崩铁及绝区零共用 NR 的已核对标签')
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--check-inputs', action='store_true', help='验证输入与生成的清单路径，不写 ZIP')
    args = parser.parse_args()
    version = args.version
    if not re.fullmatch(r'v\d+(?:\.\d+)*', version):
        raise ValueError('Expected a numeric package version such as v5.1')
    runtime = f'OptiScaler/F6/{version}/'
    build_id = f'F6/{version}'
    bundled_mi = version == 'v5.3'
    launcher_version = args.min_launcher_version or (
        BUNDLED_MI_MIN_LAUNCHER_VERSION if bundled_mi else MIN_LAUNCHER_VERSION)
    if args.runtime_inputs and (not bundled_mi or not args.default_nr_version):
        parser.error('--runtime-inputs requires --version v5.3 and --default-nr-version')
    default_nr = args.default_nr_version or '310.9.16-SF'
    import_action = 'import_opt_config' if bundled_mi else ASI_IMPORT_ACTION
    if bundled_mi:
        if (not args.mi_core_manifest or not args.mod_asi_license or
                not re.fullmatch(r'[0-9a-fA-F]{64}', args.mod_asi_sha256 or '')):
            parser.error('v5.3 requires --mi-core-manifest, --mod-asi-sha256 and --mod-asi-license')
        if not re.fullmatch(r'\d+(?:\.\d+){2,3}', launcher_version):
            parser.error('--min-launcher-version must be a numeric version such as 1.5.0')
        if (tuple(map(int, launcher_version.split('.'))) <
                tuple(map(int, BUNDLED_MI_MIN_LAUNCHER_VERSION.split('.')))):
            parser.error(f'v5.3 requires launcher version {BUNDLED_MI_MIN_LAUNCHER_VERSION} or newer')
    mi_files = load_mi_core(args.mi_core_manifest.absolute(), args.runtime_sha256) if bundled_mi else {}
    for digest in (args.runtime_sha256, args.bridge_sha256):
        if not re.fullmatch(r'[0-9a-fA-F]{64}', digest):
            raise ValueError('A full SHA256 is required for each selected runtime')
    if not re.fullmatch(r'\d+(?:\.\d+){1,3}', args.bridge_version):
        raise ValueError('Expected a numeric Bridge PE file version')
    bridge, output = (p.absolute() for p in (args.bridge, args.output))
    if output.parent.resolve() != (ROOT / 'build/release').resolve() or output.suffix.lower() != '.zip':
        raise ValueError('Output must be a ZIP under build/release')
    partial = output.with_name(output.name + '.partial')
    if output.exists() or partial.exists():
        raise FileExistsError('Refusing to overwrite existing artifact: ' + str(output))
    bridge_files, bridge_omitted = files_under(bridge)
    if args.runtime_inputs:
        selected, pins = runtime_inputs(args.runtime_inputs.absolute())
        source = selected['OptiScaler.dll'].parent
        omitted = []
    else:
        source = args.source.absolute()
        source_files, omitted = files_under(source)
        selected = {p.relative_to(source).as_posix(): p for p in source_files}
        if bundled_mi:
            omitted += [name for name in selected if not release_file(name, allow_mod_asi=True)]
            selected = {name: path for name, path in selected.items() if release_file(name, allow_mod_asi=True)}
        pins = {str(p): {'size': p.stat().st_size, 'sha256': sha(p)} for p in selected.values()}
    if bundled_mi:
        bridge_omitted += [p.relative_to(bridge).as_posix() for p in bridge_files
                           if not release_file(p.relative_to(bridge).as_posix())]
        bridge_files = [p for p in bridge_files if release_file(p.relative_to(bridge).as_posix())]
    pins.update({str(p): {'size': p.stat().st_size, 'sha256': sha(p)} for p in bridge_files})
    pins.update({str(p): {'size': p.stat().st_size, 'sha256': sha(p)} for p in mi_files.values()})
    if 'OptiScaler.dll' not in selected or pins[str(selected['OptiScaler.dll'])]['sha256'] != args.runtime_sha256.lower():
        raise ValueError('Selected source changed: OptiScaler.dll')
    if bundled_mi and pins.get(str(selected.get(F6_MOD_ASI_FILE)), {}).get('sha256') != args.mod_asi_sha256.lower():
        raise ValueError('Selected source is missing or changed: ' + F6_MOD_ASI_FILE)
    if bundled_mi:
        mod_asi_license = args.mod_asi_license.absolute()
        check_path(mod_asi_license)
        pins[str(mod_asi_license)] = {'size': mod_asi_license.stat().st_size, 'sha256': sha(mod_asi_license)}
    genshin_nr = args.genshin_nr.absolute()
    genshin_nr_version = args.genshin_nr_version
    genshin_nr_sha = args.genshin_nr_sha256.lower()
    if (not genshin_nr_version or genshin_nr_version != genshin_nr_version.strip()
            or genshin_nr_version.endswith('.')
            or re.search(r'[<>:"/\\|?*\x00-\x1f]', genshin_nr_version)):
        raise ValueError('NR version must be a safe unmodified directory name')
    if not re.fullmatch(r'[0-9a-f]{64}', genshin_nr_sha):
        raise ValueError('A full SHA256 is required for the selected NR model')
    check_path(genshin_nr)
    pins[str(genshin_nr)] = {'size': genshin_nr.stat().st_size, 'sha256': sha(genshin_nr)}
    if pins[str(genshin_nr)]['sha256'] != genshin_nr_sha:
        raise ValueError('Wrong selected Genshin NR model: ' + str(genshin_nr))
    with genshin_nr.open('rb') as image:
        if image.read(2) != b'MZ':
            raise ValueError('NR must be a PE x64 DLL')
        image.seek(0x3c)
        pe_offset = int.from_bytes(image.read(4), 'little')
        image.seek(pe_offset)
        if image.read(4) != b'PE\x00\x00':
            raise ValueError('NR PE signature is invalid')
        coff = image.read(20)
        if (len(coff) != 20 or int.from_bytes(coff[:2], 'little') != 0x8664
                or not int.from_bytes(coff[18:20], 'little') & 0x2000
                or image.read(2) != b'\x0b\x02'):
            raise ValueError('NR must be a PE x64 DLL')
    catalog = json.loads((ROOT / 'catalog/dll-fingerprints.json').read_text(encoding='utf-8-sig'))
    known = [row for row in catalog['fingerprints']
             if row.get('family') == 'dlssnr' and row.get('version') == genshin_nr_version]
    if known and not any(row.get('size') == pins[str(genshin_nr)]['size']
                         and row.get('sha256', '').lower() == genshin_nr_sha for row in known):
        raise ValueError('Selected NR conflicts with its known launcher catalog version')
    legacy_candidates = [p for p in bridge_files
                         if p.name.lower().startswith('dx11fsrbridge') and p.suffix.lower() == '.dll']
    if args.bridge_dll is not None:
        if Path(args.bridge_dll).name != args.bridge_dll or Path(args.bridge_dll).suffix.lower() != '.dll':
            raise ValueError('Expected an explicit Bridge DLL filename')
        bridge_dll = bridge / args.bridge_dll
    elif len(legacy_candidates) == 1:
        bridge_dll = legacy_candidates[0]
    else:
        raise ValueError('Bridge DLL not uniquely identified; set --bridge-dll')
    if bridge_dll not in bridge_files or pins[str(bridge_dll)]['sha256'] != args.bridge_sha256.lower():
        raise ValueError('Selected Bridge DLL missing or changed: ' + str(bridge_dll))
    for rel in ('OptiScaler.ini', 'LICENSE', *(() if bundled_mi else (MFG_ASI_FILE,)),
                'nvngx_dlss.dll', 'nvngx_dlssd.dll', 'nvngx_dlssg.dll', 'nvngx_dlssnr.dll',
                'OptiScaler/nvngx_dlss.dll', 'OptiScaler/nvngx_dlssd.dll',
                'OptiScaler/nvngx_dlssg.dll', 'OptiScaler/nvngx_dlssnr.dll',
                'OptiScaler/nvngx.dll_dlssnr.dll', 'OptiScaler/streamline/sl.interposer.dll',
                'OptiScaler/streamline-starrail-2.13/sl.interposer.dll',
                *(f'profiles/{key}.ini' for _, key in GAMES.values())):
        if rel not in selected:
            raise FileNotFoundError('Required runtime payload: ' + rel)
    for rel in ('Dx11FsrBridge.ini', 'nvngx_dlss.dll'):
        if not (bridge / rel).is_file():
            raise FileNotFoundError(bridge / rel)

    generated, payload = {}, {f'GamePack/hk4e/{GENSHIN_NR_FILE}': genshin_nr}
    payload.update({runtime + 'MiCore/' + relative: path for relative, path in mi_files.items()})
    if bundled_mi:
        generated[runtime + 'MiCore/manifest.json'] = args.mi_core_manifest.read_bytes()
    for relative, p in selected.items():
        if relative == 'build.json':
            continue
        if bundled_mi and (relative == 'OptiScaler.ini' or relative.startswith('profiles/') and Path(relative).suffix.lower() == '.ini'):
            generated[runtime + relative] = v53_ini(p.read_bytes(), args.configuration_root.absolute() if args.configuration_root else source)
        elif Path(relative).suffix.lower() == '.ini':
            generated[runtime + relative] = portable(p.read_bytes(), args.configuration_root.absolute() if args.configuration_root else source,
                require_asi=relative == 'OptiScaler.ini' or relative.startswith('profiles/'))
        else:
            payload[runtime + relative] = p
    if bundled_mi:
        notice_path = runtime + 'Licenses/Monocypher-LICENCE.md'
        if notice_path in payload:
            raise ValueError('Duplicate F6Mod license payload: ' + notice_path)
        payload[notice_path] = mod_asi_license
    if args.hoyoshade_source:
        if not args.hoyoshade_config:
            raise ValueError('--hoyoshade-source requires --hoyoshade-config')
        shade, config_root = args.hoyoshade_source.absolute(), args.hoyoshade_config.absolute()
        shade_files, _ = files_under(shade)
        filter_files = [p for p in shade_files if p.relative_to(shade).as_posix().startswith(
            ('reshade-shaders/Shaders/', 'reshade-shaders/Textures/'))
            or p.name in ('ReShade64.dll', 'LICENSE', 'ReShade_LICENSE', 'NOTICE', 'NOTICE.md')]
        for required in ('ReShade64.dll', 'reshade-shaders/Shaders/iMMERSE/MartysMods_LAUNCHPAD.fx',
                         'reshade-shaders/Shaders/iMMERSE/MartysMods_MXAO.fx'):
            if shade / required not in filter_files:
                raise FileNotFoundError(shade / required)
        for p in filter_files:
            pins[str(p)] = {'size': p.stat().st_size, 'sha256': sha(p)}
            payload[runtime + 'HoYoShade/' + p.relative_to(shade).as_posix()] = p
        config_files, _ = files_under(config_root)
        for p in config_files:
            relative = p.relative_to(config_root).as_posix()
            if relative == 'ReShade.ini' or relative.startswith('Presets/'):
                pins[str(p)] = {'size': p.stat().st_size, 'sha256': sha(p)}
                generated[runtime + 'HoYoShade/' + relative] = p.read_bytes()
        for required in ('ReShade.ini', 'Presets/BeforeSR-Default.ini'):
            if runtime + 'HoYoShade/' + required not in generated:
                raise FileNotFoundError(config_root / required)

    for p in bridge_files:
        relative = p.relative_to(bridge).as_posix()
        if p == bridge_dll:
            relative = 'Dx11FsrBridge.dll'
        elif p.suffix.lower() == '.dll' and p.name.lower().startswith('dx11fsrbridge'):
            raise ValueError('Unexpected second Bridge DLL: ' + str(p))
        if relative == 'Dx11FsrBridge.ini':
            generated[BRIDGE + relative] = portable_bridge_ini(p.read_bytes())
        else:
            payload[BRIDGE + relative] = p
    for name in ('LICENSE', 'NOTICE'):
        p = args.bridge_notices.absolute() / name
        check_path(p)
        pins[str(p)] = {'size': p.stat().st_size, 'sha256': sha(p)}
        payload[BRIDGE + name] = p
    # Explicit package default; do not copy the source machine's transient cache.
    generated[BRIDGE + 'Dx11FsrBridge.render-scale.cache'] = b'version 1\nindex 4\n'
    generated[runtime + 'build.json'] = encode({
        'sourceId': 'F6', 'version': version, 'assetName': output.name,
        'main': pins[str(selected['OptiScaler.dll'])], 'packageVersion': version,
        'minLauncherVersion': launcher_version,
        'requiresLauncherCapabilities': ['reset_launch_options', import_action] + (['bundled_mi'] if bundled_mi else [])
        + ([] if args.hoyoshade_source else ['install_opt_filters']),
        'defaultNr': default_nr,
        'asi': [name for name in selected if Path(name).suffix.lower() == '.asi'],
        'gameNr': {'hk4e': genshin_nr_version, 'hkrpg': default_nr, 'nap': default_nr},
        'gameTestedByPackaging': False,
    })
    generated[BRIDGE + 'build.json'] = encode({
        'sourceId': 'genshin-fsr-bridge', 'version': args.bridge_version, 'assetName': output.name,
        'main': pins[str(bridge_dll)], 'dll': 'Dx11FsrBridge.dll', 'sourceDll': bridge_dll.name, 'game': 'hk4e',
    })
    for game, (title, key) in GAMES.items():
        preset = f'F6 {version} {title}' if bundled_mi else f'F6 {version} ASI {title}'
        config = f'F6-{version}-{game}.ini'
        generated[f'GamePack/{game}/{config}'] = generated[runtime + f'profiles/{key}.ini']
        steps = [
            {'action': 'require_launcher_version', 'minVersion': launcher_version},
            {'action': import_action, 'file': config, 'name': preset, 'build': build_id,
             **({} if bundled_mi else {'asi_file': MFG_ASI_FILE}), 'once': True},
            *([] if args.hoyoshade_source else [
                {'action': 'install_opt_filters', 'build': build_id, 'source': 'launcher', 'once': True},
            ]),
            {'action': 'reset_launch_options', 'once': True},
            {'action': 'set_opt_build', 'build': build_id, 'once': True},
            {'action': 'set_opt_config', 'name': preset, 'if_missing': True, 'once': True},
            {'action': 'set_opt_config', 'name': preset, 'once': True},
            {'action': 'set_opt_nr', 'default': True, 'once': True},
        ]
        if game == 'hk4e':
            steps[-1] = {'action': 'set_opt_nr', 'version': genshin_nr_version,
                         'file': GENSHIN_NR_FILE, 'sha256': genshin_nr_sha,
                         'download': False, 'once': True}
            steps += [
                {'action': 'set_module', 'id': 'genshin-fsr-bridge', 'enabled': True, 'once': True},
                {'action': 'set_module', 'enabled': True, 'once': True},
            ]
        if game == 'hk4e':
            steps += [
                {'action': 'set_window_mode', 'value': 'fullscreen', 'once': True},
                {'action': 'set_game_setting', 'key': 'use_popup_window', 'value': True, 'once': True},
            ]
        elif game == 'nap':
            steps += [{'action': 'set_dx12', 'enabled': True, 'once': True}]
        generated[f'GamePack/{game}/auto.json'] = encode({'actions': [{
            'name': preset + (' + FSR Bridge' if game == 'hk4e' else ''),
            'runOnLaunch': True, 'steps': steps,
        }]})

    readme = f'''# F6 > {version}：ASI + FSR Bridge 三游戏覆盖包

直接将原始 ZIP 拖入启动器，确认各游戏的覆盖包动作后应用。
先安装 {MIN_LAUNCHER_VERSION} 或更新版本的启动器，再导入覆盖包。该构建支持 `import_opt_config_with_asi`。

- 原神：清空附加启动项与原模块选择，启用 OptiScaler，选 {build_id}；额外启用模块并只选 Genshin FSR Bridge。
- 崩铁、绝区零：清空附加启动项与原模块选择，只启用 OptiScaler，选 {build_id}。
- 原神 FSR Bridge 渲染精度默认 0.6（随模块安装 index 4）；开启全屏与无边框窗口化。绝区零开启 DX12。
- 原神游戏渲染精度请在游戏设置中手动设为 0.6；1.4.9.1 尚无对应覆盖包动作接口。
- 三游戏分别导入并应用包内自己的完整 OptiScaler INI，已有配置也切换至该游戏的 F6 {version} ASI 配置。
- 包含 OptiScaler.dll、全部 ASI 插件及插件配置、DLSS/DLSSD/DLSSG/NR、两套 Streamline、nvfp4 模型与内核资源、全部源配置及许可证。
- 导入预设时，启动器查找当前安装的 {build_id}，并把 `[Plugins] Path` 写成实际包含 `MFGUnlocker.asi` 的目录。三款游戏使用相同绑定方式。
- 原神 NR 明确选择 {genshin_nr_version}，模型随包离线导入并校验 SHA256：{genshin_nr_sha}。
- 崩铁、绝区零采用随包构建默认 {default_nr}。重新导入并确认应用以刷新旧动作。
- 原神桥源文件为 `{bridge_dll.name}`，SHA256：{args.bridge_sha256.lower()}。以启动器识别的 `Dx11FsrBridge.dll` 文件名安装，随包附带 nvngx_dlss.dll，`NgxFeatureDirs` 使用桥的自动目录探测。
- {'F6 内置滤镜随构建安装。' if args.hoyoshade_source else '请使用配套 Full 启动器：覆盖包复用 Full 的 HoYoShade 核心、着色器与纹理，不重复携带。'} 保持独立 HoYoShade/OpenHoYoShade 注入关闭；Insert → Pro → HoYoShade 滤镜中加载和启用。
- 保留三游戏的画质、分辨率、NR、多帧和方向等源参数。包内 Opti 配置使用便携路径，安装时绑定 ASI 目录。
- 若源配置绑定了本机 GIMI Mod，则仅在包内禁用该绑定并清空路径与组件选择；不携带本机 Mod，源文件不变。
- once 动作在确认后应用一次，不反复覆盖用户后续调整；不携带本机动作账本。

源 DLL、ASI 与配置清单、SHA256 见 filelist.json。源目录未改动，未包含日志、缓存、转储、数据库、启动器或 ReShade 核心。
压缩包 CRC、逐文件 SHA256 与隔离导入检查不代表游戏实测通过。
'''.encode('utf-8')
    if bundled_mi:
        readme = f'''# F6 {version} 三游戏覆盖包

使用配套 F6 Launcher x64 Full {launcher_version} 或更新的兼容版本。将 ZIP 拖入启动器，确认并应用三个游戏的覆盖包动作。
原神使用随包 FSR Bridge，崩铁保留 DX11 游戏输入，绝区零使用原生 DX12。
在每个游戏的 XXMI 页选择 Rocket 或 XXMI，并指定本游戏的 Mods 文件夹。F6 使用随包核心加载选中的 Mod。游戏内修改扫描文件夹后会重新扫描，可以勾选多个 Mod 后一起应用。预览使用 Mod 提供的图片。
进入游戏后，在 F6 的 MOD 授权页输入服务端发放的 F6 Key，点击「联网授权」。同一台电脑上的三款游戏共用授权。
包内包含三个 MI 核心、F6Mod.asi、运行时和各游戏预设。Mod 由用户添加。压缩包和导入核验与实机画面验收分别记录。
'''.encode('utf-8')
    generated[f'README-F6-{version}.md'] = readme
    for game in GAMES:
        generated[f'GamePack/{game}/README-F6-{version}.md'] = readme
    names = [name.casefold() for name in (*payload, *generated)]
    if len(set(names)) != len(names):
        raise ValueError('Duplicate payload/generated paths')
    for name, data in generated.items():
        if name.endswith('.ini'):
            encoding = 'utf-16' if name == BRIDGE + 'Dx11FsrBridge.ini' else 'utf-8-sig'
            for line in data.decode(encoding).splitlines():
                if not line.lstrip().startswith((';', '#')) and re.search(r'[A-Za-z]:[\\/]|=\s*\\\\', line):
                    raise ValueError('Absolute configuration path: ' + name)
    if args.check_inputs:
        print(json.dumps({'buildId': build_id, 'runtimeSource': str(source),
                          'minLauncherVersion': launcher_version, 'payloadFiles': len(payload),
                          'generatedFiles': len(generated), 'checkedInputs': len(pins)}, ensure_ascii=False))
        return
    output.parent.mkdir(parents=True, exist_ok=True)
    rows = []
    print(f'Packing {len(payload)} source files and {len(generated)} generated files', flush=True)
    with zipfile.ZipFile(partial, 'x', zipfile.ZIP_DEFLATED, compresslevel=6, allowZip64=True) as archive:
        for name, p in sorted(payload.items()):
            digest, size = hashlib.sha256(), 0
            with p.open('rb') as incoming, archive.open(name, 'w', force_zip64=True) as outgoing:
                for chunk in iter(lambda: incoming.read(1024 * 1024), b''):
                    outgoing.write(chunk)
                    digest.update(chunk)
                    size += len(chunk)
            if digest.hexdigest() != pins[str(p)]['sha256'] or size != pins[str(p)]['size']:
                raise RuntimeError('Source changed during packaging: ' + str(p))
            rows.append({'path': name, 'size': size, 'sha256': digest.hexdigest()})
        for name, data in sorted(generated.items()):
            archive.writestr(name, data)
            rows.append({'path': name, 'size': len(data), 'sha256': hashlib.sha256(data).hexdigest()})
        manifest = {
            'hysxOverlay': 1, 'name': f'F6 {version} 三游戏覆盖包' if bundled_mi else f'F6 {version} ASI + FSR Bridge 三游戏覆盖包',
            'version': f'f6-{version}-mi-fsr' if bundled_mi else f'f6-{version}-asi-fsr',
            'note': f'需要配套 {launcher_version} 构建。三游戏选 F6 > {version}，原神启用 FSR 桥。',
            'gamePacks': [{'game': g, 'path': 'GamePack/' + g} for g in GAMES],
            'targets': [{'from': 'OptiScaler', 'to': 'optiscaler'}, {'from': 'Modules', 'to': 'modules'}],
            'optiscaler': {'sourceId': 'F6', 'version': version, 'select': False}, 'files': rows,
        }
        if bundled_mi:
            manifest['requiresBundledMi'] = True
            manifest['requiresF6ModAsi'] = True
            manifest['minLauncherVersion'] = launcher_version
        archive.writestr('filelist.json', encode(manifest))
    print('Verifying ZIP CRC, every entry SHA256 and per-game INI pairs', flush=True)
    game_ini_verification = {}
    game_nr_verification = {}
    with zipfile.ZipFile(partial) as archive:
        if archive.testzip() is not None:
            raise RuntimeError('ZIP CRC failed')
        names = archive.namelist()
        if len(set(n.casefold() for n in names)) != len(names) or set(names) != {r['path'] for r in rows} | {'filelist.json'}:
            raise RuntimeError('ZIP membership mismatch')
        for row in rows:
            with archive.open(row['path']) as stream:
                if hashlib.file_digest(stream, 'sha256').hexdigest() != row['sha256']:
                    raise RuntimeError('ZIP entry SHA256 failed: ' + row['path'])
        for game, (_, key) in GAMES.items():
            actions = json.loads(archive.read(f'GamePack/{game}/auto.json'))['actions']
            nr_steps = [s for a in actions for s in a['steps'] if s['action'] == 'set_opt_nr']
            if len(nr_steps) != 1:
                raise RuntimeError('Expected one NR selection per game: ' + game)
            step = nr_steps[0]
            if game == 'hk4e':
                if (step.get('version') != genshin_nr_version or step.get('default') is True
                        or step.get('file') != GENSHIN_NR_FILE or step.get('sha256') != genshin_nr_sha
                        or step.get('download') is not False):
                    raise RuntimeError('Genshin must select the explicitly pinned packaged NR')
                with archive.open(f'GamePack/hk4e/{GENSHIN_NR_FILE}') as stream:
                    if hashlib.file_digest(stream, 'sha256').hexdigest() != genshin_nr_sha:
                        raise RuntimeError('Packaged Genshin NR fingerprint mismatch')
                game_nr_verification[game] = {'version': genshin_nr_version,
                    'sha256': genshin_nr_sha, 'offlineModelIncluded': True,
                    'knownCatalogVersion': bool(known)}
            else:
                if step.get('default') is not True or step.get('version') or step.get('file'):
                    raise RuntimeError('NR build-default selection changed: ' + game)
                game_nr_verification[game] = {'version': default_nr,
                    'sha256': pins[str(selected['nvngx_dlssnr.dll'])]['sha256'], 'buildDefault': True}
            steps = actions[0]['steps']
            expected_actions = ['require_launcher_version', import_action]
            if not args.hoyoshade_source:
                expected_actions.append('install_opt_filters')
            expected_actions += ['reset_launch_options', 'set_opt_build', 'set_opt_config', 'set_opt_config', 'set_opt_nr']
            if [s['action'] for s in steps[:len(expected_actions)]] != expected_actions:
                raise RuntimeError('Launch options must reset before applying configuration: ' + game)
            expected_preset = f'F6 {version} {GAMES[game][0]}' if bundled_mi else f'F6 {version} ASI {GAMES[game][0]}'
            if (steps[0]['minVersion'] != launcher_version
                    or steps[1]['build'] != build_id or steps[1].get('asi_file') != (None if bundled_mi else MFG_ASI_FILE)
                    or steps[expected_actions.index('set_opt_build')]['build'] != build_id
                    or steps[expected_actions.index('set_opt_config')]['name'] != expected_preset):
                raise RuntimeError('Wrong selected build or game preset: ' + game)
            profile = runtime + f'profiles/{key}.ini'
            imported = f'GamePack/{game}/F6-{version}-{game}.ini'
            expected_ini = generated[profile]
            if archive.read(profile) != expected_ini or archive.read(imported) != expected_ini:
                raise RuntimeError('Game profile/import INI mismatch: ' + game)
            game_ini_verification[game] = {
                'sourceProfile': str(selected[f'profiles/{key}.ini']),
                'sourceSha256': pins[str(selected[f'profiles/{key}.ini'])]['sha256'],
                'runtimeProfile': profile, 'importConfig': imported,
                'packagedSha256': hashlib.sha256(expected_ini).hexdigest(),
                'runtimeAndImportIdentical': True, 'graphicsValuesMatchSource': True,
                'localGimiBindingsCleared': has_local_gimi(read_ini(selected[f'profiles/{key}.ini'].read_bytes())),
            }
    for name, pin in pins.items():
        if sha(Path(name)) != pin['sha256']:
            raise RuntimeError('Source changed: ' + name)
    os.replace(partial, output)
    report = {
        'zip': str(output), 'bytes': output.stat().st_size, 'sha256': sha(output), 'entries': len(rows) + 1,
        'buildId': build_id, 'source': str(source), 'bridgeSource': str(bridge),
        'sourcePins': pins, 'excludedSourceEntries': omitted, 'excludedBridgeEntries': bridge_omitted,
        'crcVerified': True, 'entryHashesVerified': True, 'sourceUnchanged': True,
        'functionalIniValuesUnchangedExceptLocalGimiBindings': not bundled_mi, 'asiIncludedAndEnabled': not bundled_mi,
        'bundledMiIncluded': bundled_mi,
        'gameIniVerification': game_ini_verification,
        'gameNrVerification': game_nr_verification,
        'resetBeforeConfigurationVerified': True,
        'asiPlugins': [name for name in selected if Path(name).suffix.lower() == '.asi'],
        'modelResources': [name for name in selected if Path(name).suffix.lower() in ('.bin', '.cubin')],
        'requiredLauncherCapabilities': ['reset_launch_options', import_action] + (['bundled_mi'] if bundled_mi else [])
        + ([] if args.hoyoshade_source else ['install_opt_filters']),
        'hoyoshadeIncluded': bool(args.hoyoshade_source),
        'gameTested': False, 'uploaded': False,
        'createdUtc': dt.datetime.now(dt.timezone.utc).isoformat(),
    }
    output.with_suffix('.zip.verification.json').write_bytes(encode(report))
    print(json.dumps({k: v for k, v in report.items() if k not in ('sourcePins',)}, ensure_ascii=False, indent=2), flush=True)


if __name__ == '__main__':
    main()
