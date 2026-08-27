"""Mark WaitingHall's paper/magazine palette as Asset-Library-only templates."""

import argparse
from pathlib import Path

import bpy


COLLECTION_NAMES = ("99_资产样板_纸张贴花", "TEMPLATE_DECAL_纸张贴花")
OBJECT_NAMES = (
    "DECAL_文件_01_挂号表",
    "DECAL_文件_02_候诊单",
    "DECAL_文件_03_检查表",
    "DECAL_文件_04_折叠说明单",
    "DECAL_杂志_01_自然旅行",
    "DECAL_杂志_02_家居生活",
    "DECAL_杂志_03_健康资讯",
    "DECAL_杂志_04_候诊读物",
)


def arguments():
    parser = argparse.ArgumentParser()
    parser.add_argument("--backup", required=True)
    argv = []
    if "--" in __import__("sys").argv:
        argv = __import__("sys").argv[__import__("sys").argv.index("--") + 1:]
    return parser.parse_args(argv)


def find_object(name):
    return (bpy.data.objects.get(name) or bpy.data.objects.get(template_name(name)) or
            bpy.data.objects.get("TEMPLATE_DECAL_" + name))


def template_name(name):
    return "TEMPLATE_DECAL_" + name.removeprefix("DECAL_")


def main():
    args = arguments()
    source = Path(bpy.data.filepath).resolve()
    if source.name != "Hospital_WaitingHall_10x10_v01.blend":
        raise RuntimeError(f"Unexpected source blend: {source}")
    backup = Path(args.backup).resolve()
    if backup.exists():
        raise RuntimeError(f"Backup already exists: {backup}")
    backup.parent.mkdir(parents=True, exist_ok=True)
    bpy.ops.wm.save_as_mainfile(filepath=str(backup), copy=True)

    collection = next((bpy.data.collections.get(name) for name in COLLECTION_NAMES
                       if bpy.data.collections.get(name)), None)
    if collection is None:
        raise RuntimeError("WaitingHall paper template collection is missing")
    collection.name = "TEMPLATE_DECAL_纸张贴花"
    collection["SIMDM_AssetRole"] = "TemplateDecal"
    collection["SIMDM_IncludeInRoom"] = False

    changed = []
    for original_name in OBJECT_NAMES:
        obj = find_object(original_name)
        if obj is None:
            raise RuntimeError(f"Template decal is missing: {original_name}")
        expected = template_name(original_name)
        if obj.name != expected:
            obj.name = expected
            changed.append(obj.name)
        obj["SIMDM_AssetRole"] = "TemplateDecal"
        obj["SIMDM_IncludeInRoom"] = False
        # The master remains independently exportable to Asset Library/Prefab.
        obj["SIMDM_ExportEnabled"] = True

    bpy.context.scene["SIMDM_DecalTemplateContract"] = "TEMPLATE_DECAL_v1"
    bpy.ops.wm.save_as_mainfile(filepath=str(source))
    print("SIMDM_TEMPLATE_DECALS=" + str(len(OBJECT_NAMES)))
    print("SIMDM_TEMPLATE_DECAL_RENAMED=" + str(len(changed)))
    print("SIMDM_TEMPLATE_DECAL_BACKUP=" + str(backup))


if __name__ == "__main__":
    main()
