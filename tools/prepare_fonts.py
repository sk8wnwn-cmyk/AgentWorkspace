"""Fetch only the original vendor fonts needed to build the desktop application."""
from hashlib import sha256
from pathlib import Path
from shutil import copyfileobj
from tempfile import TemporaryFile
from urllib.request import urlopen
from zipfile import ZipFile
import argparse

ROOT = Path(__file__).resolve().parents[1]
DEST = ROOT / "src/AgentWorkspace.Desktop/Assets/Fonts"
PACKS = {
    "https://developer.huawei.com/images/download/next/HarmonyOS-Sans.zip": {
        "HarmonyOS Sans/HarmonyOS_SansSC/HarmonyOS_SansSC_Regular.ttf": "984cf609545acee8ef060780fb70fc3099b058c0553416331b6e863fdf7c26fa",
        "HarmonyOS Sans/HarmonyOS_SansSC/HarmonyOS_SansSC_Semibold.ttf": "794eaca447316607a98d46b9d3269271c285a19dfd26cad608e3e52368eb855e",
    },
    "https://hyperos.mi.com/font-download/MiSans.zip": {
        "MiSans/ttf/MiSans-Medium.ttf": "b03e98374e971594b0b7a9706d0704241f76e1b88556cdda79c5039ef8a638d1",
        "MiSans/ttf/MiSans-Semibold.ttf": "77c23f31ae124867778344970155a0c8d34a89897dedaab81aeee82ff00a4ce6",
    },
}


def prepare(check_only=False, archives=None):
    for url, faces in PACKS.items():
        missing = {}
        for member, digest in faces.items():
            target = DEST / Path(member).name
            if target.is_file():
                if sha256(target.read_bytes()).hexdigest() != digest:
                    raise SystemExit(f"Unexpected local font, not overwriting {target.name}")
            else:
                missing[member] = target
        if not missing:
            continue
        if check_only:
            raise SystemExit("Missing fonts. See docs/DEPLOYMENT.md and run python tools/prepare_fonts.py")
        with TemporaryFile() as tmp:
            if archives:
                source = (archives / url.rsplit('/', 1)[1]).open('rb')
            else:
                print("Downloading", url)
                source = urlopen(url, timeout=120)
            with source:
                copyfileobj(source, tmp)
            with ZipFile(tmp) as archive:
                for member, target in missing.items():
                    if archive.getinfo(member).file_size > 12 * 1024 * 1024:
                        raise SystemExit("Unexpected font size")
                    data = archive.read(member)
                    if sha256(data).hexdigest() != faces[member]:
                        raise SystemExit(f"Font changed upstream, review before updating {target.name}")
                    DEST.mkdir(parents=True, exist_ok=True)
                    with target.open("xb") as output:
                        output.write(data)
    print("Verified all four desktop font resources.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--check", action="store_true", help="Check installed files without downloading")
    parser.add_argument("--archives", type=Path, help="Use local HarmonyOS-Sans.zip and MiSans.zip instead")
    options = parser.parse_args()
    prepare(options.check, options.archives)
