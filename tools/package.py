"""Fetch pinned inputs and install the full Nothing desktop app for Windows."""

import argparse
import hashlib
import json
import os
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import shutil
import subprocess
import time
import winreg
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parents[1]
ASSETS = ROOT / 'assets'
BUILD = ROOT / '.build'
CACHE = BUILD / 'downloads'
MANIFEST = json.loads((ASSETS / 'downloads.json').read_text(encoding='utf-8'))
MODELS = ROOT / 'Models'
VERIFIED = MODELS / 'Verified'


def run(*args, **kwargs):
    subprocess.run([str(arg) for arg in args], cwd=ROOT, check=True, **kwargs)


def digest(path, algorithm='sha256'):
    with path.open('rb') as source:
        return hashlib.file_digest(source, algorithm).hexdigest()


def valid(path, asset):
    algorithm = 'sha256' if 'sha256' in asset else 'sha512'
    return path.is_file() and digest(path, algorithm) == asset[algorithm]


def update_binary(path, payload):
    if path.is_file() and path.stat().st_size == len(payload) and path.read_bytes() == payload:
        return
    staged = path.with_suffix(path.suffix + '.staging')
    try:
        staged.write_bytes(payload)
        staged.replace(path)
    finally:
        staged.unlink(missing_ok=True)


def fetch(asset, folder=CACHE):
    folder.mkdir(parents=True, exist_ok=True)
    destination = folder / asset['name']
    partial = destination.with_suffix(destination.suffix + '.part')
    if valid(destination, asset):
        return destination
    for attempt in range(3):
        url = asset['url']
        if 'huggingface.co' in url or attempt:
            url += ('&' if '?' in url else '?') + f'nothing-build={time.time_ns()}'
        print(f'Fetching {destination.name}', flush=True)
        transfer = subprocess.run([
            'curl.exe', '--fail', '--location', '--silent', '--show-error', '--retry', '2',
            '--connect-timeout', '25', '--continue-at', '-', '--output', str(partial), url,
        ])
        if valid(partial, asset):
            partial.replace(destination)
            print(f'Verified {destination.name}', flush=True)
            return destination
        if transfer.returncode in (0, 33, 36):
            partial.unlink(missing_ok=True)
    raise RuntimeError(f'Could not download and verify {destination.name}')


def fetch_all():
    with ThreadPoolExecutor(max_workers=6) as pool:
        list(pool.map(fetch, [MANIFEST['sdk'], *MANIFEST['engines'], *MANIFEST['redists']]))


def repair_models():
    def repair(asset):
        if valid(MODELS / asset['name'], asset):
            print(f'Project copy verified: {asset["name"]}', flush=True)
        else:
            fetch(asset, VERIFIED)

    with ThreadPoolExecutor(max_workers=3) as pool:
        list(pool.map(repair, MANIFEST['model_repairs']))


def sdk():
    folder = BUILD / 'dotnet'
    marker = folder / '.ready'
    archive = MANIFEST['sdk']['name']
    if not marker.is_file() or marker.read_text(encoding='utf-8') != archive:
        with ZipFile(CACHE / archive) as bundle:
            bundle.extractall(folder)
        marker.write_text(archive, encoding='utf-8')
    return folder


def install_engines(target_root, architectures):
    for engine in MANIFEST['engines']:
        if not any(f'win-{architecture}/' in engine['target'] for architecture in architectures):
            continue
        target = target_root / engine['target']
        target.mkdir(parents=True, exist_ok=True)
        with ZipFile(CACHE / engine['name']) as archive:
            for entry in archive.namelist():
                name = Path(entry).name
                if name == 'ggml-rpc.dll' or (name.endswith('-impl.dll') and name != 'llama-server-impl.dll'):
                    (target / name).unlink(missing_ok=True)
                    continue
                if name == 'llama-server.exe' or name.lower().endswith('.dll'):
                    update_binary(target / name, archive.read(entry))
    install_redists(target_root, architectures)


def install_redists(target_root, architectures):
    runtime = {'msvcp140.dll', 'vcruntime140.dll', 'vcruntime140_1.dll'}
    for redist in MANIFEST['redists']:
        arch = redist['architecture']
        if arch not in architectures:
            continue
        with ZipFile(CACHE / redist['name']) as archive:
            files = {}
            for entry in archive.namelist():
                path = Path(entry.lower())
                if path.name in runtime and len(path.parts) >= 3 and path.parts[-3] == arch \
                        and path.parts[-2].startswith('microsoft.vc') and 'onecore' not in path.parts:
                    files[path.name] = archive.read(entry)
            if 'msvcp140.dll' not in files or 'vcruntime140.dll' not in files:
                raise RuntimeError(f'Could not find {arch} CRT libraries in the pinned Microsoft package.')
            for variant in ('cpu', 'vulkan'):
                target = target_root / 'engine' / f'win-{arch}' / variant
                for name, payload in files.items():
                    update_binary(target / name, payload)


def install_speech(target_root):
    """Bundle whisper.cpp, its C++ and OpenMP runtimes, and an English speech model."""
    engine = target_root / 'engine' / 'stt'
    engine.mkdir(parents=True, exist_ok=True)
    with ZipFile(fetch(MANIFEST['speech_engine'])) as archive:
        for entry in archive.namelist():
            name = Path(entry).name.lower()
            if name in ('whisper-server.exe', 'whisper.dll') or (name.startswith('ggml') and name.endswith('.dll')):
                update_binary(engine / name, archive.read(entry))
    # The codecvt library isn't used by whisper.cpp; the app copies it beside the downloadable image engine.
    runtime = {'msvcp140.dll', 'msvcp140_codecvt_ids.dll', 'vcruntime140.dll', 'vcruntime140_1.dll', 'vcomp140.dll'}
    redist = next(asset for asset in MANIFEST['redists'] if asset['architecture'] == 'x64')
    with ZipFile(fetch(redist)) as archive:
        for entry in archive.namelist():
            path = Path(entry.lower())
            if path.name in runtime and len(path.parts) >= 3 and path.parts[-3] == 'x64' \
                    and path.parts[-2].startswith('microsoft.vc') and 'onecore' not in path.parts:
                update_binary(engine / path.name, archive.read(entry))
                runtime.discard(path.name)
    if runtime:
        raise RuntimeError(f'Missing speech runtime libraries: {sorted(runtime)}')
    shutil.copyfile(fetch(MANIFEST['speech_model']), engine / MANIFEST['speech_model']['name'])


def publish(target_root, dotnet, architectures):
    env = os.environ.copy()
    env.update(DOTNET_CLI_HOME=str(BUILD / 'dotnet-home'), NUGET_PACKAGES=str(BUILD / 'nuget'),
               DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1',
               DOTNET_GENERATE_ASPNET_CERTIFICATE='false')
    for arch in architectures:
        run(dotnet / 'dotnet.exe', 'publish', ROOT / 'src' / 'Nothing' / 'Nothing.csproj',
            '-c', 'Release', '-r', f'win-{arch}', '--self-contained', 'true',
            '-o', target_root / 'app' / arch,
            '-p:DebugType=None', '-p:DebugSymbols=false', env=env)


def build_launcher(target_root):
    program_files = Path(os.environ['ProgramFiles(x86)'])
    vswhere = program_files / 'Microsoft Visual Studio' / 'Installer' / 'vswhere.exe'
    installation = subprocess.check_output([
        str(vswhere), '-latest', '-products', '*', '-requires',
        'Microsoft.VisualStudio.Component.VC.Tools.x86.x64', '-property', 'installationPath',
    ], text=True).strip()
    if not installation:
        raise RuntimeError('Install the Visual Studio C++ build tools and Windows SDK to build the launcher.')
    vs = Path(installation)
    vc_version = (vs / 'VC' / 'Auxiliary' / 'Build' / 'Microsoft.VCToolsVersion.default.txt').read_text().strip()
    vc = vs / 'VC' / 'Tools' / 'MSVC' / vc_version
    with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r'SOFTWARE\Microsoft\Windows Kits\Installed Roots',
                        access=winreg.KEY_READ | winreg.KEY_WOW64_32KEY) as key:
        kits = Path(winreg.QueryValueEx(key, 'KitsRoot10')[0])
    versions = [path.name for path in (kits / 'Lib').iterdir()
                if (path / 'um' / 'x86' / 'user32.lib').is_file()
                and (kits / 'bin' / path.name / 'x64' / 'rc.exe').is_file()]
    if not versions:
        raise RuntimeError('Could not locate a Windows SDK with x86 libraries.')
    version = max(versions, key=lambda value: tuple(map(int, value.split('.'))))
    include = kits / 'Include' / version
    libraries = kits / 'Lib' / version
    tools = vc / 'bin' / 'Hostx64' / 'x86'
    sdk_bin = kits / 'bin' / version / 'x64'
    env = os.environ.copy()
    env.update(INCLUDE=';'.join(map(str, [vc / 'include', include / 'ucrt', include / 'shared', include / 'um'])),
               LIB=';'.join(map(str, [vc / 'lib' / 'x86', libraries / 'ucrt' / 'x86', libraries / 'um' / 'x86'])),
               PATH=f'{tools};{sdk_bin};{env.get("PATH", "")}')
    launcher = ROOT / 'src' / 'Launcher'
    build_dir = BUILD / 'launcher'
    build_dir.mkdir(parents=True, exist_ok=True)
    resource = build_dir / 'Nothing.res'
    run(sdk_bin / 'rc.exe', '/nologo', '/i', ROOT / 'src' / 'Nothing', '/fo', resource,
        launcher / 'Nothing.rc', env=env)
    run(tools / 'cl.exe', '/nologo', '/MT', '/O2', '/W4', '/DUNICODE', '/D_UNICODE',
        f'/Fo{build_dir / "Nothing.obj"}', f'/Fe{target_root / "Nothing.exe"}',
        launcher / 'launcher.c', resource, '/link', '/SUBSYSTEM:WINDOWS,10.00', 'user32.lib', 'gdi32.lib', env=env)


def copy_models(target_root):
    model_catalog = MODELS / 'models.json'
    if not model_catalog.is_file():
        (target_root / 'Models').mkdir(parents=True, exist_ok=True)
        print('No local Models/models.json found — skipping optional local model copy.', flush=True)
        return
    catalog = json.loads(model_catalog.read_text(encoding='utf-8-sig'))
    repairs = {entry['name'].lower(): entry for entry in MANIFEST['model_repairs']}
    paths = {'models.json'}
    for slot in catalog['slots'].values():
        if not slot.get('enabled'):
            continue
        for path in (slot.get('file'), slot.get('mmproj') if slot.get('vision') else None):
            if not path:
                continue
            path = path.replace('\\', '/')
            paths.add(path[7:] if path.lower().startswith('models/') else path)

    for relative in sorted(paths):
        source = MODELS / relative
        if not source.resolve().is_relative_to(MODELS.resolve()):
            raise ValueError(f'Model path must be relative to Models: {relative}')
        if (asset := repairs.get(relative.lower())) and valid(VERIFIED / relative, asset):
            source = VERIFIED / relative
        if not source.is_file():
            print(f'Absent from project Models: {relative}', flush=True)
            continue
        destination = target_root / 'Models' / relative
        destination.parent.mkdir(parents=True, exist_ok=True)
        if (destination.is_file() and destination.stat().st_size == source.stat().st_size
                and digest(source) == digest(destination)):
            continue
        staged = destination.with_suffix(destination.suffix + '.staging')
        shutil.copyfile(source, staged)
        staged.replace(destination)
        print(f'Copied model file: {relative}', flush=True)


def copy_notices(target_root, dotnet):
    target = target_root / 'licenses'
    shutil.copytree(ASSETS / 'licenses', target, dirs_exist_ok=True)
    for filename in ('LICENSE.txt', 'ThirdPartyNotices.txt', 'THIRD-PARTY-NOTICES.txt'):
        if (dotnet / filename).is_file():
            shutil.copyfile(dotnet / filename, target / f'dotnet-{filename}')
    for pack in (BUILD / 'nuget').glob('microsoft.windowsdesktop.app.runtime.win-x64/*'):
        for filename in ('LICENSE', 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT'):
            if (pack / filename).is_file():
                shutil.copyfile(pack / filename, target / f'windows-desktop-{filename}')
    for pack in sorted((BUILD / 'nuget').glob('microsoft.aspnetcore.app.runtime.win-*/*')):
        for filename in ('LICENSE.txt', 'THIRD-PARTY-NOTICES.TXT'):
            if (pack / filename).is_file():
                shutil.copyfile(pack / filename, target / f'aspnetcore-{filename}')
    if (ROOT / 'README.md').is_file():
        shutil.copyfile(ROOT / 'README.md', target_root / 'README.md')


def install_image_bundle(target_root, architectures):
    if 'x64' not in architectures:
        return
    target = target_root / 'engine' / 'image' / 'win-x64'
    notices = target_root / 'licenses' / 'image'
    target.mkdir(parents=True, exist_ok=True)
    notices.mkdir(parents=True, exist_ok=True)
    with ZipFile(fetch(MANIFEST['image_runtime'])) as archive:
        for entry in archive.namelist():
            name = Path(entry).name
            if name == 'sd-server.exe' or name.lower().endswith('.dll'):
                update_binary(target / name, archive.read(entry))
            elif name.lower().endswith('.txt'):
                update_binary(notices / name, archive.read(entry))
    for filename in ('msvcp140.dll', 'vcruntime140.dll', 'vcruntime140_1.dll'):
        source = target_root / 'engine' / 'win-x64' / 'cpu' / filename
        if source.is_file():
            shutil.copy2(source, target / filename)

    def stage_model(asset):
        category = asset['category']
        source = fetch(asset, MODELS / 'Images' / category)
        destination = target_root / 'Models' / 'Images' / category / source.name
        destination.parent.mkdir(parents=True, exist_ok=True)
        if not valid(destination, asset):
            staged = destination.with_suffix(destination.suffix + '.staging')
            shutil.copyfile(source, staged)
            staged.replace(destination)

    with ThreadPoolExecutor(max_workers=4) as pool:
        list(pool.map(stage_model, MANIFEST['image_weights']))


def host_architecture():
    host = os.environ.get('PROCESSOR_ARCHITEW6432') or os.environ.get('PROCESSOR_ARCHITECTURE')
    if host == 'AMD64':
        return 'x64'
    if host == 'ARM64':
        return 'arm64'
    raise RuntimeError('Nothing requires x64 or ARM64 Windows.')


def install_desktop():
    fetch_all()
    dotnet = sdk()
    arch = host_architecture()
    location = Path(os.environ['LOCALAPPDATA']) / 'Programs' / 'Nothing'
    timestamp = time.time_ns()
    stage = location.with_name(f'Nothing.setup-{timestamp}')
    previous = location.with_name(f'Nothing.previous-{timestamp}')
    stage.mkdir(parents=True, exist_ok=True)

    install_engines(stage, (arch,))
    publish(stage, dotnet, (arch,))
    build_launcher(stage)
    copy_models(stage)
    copy_notices(stage, dotnet)
    install_image_bundle(stage, (arch,))
    if arch == 'x64':
        install_speech(stage)

    for category in ('Checkpoints', 'Styles'):
        library = location / 'Models' / 'Images' / category
        if library.is_dir():
            destination = stage / 'Models' / 'Images' / category
            destination.mkdir(parents=True, exist_ok=True)
            for source in library.iterdir():
                if source.is_file() and source.suffix.lower() in ('.safetensors', '.gguf') and not (destination / source.name).exists():
                    shutil.copy2(source, destination / source.name)

    if location.exists():
        location.rename(previous)
    try:
        history = previous / 'Data'
        if history.is_dir():
            history.rename(stage / 'Data')
        stage.rename(location)
    except OSError:
        if previous.is_dir():
            if (stage / 'Data').is_dir():
                (stage / 'Data').rename(previous / 'Data')
            previous.rename(location)
        raise

    if previous.is_dir():
        shutil.rmtree(previous, ignore_errors=True)

    script = (ROOT / 'tools' / 'register-laptop.ps1').read_text(encoding='utf-8')
    environment = os.environ | {'NOTHING_INSTALL_FOLDER': str(location)}
    run('powershell.exe', '-NoLogo', '-NoProfile', '-NonInteractive', '-Command', script, env=environment)
    print(f'Installed Nothing in {location}', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('mode', choices=('fetch', 'repair-models', 'install', 'install-laptop'),
                        default='install', nargs='?')
    mode = parser.parse_args().mode
    if mode == 'fetch':
        fetch_all()
    elif mode == 'repair-models':
        repair_models()
    else:
        install_desktop()
