"""Check restored Desktop dependencies and collect notices for a self-contained release."""

import argparse
import difflib
import json
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

root = Path(__file__).resolve().parents[1]
licenses = root / 'packaging/licenses'
desktop = root / 'src/RSMatrix.Desktop'
assets_file = desktop / 'obj/project.assets.json'
if not assets_file.is_file():
    sys.exit('Restore or build RSMatrix.Desktop before checking notices.')
assets = json.loads(assets_file.read_text(encoding='utf-8'))
framework, = assets['project']['frameworks']
packages = assets['libraries']


def package_path(relative):
    for folder in assets['packageFolders']:
        directory = Path(folder) / relative
        if directory.is_dir():
            return directory
    sys.exit(f'Missing restored package: {relative}')


def runtime_packages(target):
    for key, item in assets['targets'][target].items():
        if item['type'] != 'package' or '.NativeAssets.WebAssembly/' in key:
            continue
        if any(not path.endswith('/_._') for kind in ('runtime', 'native', 'runtimeTargets') for path in item.get(kind, {})):
            yield key, package_path(packages[key]['path'])


def package_notices(directory):
    for path in sorted(directory.iterdir()):
        if path.is_file() and path.stem.lower().replace('-', '') in ('license', 'licence', 'thirdpartynotices', 'notice'):
            yield path


def inventory():
    for key, directory in sorted(runtime_packages(framework)):
        spec = ET.parse(next(directory.glob('*.nuspec')))
        license = spec.findtext('.//{*}license') or 'UNKNOWN'
        files = [path.name for path in package_notices(directory)]
        yield ' '.join([key.split('/')[0], license, *files]) + '\n'


def write_notices(rid, output):
    target = f'{framework}/{rid}'
    if target not in assets['targets']:
        sys.exit(f'Publish Desktop for {rid} before collecting notices.')
    sections = {}

    def include(label, path):
        text = path.read_text(encoding='utf-8-sig').strip()
        if not text:
            sys.exit(f'Empty notice: {path}')
        sections.setdefault(text, []).append(label)

    include('RSMatrix', root / 'LICENSE')
    include('SDK dependencies', root / 'src/RSMatrix/THIRD-PARTY-NOTICES.txt')
    include('Noto Color Emoji', desktop / 'Assets/Fonts/NotoColorEmoji-OFL.txt')
    for name in ('AngleSharp', 'Avalonia', 'Avalonia-Notice', 'Inter', 'Kenney', 'Markdig', 'MicroCom', 'OtoLogic', 'Tmds.DBus'):
        include(name, licenses / f'{name}.txt')
    if rid == 'linux-x64':
        include('AppImage', licenses / 'AppImage.txt')

    # Runtime packs are downloads rather than normal entries in the NuGet dependency graph.
    name = f'Microsoft.NETCore.App.Runtime.{rid}'
    downloads = assets['project']['frameworks'][framework]['downloadDependencies']
    pack = next(item for item in downloads if item['name'] == name)
    version = pack['version'].strip('[]').split(',')[0]
    runtime = package_path(f'{name.lower()}/{version}')
    include(f'.NET {version} and Microsoft.Extensions', runtime / 'LICENSE.TXT')
    include(f'.NET {version}', runtime / 'THIRD-PARTY-NOTICES.TXT')

    reviewed_names = {line.split()[0] for line in reviewed}
    for key, directory in sorted(runtime_packages(target)):
        if key.split('/')[0] not in reviewed_names:
            sys.exit(f'Unreviewed package for {rid}: {key}')
        if key.startswith('BouncyCastle.Cryptography/'):
            continue  # Included with the SDK, along with its embedded components.
        for path in package_notices(directory):
            include(key, path)

    with output.open('w', encoding='utf-8') as stream:
        for text, labels in sections.items():
            print(' / '.join(labels), '=' * 72, text, '', sep='\n', file=stream)


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--inventory', action='store_true', help='Print the resolved package list for review')
parser.add_argument('--publish', nargs=2, metavar=('RID', 'OUTPUT'))
args = parser.parse_args()
resolved = list(inventory())
if args.inventory:
    sys.stdout.writelines(resolved)
    sys.exit()
reviewed = (licenses / 'packages.list').read_text().splitlines(keepends=True)
if reviewed != resolved:
    sys.stderr.writelines(difflib.unified_diff(reviewed, resolved, 'reviewed', 'restored'))
    sys.exit('Review changed licenses and notices. See packaging/licenses/README.md.')
if args.publish:
    write_notices(args.publish[0], Path(args.publish[1]))
