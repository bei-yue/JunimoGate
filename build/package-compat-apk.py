"""Package the independently compiled Core and Android modules and check all other 0.3.1 entries."""
import hashlib
import struct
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


def update_version(data):
    """Only replace the typed versionCode on the first binary XML element."""
    if struct.unpack_from("<HHI", data) != (3, 8, len(data)):
        raise ValueError("Invalid binary manifest")
    offset, resources = 8, ()
    while offset < len(data):
        kind, header, size = struct.unpack_from("<HHI", data, offset)
        if not 8 <= header <= size <= len(data) - offset:
            raise ValueError("Invalid XML chunk")
        start = offset + header
        if kind == 0x180:
            resources = struct.unpack_from(f"<{(size-header)//4}I", data, start)
        if kind == 0x102:
            first, step, count = struct.unpack_from("<HHH", data, start + 8)
            if step != 20 or first < 20 or start + first + step * count > offset + size:
                raise ValueError("Unexpected manifest layout")
            matches = []
            for n in range(count):
                pos = start + first + step * n
                _, name, raw, length, zero, value_type, value = struct.unpack_from("<IIIHBBI", data, pos)
                if name < len(resources) and resources[name] == 0x0101021B:
                    if (raw, length, zero, value_type, value) != (0xFFFFFFFF, 8, 0, 0x10, 11):
                        raise ValueError("Unexpected upstream versionCode")
                    matches.append(pos + 16)
            if len(matches) != 1:
                raise ValueError("Expected one versionCode")
            result = bytearray(data)
            struct.pack_into("<I", result, matches[0], 12)
            return bytes(result)
        offset += size
    raise ValueError("Missing manifest element")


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
        manifest = "AndroidManifest.xml"
        updated = update_version(source.read(manifest))
        if not modules.keys() <= names:
            raise ValueError("Missing original module")
        if mode == "assemble":
            with zipfile.ZipFile(stage / "unsigned.apk", "w") as target:
                for item in source.infolist():
                    if item.filename in names:
                        data = ((stage / Path(item.filename).name).read_bytes()
                                if item.filename in modules else source.read(item))
                        if item.filename == manifest:
                            data = updated
                        item.extra = b""  # zipalign will recreate local padding
                        target.writestr(item, data)
            return
        if mode != "verify":
            raise ValueError(mode)

        apk = stage / "JunimoGate-0.3.1-AI-arm64.apk"
        with zipfile.ZipFile(apk) as result:
            if entries(result) != names:
                raise ValueError("Unexpected change to the APK file list")
            if result.read(manifest) != updated:
                raise ValueError("Unexpected manifest change")
            for name in names - modules.keys() - {manifest}:
                if source.read(name) != result.read(name):
                    raise ValueError(f"Unexpected payload change in {name}")
            for name, dll in modules.items():
                wrapped = result.read(name)
                if checks["read_elf64_aarch64_section"](wrapped, "payload") != dll.read_bytes():
                    raise ValueError(f"Packaged ARM64 assembly differs from build output: {name}")

    expected = next(x for x in checks["expected_artifacts"]() if x.name == "app-release")
    report = checks["verify_artifact"](Path.cwd(), tools / "aapt", tools / "apksigner",
                                       replace(expected, name="AI-arm64", relative_path=str(apk)))
    if report["packageName"] != "org.junimogate.app" or report["versionCode"] != "12":
        raise ValueError("Unexpected update identity")
    report.update(path=apk.name, upstreamSha256=checks["sha256"](original),
                  changedEntries={name: checks["sha256"](dll) for name, dll in modules.items()},
                  unchangedEntries=len(names) - len(modules) - 1)
    report["changedEntries"][manifest] = hashlib.sha256(updated).hexdigest()
    (stage / "verification.json").write_text(json.dumps(report, indent=2) + "\n")


if __name__ == "__main__":
    main()
