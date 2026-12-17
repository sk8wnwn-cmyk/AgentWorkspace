"""Generate explicit WiX v4/v5 authoring from the reviewed self-contained publish folder."""
from pathlib import Path
import argparse
import hashlib
import sys
import uuid
import xml.etree.ElementTree as ET

root = Path(__file__).resolve().parents[1]
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--validation', action='store_true', help='Build isolated installer identity for integration tests.')
parser.add_argument('--bundle', action='store_true', help='Build the MSI owned by the EXE installer.')
args = parser.parse_args()
version = ET.parse(root / 'Directory.Build.props').findtext('.//Version')
identity = 'agentworkspace-validation' if args.validation else 'agentworkspace'
display_name = 'Agent Workspace Installer Validation' if args.validation else 'Agent Workspace'
menu_name = display_name
registry_key = 'Software\\AgentWorkspaceInstallerValidation' if args.validation else 'Software\\AgentWorkspace'
source = (root / f'artifacts/publish/AgentWorkspace-{version}-win-x64').resolve()
if not (source / 'AgentWorkspace.exe').exists() or (source / '.publishing-incomplete').exists():
    raise SystemExit('Publishing is incomplete.')
namespace = 'http://wixtoolset.org/schemas/v4/wxs'
ET.register_namespace('', namespace)
def element(parent, tag, **attributes):
    return ET.SubElement(parent, f'{{{namespace}}}{tag}', {k: str(v) for k, v in attributes.items()})
def identifier(prefix, value):
    return prefix + hashlib.sha256(value.lower().encode()).hexdigest()[:24]
wix = ET.Element(f'{{{namespace}}}Wix')
product_code = str(uuid.uuid5(uuid.NAMESPACE_URL, f'{identity}:product:{version}:win-x64')).upper()
upgrade_code = str(uuid.uuid5(uuid.NAMESPACE_URL, identity + ':upgrade')) if args.validation else '6FD310C3-717F-4BF3-853A-789D83D0C823'
package = element(wix, 'Package', Name=display_name, Manufacturer='Agent Workspace', Version=version, Language='2052', Codepage='936', Scope='perUser', ProductCode=product_code, UpgradeCode=upgrade_code, InstallerVersion='500')
element(package, 'MajorUpgrade', DowngradeErrorMessage='已安装更新版本的 Agent Workspace。', Schedule='afterInstallInitialize', IgnoreLanguage='yes')
element(package, 'Property', Id='ARPCOMMENTS', Value='原生桌面 AI 群组协作软件。卸载保留聊天、模型配置和产物。')
element(package, 'Property', Id='ARPPRODUCTICON', Value='AgentWorkspaceIcon')
element(package, 'Property', Id='INSTALLDESKTOPSHORTCUT', Value='1', Secure='yes')
element(package, 'Property', Id='WIXUI_INSTALLDIR', Value='INSTALLDIR')
element(package, 'Property', Id='WIXUI_EXITDIALOGOPTIONALCHECKBOXTEXT', Value='立即启动 Agent Workspace')
element(package, 'Property', Id='WIXUI_EXITDIALOGOPTIONALCHECKBOX', Value='1')
element(package, 'Property', Id='WIXUI_EXITDIALOGOPTIONALTEXT', Value='以后可从开始菜单打开 Agent Workspace。')
element(package, 'SetProperty', Id='ARPINSTALLLOCATION', Value='[INSTALLDIR]', After='CostFinalize', Sequence='execute')
element(package, 'Icon', Id='AgentWorkspaceIcon', SourceFile=str(root / 'packaging/assets/AgentWorkspace.ico'))
element(package, 'WixVariable', Id='WixUIDialogBmp', Value=str(root / 'packaging/assets/dialog.bmp'))
element(package, 'WixVariable', Id='WixUIBannerBmp', Value=str(root / 'packaging/assets/banner.bmp'))
element(package, 'UIRef', Id='AgentWorkspaceUI')
element(package, 'MediaTemplate', EmbedCab='yes', CompressionLevel='high')
base = element(package, 'StandardDirectory', Id='LocalAppDataFolder')
programs = element(base, 'Directory', Id='UserProgramsDirectory', Name='Programs')
install = element(programs, 'Directory', Id='INSTALLDIR', Name='AgentWorkspaceInstallerValidation' if args.validation else 'AgentWorkspace')
start_menu = element(package, 'StandardDirectory', Id='ProgramMenuFolder')
element(start_menu, 'Directory', Id='ApplicationProgramsFolder', Name=menu_name)
element(package, 'StandardDirectory', Id='DesktopFolder')
directory_map = {'.': install}
group = element(package, 'ComponentGroup', Id='ProductFiles')
main_file_id = None
count = 0
for file in sorted(source.rglob('*')):
    if not file.is_file() or file.suffix.lower() == '.pdb':
        continue
    relative = file.relative_to(source)
    parent = Path('.')
    for part in relative.parent.parts:
        child = parent / part
        if str(child) not in directory_map:
            directory_map[str(child)] = element(directory_map[str(parent)], 'Directory', Id=identifier('D_', str(child)), Name=part)
        parent = child
    directory = directory_map[str(relative.parent)]
    component_id = identifier('C_', str(relative))
    file_id = identifier('F_', str(relative))
    component = element(group, 'Component', Id=component_id, Directory=directory.attrib['Id'], Guid=str(uuid.uuid5(uuid.NAMESPACE_URL, identity + ':file:' + str(relative).lower())))
    element(component, 'File', Id=file_id, Source=str(file), Name=file.name, KeyPath='yes')
    if str(relative) == 'AgentWorkspace.exe':
        main_file_id = file_id
    count += 1
shortcut = element(group, 'Component', Id='ApplicationShortcuts', Directory='INSTALLDIR', Guid=str(uuid.uuid5(uuid.NAMESPACE_URL, identity + ':shortcuts:v2')))
element(shortcut, 'Shortcut', Id='StartMenuShortcut', Directory='ApplicationProgramsFolder', Name=display_name, Target=f'[#{main_file_id}]', WorkingDirectory='INSTALLDIR', Icon='AgentWorkspaceIcon')
if not args.bundle:
    element(shortcut, 'Shortcut', Id='UninstallShortcut', Directory='ApplicationProgramsFolder', Name='卸载 ' + display_name, Target='[System64Folder]msiexec.exe', Arguments='/x {' + product_code + '}', Description='移除程序，保留聊天记录、配置和产物。', Icon='AgentWorkspaceIcon')
element(shortcut, 'RemoveFolder', Id='RemoveApplicationProgramsFolder', Directory='ApplicationProgramsFolder', On='uninstall')
element(shortcut, 'RegistryValue', Root='HKCU', Key=registry_key, Name='Installed', Type='integer', Value='1', KeyPath='yes')
desktop = element(group, 'Component', Id='DesktopShortcutComponent', Directory='INSTALLDIR', Guid=str(uuid.uuid5(uuid.NAMESPACE_URL, identity + ':desktop')), Condition='INSTALLDESKTOPSHORTCUT = "1"')
element(desktop, 'Shortcut', Id='DesktopShortcut', Directory='DesktopFolder', Name=display_name, Target=f'[#{main_file_id}]', WorkingDirectory='INSTALLDIR', Icon='AgentWorkspaceIcon')
element(desktop, 'RegistryValue', Root='HKCU', Key=registry_key, Name='DesktopShortcut', Type='integer', Value='1', KeyPath='yes')
if args.validation:
    element(package, 'Property', Id='VALIDATIONDATADIR', Secure='yes')
element(package, 'CustomAction', Id='LaunchAgentWorkspace', FileRef=main_file_id, ExeCommand='--data "[VALIDATIONDATADIR]"' if args.validation else '', Execute='immediate', Return='asyncNoWait', Impersonate='yes')
feature = element(package, 'Feature', Id='MainFeature', Title='Agent Workspace', Level='1')
element(feature, 'ComponentGroupRef', Id='ProductFiles')
qualifier = ('.validation' if args.validation else '') + ('.bundle' if args.bundle else '')
target = root / f'packaging/AgentWorkspace{qualifier}.generated.wxs'
target.parent.mkdir(exist_ok=True)
ET.indent(wix, space='  ')
ET.ElementTree(wix).write(target, encoding='utf-8', xml_declaration=True)
(root / ('packaging/validation-product-code.txt' if args.validation else 'packaging/product-code.txt')).write_text(product_code, encoding='ascii')
print(f'Authored {count} files; product code {product_code}; {target}')
