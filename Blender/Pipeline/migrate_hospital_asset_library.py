"""Migrate existing SimDM hospital assets into the repository-owned Asset Library.

This script deliberately never saves either source .blend.  It writes only derived
pack files under Blender/AssetLibrary/SimDM and a shared catalog file.  The legacy
Documents asset library stays untouched as a recovery source.

Usage:
  blender -b legacy_library.blend --python migrate_hospital_asset_library.py -- waitinghall --output ...
  blender -b Hospital_Modular_Room_Kit_v02.blend --python migrate_hospital_asset_library.py -- modular --output ...
"""

from __future__ import annotations

import argparse
import os
import sys
import uuid
from pathlib import Path

import bpy
from mathutils import Matrix


REPOSITORY_ROOT = Path(__file__).resolve().parents[2]
CATALOG_NAMESPACE = uuid.UUID("e8511f92-89ef-4fc9-883a-4f7d145064d9")
CANONICAL_CATEGORIES = ("Architecture", "Furniture", "Props", "Interactive", "Decals")

# These are the authoritative source roots used by the established v02 exporter.
MODULAR_ASSETS = (
    ("SM_Hospital_FloorTile_1x1", "SM_Hospital_FloorTile_1x1_Master", "Architecture", "Mesh"),
    ("SM_Hospital_WallBase_1x3", "SM_Hospital_Wall_1x3_Master", "Architecture", "Mesh"),
    ("SM_Hospital_WallLowerPanel_1x1x1p08", "SM_WallLowerPanel_1m_v02", "Architecture", "Mesh"),
    ("SM_Hospital_WallSeparator_1x1", "SM_WallSeparator_1m_v02", "Architecture", "Mesh"),
    ("SM_Hospital_DoorLintel_2p2", "SM_Hospital_DoorLintel_2m_Master", "Architecture", "Mesh"),
    ("SM_Hospital_DoorPost_0p16x2p4", "SM_Hospital_DoorPost_Master", "Architecture", "Mesh"),
    ("SM_Hospital_SlidingDoor_0p95x2p3", "SM_Hospital_SlidingDoor_0p95_Master", "Interactive", "Box"),
    ("SM_Hospital_DoorWindow_0p42x0p62", "SM_DoorWindow_Insert_Master", "Architecture", "None"),
    ("SM_Hospital_WallCornerCap_0p24x3p08", "SM_Hospital_WallCornerCap_0p24x3p08_Master", "Architecture", "Mesh"),
    ("SM_Hospital_WallTopCap_1x0p24x0p12", "SM_Hospital_WallTopCap_1x0p24x0p12_Master", "Architecture", "Mesh"),
    ("SM_Hospital_DoorThreshold_2x0p24x0p04", "SM_Hospital_DoorThreshold_2x0p24x0p04_Master", "Architecture", "Mesh"),
    ("SM_Hospital_EmergencyLightHousing_0p6x0p14x0p25", "SM_Hospital_EmergencyLightHousing_0p6x0p14x0p25_Master", "Architecture", "None"),
    ("SM_Hospital_EmergencyLightLens_0p42x0p04x0p12", "SM_Hospital_EmergencyLightLens_0p42x0p04x0p12_Master", "Props", "None"),
    ("SM_Hospital_LockerBank_4Door", "SM_Hospital_LockerBank_4Door_v01", "Props", "Box"),
    ("SM_Hospital_MedicalCase", "SM_Hospital_MedicalCase_v01", "Props", "Box"),
    ("SM_Hospital_OpenCardboardBox", "SM_Hospital_OpenCardboardBox_v01", "Props", "Box"),
)


def arguments():
    raw = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=("waitinghall", "modular"))
    parser.add_argument("--output", required=True)
    parser.add_argument("--catalog", required=True)
    return parser.parse_args(raw)


def canonical_category(category, technical_name):
    if category.startswith("Decals/") or technical_name.startswith("DECAL_"):
        return "Decals"
    if category == "Architecture":
        return "Architecture"
    if "Door" in technical_name or "门" in technical_name:
        return "Interactive"
    if category in {"Reception", "Seating"}:
        return "Furniture"
    return "Props"


def write_catalog(path):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    lines = ["VERSION 1", ""]
    for category in CANONICAL_CATEGORIES:
        catalog_id = uuid.uuid5(CATALOG_NAMESPACE, category)
        lines.append(f"{catalog_id}:{category}:{category}")
    temporary = path.with_suffix(path.suffix + ".tmp")
    temporary.write_text("\n".join(lines) + "\n", encoding="utf-8")
    os.replace(temporary, path)
    return {category: str(uuid.uuid5(CATALOG_NAMESPACE, category)) for category in CANONICAL_CATEGORIES}


def mark_asset(owner, category, technical_name, catalog_ids):
    owner["SIMDM_ReusableAsset"] = True
    owner["SIMDM_AssetCategory"] = category
    owner["SIMDM_TechnicalName"] = technical_name
    if not getattr(owner, "asset_data", None):
        owner.asset_mark()
    owner.asset_data.catalog_id = catalog_ids[category]
    owner.asset_data.author = "SimDM"
    owner.asset_data.description = f"SimDM {category}: {technical_name}"


def descendants(root):
    result, pending = [], list(root.children)
    while pending:
        item = pending.pop(0)
        result.append(item)
        pending.extend(item.children)
    return result


def duplicate_asset_collection(source_root, asset_id, category, catalog_ids):
    collection = bpy.data.collections.new("Asset_" + asset_id)
    copy_map = {}
    source_objects = [source_root] + descendants(source_root)
    for source in source_objects:
        duplicate = source.copy()
        if source.data and hasattr(source.data, "copy"):
            duplicate.data = source.data.copy()
        duplicate.animation_data_clear()
        collection.objects.link(duplicate)
        copy_map[source] = duplicate
    for source, duplicate in copy_map.items():
        duplicate.parent = copy_map.get(source.parent)
        duplicate.matrix_local = source.matrix_local.copy()
    root = copy_map[source_root]
    root.matrix_local = Matrix.Identity(4)
    mark_asset(root, category, asset_id, catalog_ids)
    mark_asset(collection, category, asset_id, catalog_ids)
    return collection


def atomic_library_write(output, datablocks):
    output = Path(output)
    output.parent.mkdir(parents=True, exist_ok=True)
    working = output.with_name(output.stem + ".working.blend")
    bpy.data.libraries.write(str(working), datablocks, path_remap="RELATIVE_ALL", fake_user=True, compress=True)
    os.replace(working, output)


def migrate_modular(output, catalog_ids):
    collections = []
    missing = []
    for asset_id, source_name, category, _ in MODULAR_ASSETS:
        source = bpy.data.objects.get(source_name)
        if source is None:
            missing.append(source_name)
            continue
        collections.append(duplicate_asset_collection(source, asset_id, category, catalog_ids))
    if missing:
        raise RuntimeError("Missing authoritative Modular v02 sources: " + ", ".join(missing))
    atomic_library_write(output, set(collections))
    return [(asset_id, category) for asset_id, _, category, _ in MODULAR_ASSETS]


def migrate_waitinghall(output, catalog_ids):
    # This process is started with the legacy common-library file, never the source room.
    asset_roots = [item for item in bpy.data.objects if getattr(item, "asset_data", None)]
    collections = [item for item in bpy.data.collections if getattr(item, "asset_data", None)]
    if len(asset_roots) != 26 or len(collections) != 26:
        raise RuntimeError(f"Expected 26 legacy object and collection assets; got {len(asset_roots)} / {len(collections)}")
    entries = []
    for owner in [*asset_roots, *collections]:
        technical_name = str(owner.get("SIMDM_TechnicalName", owner.name.removeprefix("资产_")))
        category = canonical_category(str(owner.get("SIMDM_AssetCategory", "Props")), technical_name)
        mark_asset(owner, category, technical_name, catalog_ids)
    for root in asset_roots:
        entries.append((str(root.get("SIMDM_TechnicalName", root.name)), str(root.get("SIMDM_AssetCategory"))))
    bpy.context.scene["SIMDM_ArtPipelinePackId"] = "HospitalWaitingHall10x10"
    bpy.context.scene["SIMDM_AssetLibraryMigration"] = "2026-08-24"
    # A direct derived save keeps object/collection references intact while avoiding any source overwrite.
    output = Path(output)
    output.parent.mkdir(parents=True, exist_ok=True)
    working = output.with_name(output.stem + ".working.blend")
    bpy.ops.wm.save_as_mainfile(filepath=str(working), check_existing=False, compress=True)
    os.replace(working, output)
    return entries


def main():
    args = arguments()
    catalog_ids = write_catalog(args.catalog)
    migrated = migrate_waitinghall(args.output, catalog_ids) if args.mode == "waitinghall" else migrate_modular(args.output, catalog_ids)
    print("SIMDM_ASSET_LIBRARY_MIGRATED=" + str(Path(args.output).resolve()))
    print("SIMDM_ASSET_LIBRARY_COUNT=" + str(len(migrated)))


if __name__ == "__main__":
    main()
