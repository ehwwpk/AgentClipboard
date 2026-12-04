"""Check an extracted Windows release against its SBOM, dependency digests and upstream notices."""
import argparse
import ctypes
import hashlib
import json
from pathlib import Path


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def validate(root, schema_dir):
    root = root.resolve(strict=True)
    bom = json.loads((root / "SBOM.cdx.json").read_bytes())
    files = json.loads((root / "BINARY-INVENTORY.json").read_bytes())["files"]
    sources = json.loads((root / "LICENSES" / "SOURCES.json").read_bytes())
    checks = []

    def checked(label, passed):
        if not passed:
            raise ValueError(label)
        checks.append(label)

    checked("CycloneDX version", bom["bomFormat"] == "CycloneDX" and bom["specVersion"] == "1.5")
    components = bom["components"] + [bom["metadata"]["component"]]
    refs = {comp["bom-ref"] for comp in components}
    checked("unique components and resolved dependency edges",
            len(refs) == len(components) and all(dep["ref"] in refs and set(dep["dependsOn"]) <= refs
                                                  for dep in bom["dependencies"]))
    checked("licenses on all components", all(comp["licenses"] for comp in components))
    checked("upstream notice texts match source hashes",
            all(Path(row["file"]).name == row["file"] and sha(root/"LICENSES"/row["file"]) == row["sha256"] for row in sources))
    actual = {p.relative_to(root).as_posix() for p in root.rglob("*") if p.is_file() and
              (p.suffix.lower() in (".dll", ".exe", ".pdb") or p.name in ("agentclip.deps.json", "agentclip.runtimeconfig.json"))}
    by_path = {row["path"]: row for row in files}
    checked("every shipped runtime file is inventoried exactly once", actual == set(by_path) and len(actual) == len(files))
    checked("all shipped runtime file SHA-256 hashes and sizes", all(
        sha(root / name) == row["sha256"] and (root / name).stat().st_size == row["bytes"] for name, row in by_path.items()))
    checked("Windows file-specific license exceptions", by_path["coreclr.dll"]["license"] == "LicenseRef-DotNet-Library"
            and all(by_path[name]["license"] == "LicenseRef-DotNet-Library"
                    for name in ("Microsoft.DiaSymReader.Native.amd64.dll", "vcruntime140_cor3.dll") if name in by_path))
    checked("native Windows imaging and stable launcher", {"agentclip-wic.dll", "agentclip-launcher.exe"} <= actual
            and not {"PresentationCore.dll", "PresentationFramework.dll", "wpfgfx_cor3.dll"} & actual)
    linked = [row for row in files if row.get("transformation") == "ILLink"]
    checked("trimmed managed assemblies identify their upstream input", bool(linked) and all(
        len(row["upstream_sha256"]) == 64 and row["upstream_sha256"] != row["sha256"] for row in linked))
    engine = by_path["e_sqlite3.dll"]["embeddedEngine"]
    native = ctypes.CDLL(str(root/"e_sqlite3.dll"))
    native.sqlite3_libversion.restype = native.sqlite3_sourceid.restype = ctypes.c_char_p
    checked("embedded SQLite version and source ID", native.sqlite3_libversion().decode() == engine["version"] and
            native.sqlite3_sourceid().decode() == engine["sourceId"] and any(
                c["name"] == "SQLite engine" and c["version"] == engine["version"] for c in components))
    if schema_dir:
        from jsonschema import Draft7Validator
        from referencing import Registry, Resource
        registry = Registry()
        for name in ("bom-1.5.schema.json", "spdx.schema.json", "jsf-0.82.schema.json"):
            schema = json.loads((schema_dir/name).read_bytes())
            resource = Resource.from_contents(schema)
            aliases = [schema["$id"], "http://cyclonedx.org/schema/"+name, "https://cyclonedx.org/schema/"+name]
            registry = registry.with_resources((key, resource) for key in aliases)
        spec = json.loads((schema_dir/"bom-1.5.schema.json").read_bytes())
        checked("official CycloneDX JSON Schema 1.5", Draft7Validator(spec, registry=registry).is_valid(bom))
    return {"status":"passed", "passed":len(checks), "checks":checks, "runtime_files":len(files),
            "components_excluding_application":len(components)-1, "upstream_license_and_notice_files":len(sources),
            "sqlite":engine, "sbom_sha256":sha(root/"SBOM.cdx.json"), "agentclip_dll_sha256":sha(root/"agentclip.dll")}


if __name__ == "__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("release_dir", type=Path)
    parser.add_argument("--evidence", type=Path)
    parser.add_argument("--schema-dir", type=Path, help="Local official CycloneDX 1.5 schema directory; requires jsonschema")
    args=parser.parse_args()
    result=validate(args.release_dir, args.schema_dir)
    if args.evidence:
        args.evidence.parent.mkdir(parents=True, exist_ok=True)
        args.evidence.write_text(json.dumps(result, indent=2)+"\n", encoding="utf-8")
    print(json.dumps(result, ensure_ascii=True))
