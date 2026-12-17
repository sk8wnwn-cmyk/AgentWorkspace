"""Collect actual production dependency versions and license files into a publish folder."""
from pathlib import Path
import json
import shutil
import sys
import xml.etree.ElementTree as ET
import urllib.request

root = Path(__file__).resolve().parents[1]
destination = Path(sys.argv[1]).resolve()
licenses = destination / 'licenses'
licenses.mkdir(exist_ok=True)
packages = {}
for lock in (root / 'src').glob('*/packages.lock.json'):
    for target in json.loads(lock.read_text(encoding='utf-8-sig'))['dependencies'].values():
        for name, item in target.items():
            if item.get('type') != 'Project' and 'resolved' in item:
                packages[name.lower()] = (name, item['resolved'])
for name in ('microsoft.netcore.app.runtime.win-x64', 'microsoft.windowsdesktop.app.runtime.win-x64'):
    packages[name] = (name, '10.0.15')
rows = []
manifest = []
standard_licenses = root / '.tools/license-texts'
standard_licenses.mkdir(exist_ok=True)
for key, (name, version) in sorted(packages.items()):
    folder = root / '.nuget/packages' / key / version
    spec = folder / f'{key}.nuspec'
    license_name = 'See shipped license file'
    copyright_text = ''
    if spec.exists():
        xml = ET.parse(spec)
        for node in xml.iter():
            if node.tag.rsplit('}', 1)[-1] == 'license':
                license_name = node.text or license_name
            if node.tag.rsplit('}', 1)[-1] == 'copyright':
                copyright_text = node.text or ''
    copied = []
    for path in folder.rglob('*') if folder.exists() else []:
        if path.is_file() and path.name.lower().replace('-', '').replace('_', '') in ('license', 'license.txt', 'license.md', 'license.rtf', 'thirdpartynotices.txt', 'notices.txt'):
            # Root/package legal texts only; don't recursively copy unrelated build source trees.
            target = licenses / f'{key}-{version}-{len(copied)}-{path.name}'
            shutil.copy2(path, target)
            copied.append(target.name)
    if key == 'markdig':
        markdig_license = root / 'packaging/Markdig-LICENSE.txt'
        shutil.copy2(markdig_license, licenses / markdig_license.name)
        copied.append(markdig_license.name)
    elif license_name in ('MIT', 'Apache-2.0', 'BSD-3-Clause', 'MS-RL'):
        standard = standard_licenses / f'{license_name}.txt'
        if not standard.exists():
            with urllib.request.urlopen(f'https://raw.githubusercontent.com/spdx/license-list-data/main/text/{license_name}.txt', timeout=30) as response:
                standard.write_bytes(response.read())
        shutil.copy2(standard, licenses / standard.name)
        copied.append(standard.name)
    if spec.exists():
        shutil.copy2(spec, licenses / f'{key}-{version}.nuspec')
    rows.append(f'| {name} | {version} | {license_name} | {copyright_text.replace("|", "/")} |')
    manifest.append({'id': name, 'version': version, 'license': license_name, 'copyright': copyright_text, 'legalFiles': copied})
ui_license = root / 'packaging/WIX-UI-LICENSE.txt'
ui_spec = root / 'packaging/WixUI-5.0.2.nuspec'
if not ui_license.exists() or not ui_spec.exists():
    raise SystemExit('Tracked WiX UI license/provenance is missing.')
shutil.copy2(ui_license, licenses / 'WIX-UI-5.0.2-LICENSE.txt')
shutil.copy2(ui_spec, licenses / ui_spec.name)
manifest.append({'id': 'WixToolset.UI.wixext', 'version': '5.0.2', 'license': 'MS-RL', 'scope': 'installer UI, not application runtime', 'copyright': 'Copyright (c) .NET Foundation and contributors. All rights reserved.', 'legalFiles': ['WIX-UI-5.0.2-LICENSE.txt', ui_spec.name]})
rows.append('| WixToolset.UI.wixext (installer UI) | 5.0.2 | MS-RL | Copyright (c) .NET Foundation and contributors. All rights reserved. |')
for name, version, license_name in [('Lucide', '1.77.0', 'ISC / MIT'), ('Fluent', '1.1.347', 'MIT'), ('Tabler', '3.52.0', 'MIT'), ('Heroicons', '2.2.0', 'MIT')]:
    filename = f'{name}-LICENSE.txt'
    shutil.copy2(root / 'packaging/icon-licenses' / filename, licenses / filename)
    rows.append(f'| {name} | {version} | {license_name} | See licenses/{filename} |')
    manifest.append({'id': name, 'version': version, 'license': license_name, 'scope': 'native UI icon artwork', 'legalFiles': [filename]})
for name, version, license_file, copyright_text in [
        ('HarmonyOS Sans SC', '2.400', 'HarmonyOS-Sans-License.txt', 'Copyright 2021-2025 Huawei Device Co., Ltd. All Rights Reserved.'),
        ('MiSans', '4.009', 'MiSans-License.pdf', 'Copyright © 2020-2025 Beijing Xiaomi Mobile Software Co.,Ltd. All Rights Reserved.')]:
    shutil.copyfile(root / 'packaging/font-licenses' / license_file, licenses / license_file)
    rows.append(f'| {name} | {version} | See licenses/{license_file} | {copyright_text} |')
    manifest.append({'id': name, 'version': version, 'license': 'Vendor font license', 'copyright': copyright_text,
                     'scope': 'embedded desktop font', 'legalFiles': [license_file]})
text = '# Third-party notices\n\nGenerated from actual production lock files and runtime packs, plus the installer UI extension. Test-only packages are excluded. Package copyright notices and full nuspec provenance are retained. Standard license texts are from the SPDX license-list-data repository; shipped package notices take precedence.\n\n| Component | Version | Declared license | Package copyright |\n| --- | --- | --- | --- |\n' + '\n'.join(rows)
text += '\n\n.NET/WPF runtime includes additional third-party notices in the licenses folder. This application uses HarmonyOS Sans SC and MiSans. The unmodified fonts embedded in the application are subject to the separate vendor agreements listed above.\n'
text += '\nInstaller UI upstream source: https://github.com/wixtoolset/wix/tree/v5.0.2 (package commit aa65968c419420d32e3e1b647aea0082f5ca5b78). The distribution folder also provides WixToolset-5.0.2-source.zip under the same MS-RL license. These upstream sources are unmodified.\n'
(destination / 'THIRD_PARTY_NOTICES.md').write_text(text, encoding='utf-8')
(licenses / 'manifest.json').write_text(json.dumps(manifest, indent=2), encoding='utf-8')
print(f'Collected {len(manifest)} distribution components and {sum(len(x["legalFiles"]) for x in manifest)} legal-file references.')
