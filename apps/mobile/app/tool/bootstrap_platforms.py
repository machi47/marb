"""Generate missing Flutter runner files using the exact lane 12 SDK.
Does not overwrite tracked platform overrides or app Dart sources.
Run before pub get/build in a clean checkout. No production signing.
"""
import json
import pathlib
import plistlib
import re
import shutil
import subprocess
import tempfile
from compose_features import compose

APP = pathlib.Path(__file__).resolve().parents[1]
SDK = "3.38.5"

def main():
    version = json.loads(subprocess.check_output(["flutter", "--version", "--machine"], text=True, timeout=120))
    if version.get("frameworkVersion") != SDK:
        raise SystemExit(f"Expected Flutter {SDK}; got {version.get('frameworkVersion')}")
    compose(APP)
    with tempfile.TemporaryDirectory(prefix="marb-runner-") as directory:
        temp = pathlib.Path(directory) / "marb_app"
        subprocess.run(["flutter","create","--no-pub","--platforms=android,ios","--org=dev.marb","--project-name=marb_app",str(temp)],check=True,timeout=300)
        for platform in ("android","ios"):
            source = temp / platform
            if not source.is_dir():
                raise RuntimeError(f"Flutter did not create {platform}")
            for f in source.rglob("*"):
                if f.is_file():
                    destination=APP/platform/f.relative_to(source)
                    if not destination.exists():
                        destination.parent.mkdir(parents=True,exist_ok=True)
                        shutil.copy2(f,destination)
    gradle = APP/"android/app/build.gradle.kts"
    content=gradle.read_text(encoding="utf-8")
    if "minSdk = flutter.minSdkVersion" in content:
        gradle.write_text(content.replace("minSdk = flutter.minSdkVersion","minSdk = maxOf(23, flutter.minSdkVersion)"),encoding="utf-8")
    elif not re.search(r"minSdk\s*=\s*maxOf\(23,\s*flutter\.minSdkVersion\)",content):
        raise RuntimeError("Review Android minSdk before building")
    manifest=(APP/"android/app/src/main/AndroidManifest.xml").read_text(encoding="utf-8")
    if 'android:allowBackup="false"' not in manifest or 'android:usesCleartextTraffic="false"' not in manifest:
        raise RuntimeError("Missing required secure Android manifest")
    info=APP/"ios/Runner/Info.plist"
    with info.open("rb") as stream:
        plist=plistlib.load(stream)
    plist["CFBundleDisplayName"]="Marb"
    plist["NSCameraUsageDescription"]="Marb scans one-time pairing invitations from your trusted server."
    plist["NSLocalNetworkUsageDescription"]="Marb connects to your own trusted household cloud."
    if plist.get("NSAppTransportSecurity",{}).get("NSAllowsArbitraryLoads"):
        raise RuntimeError("Unsafe ATS configuration")
    with info.open("wb") as stream:
        plistlib.dump(plist,stream)
    print("Generated missing Flutter platform files. No APK or signing performed.")

if __name__ == "__main__":
    main()
