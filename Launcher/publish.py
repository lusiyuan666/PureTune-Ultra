"""Build a single portable win-x64 release using the .NET 10 SDK and Zig 0.13."""
import argparse
import hashlib
from pathlib import Path
import shutil
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
APP = HERE.parent / "CloudLitePlayer"


def publish(work, mode):
    # Identical intermediate paths keep the managed assembly deterministic.
    # A fresh obj tree is essential: incremental publish may reuse the first apphost.
    obj = work / "artifacts"
    dest = work / mode
    subprocess.run([
        "dotnet", "publish", APP / "CloudLitePlayer.csproj", "-c", "Release",
        "-r", "win-x64", "--self-contained", "true", "--artifacts-path", obj, "-o", dest,
        "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true",
        # Map assemblies from disk. Runtime decompression pins a private copy for the whole session.
        "-p:EnableCompressionInSingleFile=false", "-p:DebugType=None", "-p:DebugSymbols=false",
        "-p:CETCompat=" + ("true" if mode == "Standard" else "false"),
    ], check=True)
    obj.rename(work / ("artifacts-" + mode))
    return (dest / "PureTune.exe").read_bytes()


def package(work, zig, normal, compat):
    # Share identical data as resources. Refuse a stale or divergent build.
    # The two SDK builds should differ only in the CET compatibility bit.
    if len(normal) != len(compat) or normal == compat:
        raise ValueError("Expected distinct, same-sized SDK apphosts")
    block = 65536
    start = next(i for i in range(0, len(normal), block)
                 if normal[i:i+block] != compat[i:i+block])
    end = start + block
    diff = [(a, b) for a, b in zip(normal[start:end], compat[start:end]) if a != b]
    if len(diff) != 1 or diff[0][0] != diff[0][1] + 1 or normal[end:] != compat[end:]:
        raise ValueError("Unexpected SDK differences, check the publish settings")

    (work / "head.bin").write_bytes(normal[:start])
    (work / "standard.bin").write_bytes(normal[start:end])
    (work / "compatible.bin").write_bytes(compat[start:end])
    (work / "tail.bin").write_bytes(normal[end:])
    with (work / "build.h").open("w", encoding="ascii") as header:
        print("#define PLAYER_SIZE", len(normal), file=header)
        for name, image in [("standard", normal), ("compatible", compat)]:
            digest = hashlib.sha256(image)
            print(name, digest.hexdigest())
            numbers = ", ".join(map(str, digest.digest()))
            print(f"static const BYTE {name}Hash[32] = {{{numbers}}};", file=header)

    for src in [APP / "Assets/app.ico", APP / "app.manifest", HERE / "launcher.rc", HERE / "launcher.c"]:
        shutil.copy(src, work)
    import os
    import xml.etree.ElementTree as ET
    project = ET.parse(APP / "CloudLitePlayer.csproj")
    version = project.findtext(".//Version")
    author = project.findtext(".//UltraAuthor")
    product = project.findtext(".//Product")
    if project.findtext(".//Edition") != "ultra":
        author, product = "i-han9", "PureTune"
    fields = {"VERSION": version, "NUMERIC": version.replace(".", ",") + ",0",
              "TITLE": product, "PUBLISHER": author,
              "COPYRIGHT": project.findtext(".//Copyright").replace("$(Company)", author),
              "BUILD": os.environ["BuildUTC"] + " " + os.environ["BuildCommit"]}
    template = (HERE / "launcher.rc").read_text(encoding="utf-8")
    for key, value in fields.items():
        template = template.replace("@" + key + "@", value)
    (work / "launcher.rc").write_text(template, encoding="utf-8")
    subprocess.run([zig, "rc", "/fo", "launcher.res", "launcher.rc"], cwd=work, check=True)
    subprocess.run([
        zig, "cc", "-target", "x86_64-windows-gnu", "-Os", "-s", "-municode",
        "-Wl,--subsystem,windows", "-Wall", "launcher.c", "launcher.res",
        "-lbcrypt", "-lshell32", "-o", "PureTune.exe",
    ], cwd=work, check=True)
    return work / "PureTune.exe"


def main():
    import os
    import datetime
    os.environ.setdefault("BuildUTC", datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"))
    os.environ.setdefault("BuildCommit", "local")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--zig", default="zig", help="Zig on PATH or absolute path to zig.exe")
    parser.add_argument("--output", type=Path, required=True, help="Output directory")
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="puretune-") as temp:
        work = Path(temp)
        standard = publish(work, "Standard")
        compatible = publish(work, "Compatible")
        result = package(work, args.zig, standard, compatible)
        print(shutil.copy(result, args.output))


if __name__ == "__main__":
    main()
