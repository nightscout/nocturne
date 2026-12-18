#!/usr/bin/env python3
"""Compares two docker-format image archives by what a registry digest covers: the config and the
compressed layers.

Exits 1 when they differ and prints what: the config fields that differ, then for each layer that
differs the files in it whose bytes or metadata differ.
  usage: compare-image-archives.py <archive> <archive>
"""
import hashlib
import json
import sys
import tarfile


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def entries(layer):
    return {
        member.name: {
            "bytes": sha256(layer.extractfile(member).read()) if member.isfile() else None,
            "type": member.type,
            "mode": oct(member.mode),
            "owner": (member.uid, member.gid, member.uname, member.gname),
            "mtime": member.mtime,
            "link": member.linkname,
        }
        for member in layer
    }


def read(path):
    with tarfile.open(path) as archive:
        entry = json.load(archive.extractfile("manifest.json"))[0]
        config = archive.extractfile(entry["Config"]).read()
        layers = []
        for name in entry["Layers"]:
            digest = sha256(archive.extractfile(name).read())
            with tarfile.open(fileobj=archive.extractfile(name)) as layer:
                layers.append((digest, entries(layer)))
    return config, layers


def main(first_path, second_path):
    first_config, first_layers = read(first_path)
    second_config, second_layers = read(second_path)
    for path, config, layers in (
        (first_path, first_config, first_layers),
        (second_path, second_config, second_layers),
    ):
        print(f"{path}: config sha256:{sha256(config)}, layers {sha256(' '.join(d for d, _ in layers).encode())[:12]}")
    if first_config == second_config and [d for d, _ in first_layers] == [d for d, _ in second_layers]:
        return 0

    first_fields, second_fields = json.loads(first_config), json.loads(second_config)
    for field in sorted(set(first_fields) | set(second_fields)):
        if field != "rootfs" and first_fields.get(field) != second_fields.get(field):
            print(f"config field {field!r} differs:\n  {first_fields.get(field)}\n  {second_fields.get(field)}")
    if len(first_layers) != len(second_layers):
        print(f"layer count differs: {len(first_layers)} against {len(second_layers)}")
    for index, ((first_digest, first), (second_digest, second)) in enumerate(zip(first_layers, second_layers)):
        if first_digest == second_digest:
            continue
        print(f"layer {index} differs (sha256:{first_digest} against sha256:{second_digest}):")
        names = sorted(name for name in set(first) | set(second) if first.get(name) != second.get(name))
        for name in names:
            one, other = first.get(name), second.get(name)
            what = ", ".join(key for key in one if one[key] != other[key]) if one and other else "only in one image"
            print(f"  {name}: {what}")
        if not names:
            print("  the entries are equal: their order or the compression differs")
    return 1


if __name__ == "__main__":
    sys.exit(main(*sys.argv[1:3]))
