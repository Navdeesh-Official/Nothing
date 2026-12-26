"""Build portable Windows x64 release archives from a clean staging directory."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import shutil
import tempfile
from xml.etree import ElementTree
from zipfile import ZipFile

import package


def build_archives(tag, launcher=None):
    project = package.ROOT / 'src/Nothing/Nothing.csproj'
    version = ElementTree.parse(project).findtext('PropertyGroup/Version')
    if tag != f'v{version}':
        raise ValueError(f'Expected v{version}, got {tag}')
    dotnet = Path(shutil.which('dotnet.exe')).parent
    output = package.ROOT / 'dist' / tag
    output.mkdir(parents=True, exist_ok=True)
    assets = [a for a in package.MANIFEST['engines'] if 'win-x64/' in a['target']]
    assets.extend(a for a in package.MANIFEST['redists'] if a['architecture'] == 'x64')
    with ThreadPoolExecutor(max_workers=3) as pool:
        list(pool.map(package.fetch, assets))

    sums = []
    with tempfile.TemporaryDirectory(dir=output) as tmp:
        stage = Path(tmp)
        package.publish(stage, dotnet, ['x64'])
        if launcher:
            shutil.copyfile(launcher, stage / 'Nothing.exe')
        else:
            package.build_launcher(stage)
        package.copy_notices(stage, dotnet)
        shutil.copyfile(package.ROOT / 'LICENSE', stage / 'LICENSE')
        (stage / 'Models').mkdir()
        shutil.copyfile(package.ASSETS / 'models.example.json', stage / 'Models/models.example.json')

        package.install_speech(stage)

        for suffix in ('-slim', ''):
            if not suffix:
                package.install_engines(stage, ['x64'])
            name = f'Nothing-{tag}-win-x64{suffix}'
            archive = Path(shutil.make_archive(str(output / name), 'zip', stage))
            with ZipFile(archive) as bundle:
                required = {'Nothing.exe', 'app/x64/Nothing.exe', 'app/x64/coreclr.dll',
                            'app/x64/System.IO.Hashing.dll', 'app/x64/zxing.dll', 'Models/models.example.json', 'LICENSE',
                            'engine/stt/whisper-server.exe', 'engine/stt/vcomp140.dll', 'engine/stt/msvcp140_codecvt_ids.dll',
                            f"engine/stt/{package.MANIFEST['speech_model']['name']}"}
                if not suffix:
                    required.update(f'engine/win-x64/{kind}/llama-server.exe' for kind in ('cpu', 'vulkan'))
                missing = required.difference(bundle.namelist())
                if missing or bundle.testzip() is not None:
                    raise RuntimeError(f'Invalid archive {name}, missing {missing}')
            sums.append(f'{package.digest(archive)}  {archive.name}')

        # Also publish the single-click self-contained WPF installer (NothingSetup.exe)
        setup_out = Path(tmp) / 'setup'
        setup_out.mkdir(parents=True, exist_ok=True)
        package.run(
            dotnet / 'dotnet.exe', 'publish',
            package.ROOT / 'src/Nothing.Setup/Nothing.Setup.csproj',
            '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
            '-o', setup_out,
        )
        setup_exe = output / 'NothingSetup.exe'
        shutil.copyfile(setup_out / 'NothingSetup.exe', setup_exe)
        sums.append(f'{package.digest(setup_exe)}  {setup_exe.name}')
    (output / 'SHA256SUMS.txt').write_text('\n'.join(sums) + '\n', encoding='ascii', newline='\n')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('tag')
    parser.add_argument('--launcher', type=Path, help='Use a separately built native launcher')
    args = parser.parse_args()
    build_archives(args.tag, args.launcher)
