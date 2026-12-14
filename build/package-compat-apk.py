"""Package the independently compiled Core and Android modules and check all other 0.3.1 entries."""
import json
import re
import runpy
import sys
import zipfile
from dataclasses import replace
from pathlib import Path

SIGNATURE = re.compile(r"META-INF/(?:MANIFEST\.MF|[^/]+\.(?:SF|RSA|DSA|EC))", re.I)


def entries(archive):
    names = archive.namelist()
    if len(set(names)) != len(names):
        raise ValueError("Duplicate APK entry")
    return {name for name in names if not SIGNATURE.fullmatch(name)}


def main():
    mode, stage_name, tools_name, android_name, core_name, app_name = sys.argv[1:]
    stage, tools = Path(stage_name), Path(tools_name)
    modules = {f"lib/arm64-v8a/lib_{dll.name}.so": dll for dll in map(Path, (android_name, core_name, app_name))}
    if set(x.name for x in modules.values()) != {"JunimoGate.Android.dll", "JunimoGate.Core.dll", "JunimoGate.App.dll"}:
        raise ValueError("Unexpected module selection")
    checks = runpy.run_path("build/verify-android-artifacts.py")
    original = Path("artifacts/upstream/original.apk")
    with zipfile.ZipFile(original) as source:
        names = entries(source)
        if not modules.keys() <= names:
            raise ValueError("Missing original module")
        if mode == "assemble":
            with zipfile.ZipFile(stage / "unsigned.apk", "w") as target:
                for item in source.infolist():
                    if item.filename in names:
                        data = ((stage / Path(item.filename).name).read_bytes()
                                if item.filename in modules else source.read(item))
                        item.extra = b""  # zipalign will recreate local padding
                        target.writestr(item, data)
            return
        if mode != "verify":
            raise ValueError(mode)

        apk = stage / "JunimoGate-0.3.1-channel245-arm64.apk"
        with zipfile.ZipFile(apk) as result:
            if entries(result) != names:
                raise ValueError("Unexpected change to the APK file list")
            for name in names - modules.keys():
                if source.read(name) != result.read(name):
                    raise ValueError(f"Unexpected payload change in {name}")
            for name, dll in modules.items():
                wrapped = result.read(name)
                if checks["read_elf64_aarch64_section"](wrapped, "payload") != dll.read_bytes():
                    raise ValueError(f"Packaged ARM64 assembly differs from build output: {name}")

    expected = next(x for x in checks["expected_artifacts"]() if x.name == "app-release")
    report = checks["verify_artifact"](Path.cwd(), tools / "aapt", tools / "apksigner",
                                       replace(expected, name="channel245-arm64", relative_path=str(apk)))
    report.update(path=apk.name, upstreamSha256=checks["sha256"](original),
                  changedEntries={name: checks["sha256"](dll) for name, dll in modules.items()},
                  unchangedEntries=len(names) - len(modules))
    (stage / "verification.json").write_text(json.dumps(report, indent=2) + "\n")


if __name__ == "__main__":
    main()
