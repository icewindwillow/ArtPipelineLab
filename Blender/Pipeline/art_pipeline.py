"""SimDM generic, profile-driven Blender asset pipeline.

Run inside Blender:
  blender -b source.blend --python art_pipeline.py -- audit ...
  blender -b source.blend --python art_pipeline.py -- execute ...

Audit never saves the source. Execute writes a derived .blend and stable exports.
"""

from __future__ import annotations

import argparse
import copy
import hashlib
import json
import math
import os
import re
import shutil
import struct
import sys
import time
import uuid
from collections import defaultdict
from pathlib import Path

import bpy
from mathutils import Vector

PIPELINE_DIRECTORY = Path(__file__).resolve().parent
if str(PIPELINE_DIRECTORY) not in sys.path:
    sys.path.insert(0, str(PIPELINE_DIRECTORY))
from asset_rasterizer import apply_groups as apply_rasterize_groups
from asset_rasterizer import audit_groups as audit_rasterize_groups


SCHEMA_VERSION = 1
REPOSITORY_ROOT = Path(__file__).resolve().parents[2]
# Shared by the migration tool and the regular pipeline.  Keep category UUIDs
# stable so packs authored at different times live in one Asset Browser tree.
CATALOG_NAMESPACE = uuid.UUID("e8511f92-7852-4a9f-a2f6-a08bc99f6c24")
BLOCKED_JOIN_TOKENS = ("door", "门扇", "抽屉", "decal", "贴花", "collider", "碰撞")
ASSET_LIBRARY_DIRECTORY = REPOSITORY_ROOT / "Blender" / "AssetLibrary" / "SimDM"
ASSET_LIBRARY_INDEX = ASSET_LIBRARY_DIRECTORY / ".simdm_asset_index.json"
PROCESSING_CACHE_VERSION = 12  # Hidden-collection evaluated material-slot contract


def parse_args():
    raw = sys.argv[sys.argv.index("--") + 1 :] if "--" in sys.argv else []
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest="command", required=True)
    audit = sub.add_parser("audit")
    audit.add_argument("--profile", required=True)
    audit.add_argument("--output", required=True)
    audit.add_argument("--thumbnails", required=True)
    audit.add_argument("--skip-reference-render", action="store_true",
                       help="Collect scene LookDev metadata but do not render its reference image.")
    execute = sub.add_parser("execute")
    execute.add_argument("--profile", required=True)
    execute.add_argument("--decision", required=True)
    execute.add_argument("--audit", required=True)
    execute.add_argument("--handoff", required=True)
    write_source = sub.add_parser("write-source")
    write_source.add_argument("--profile", required=True)
    write_source.add_argument("--decision", required=True)
    write_source.add_argument("--audit", required=True)
    write_source.add_argument("--backup", required=True)
    write_source.add_argument("--report", required=True)
    register = sub.add_parser("register-library")
    register.add_argument("--directory", required=True)
    return parser.parse_args(raw)


def load_json(path):
    return json.loads(Path(path).read_text(encoding="utf-8-sig"))


def write_json_atomic(path, value):
    target = Path(path)
    target.parent.mkdir(parents=True, exist_ok=True)
    temporary = target.with_suffix(target.suffix + ".tmp")
    temporary.write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding="utf-8")
    os.replace(temporary, target)


def repo_path(relative, must_exist=False):
    path = (REPOSITORY_ROOT / relative).resolve()
    if REPOSITORY_ROOT not in path.parents and path != REPOSITORY_ROOT:
        raise RuntimeError(f"Path escapes repository: {relative}")
    if must_exist and not path.exists():
        raise RuntimeError(f"Missing repository path: {relative}")
    return path


def sha256_file(path):
    digest = hashlib.sha256()
    with Path(path).open("rb") as stream:
        while chunk := stream.read(1024 * 1024):
            digest.update(chunk)
    return digest.hexdigest()


def round_values(values, digits=6):
    return [round(float(value), digits) for value in values]


def technical_name(obj):
    # SIMDM_TechnicalName was used by the legacy modular kit.  The localized
    # key is the current convention; accepting both makes migration non-lossy.
    return str(obj.get("SIMDM_技术名称", obj.get("SIMDM_TechnicalName", obj.name)))


def explicit_technical_name(obj):
    for key in ("SIMDM_AssetId", "SIMDM_技术名称", "SIMDM_TechnicalName"):
        value = obj.get(key)
        if value:
            return str(value)
    return None


def is_reusable_asset_root(obj):
    return bool(obj.get("SIMDM_ReusableAsset") or obj.get("SIMDM_可复用资产") or obj.get("SIMDM_资产基名"))


def clear_empty_reusable_root_markers(object_names):
    """Remove stale reusable markers from roots that contain no Mesh.

    These roots are deterministic cleanup candidates: keeping the marker makes
    discovery report them on every audit, but inventing geometry would change
    the asset. The approved writeback path removes only the metadata.
    """
    cleared = []
    for name in object_names or []:
        obj = bpy.data.objects.get(name)
        if obj is None or any(member.type == "MESH" for member in [obj] + descendants(obj)):
            continue
        removed = False
        for key in ("SIMDM_ReusableAsset", "SIMDM_可复用资产", "SIMDM_资产基名"):
            if key in obj:
                del obj[key]
                removed = True
        if removed:
            cleared.append(name)
    return cleared


def is_template_decal_root(obj):
    """A reusable Blender master that must never become a room placement."""
    if obj is None:
        return False
    if obj.name.startswith("TEMPLATE_DECAL_"):
        return True
    if str(obj.get("SIMDM_AssetRole", "")).strip() == "TemplateDecal":
        return True
    return any(collection.name.startswith("TEMPLATE_DECAL_") for collection in obj.users_collection)


def normalized_discovered_asset_id(value):
    value = re.sub(r"_v\d+$", "", str(value), flags=re.IGNORECASE)
    return value if re.fullmatch(r"[A-Za-z0-9_.-]+", value) else None


def normalized_asset_category(value):
    """Map artist subcategories onto the shared Asset Browser catalog roots."""
    category = str(value or "Props").strip().replace("\\", "/").split("/", 1)[0]
    allowed = {"Architecture", "Furniture", "Props", "Interactive", "Decals"}
    return category if category in allowed else "Props"


def discover_assets(profile):
    """Discover explicitly tagged reusable roots omitted from the Profile.

    Discovery never guesses from display names.  A root must carry both an
    explicit reusable marker and a stable ASCII technical ID.  This makes new
    artist-authored props enter audit/export automatically while keeping room
    helpers, lights and arbitrary Meshes outside the asset contract.
    """
    explicit = list(profile.get("assets", []))
    covered = set()
    for asset in explicit:
        _, members = asset_members(asset)
        covered.update(obj.name for obj in members)
    explicit_ids = {asset.get("assetId") for asset in explicit}
    discovered = []
    invalid = []
    for obj in sorted(bpy.data.objects, key=lambda item: item.name):
        if obj.name in covered or not is_reusable_asset_root(obj):
            continue
        if obj.parent is not None and is_reusable_asset_root(obj.parent):
            continue
        technical = explicit_technical_name(obj)
        asset_id = normalized_discovered_asset_id(technical) if technical else None
        if not asset_id:
            invalid.append({
                "object": obj.name,
                "reason": "可复用根缺少稳定 ASCII SIMDM_AssetId/技术名称",
            })
            continue
        if asset_id in explicit_ids or any(item["assetId"] == asset_id for item in discovered):
            invalid.append({"object": obj.name, "reason": f"自动发现 assetId 冲突：{asset_id}"})
            continue
        if not any(member.type == "MESH" for member in [obj] + descendants(obj)):
            invalid.append({"object": obj.name, "reason": "可复用根不含 Mesh"})
            continue
        discovered.append({
            "assetId": asset_id,
            "displayName": str(obj.get("SIMDM_DisplayName", obj.name)),
            "category": normalized_asset_category(
                obj.get("SIMDM_AssetCategory", obj.get("SIMDM_Category", "Props"))
            ),
            "sourceObject": obj.name,
            "exportMode": str(obj.get("SIMDM_ExportMode", "Hierarchy")),
            "modifierPolicy": str(obj.get("SIMDM_ModifierPolicy", "Keep")),
            "colliderPolicy": str(obj.get("SIMDM_ColliderPolicy", "None")),
            "includeInRoom": bool(obj.get("SIMDM_IncludeInRoom", True)) and not is_template_decal_root(obj),
            "joinGroups": [],
            "_templateDecal": is_template_decal_root(obj),
            "_discovered": True,
        })
    return discovered, invalid


def effective_assets(profile):
    discovered, _ = discover_assets(profile)
    result = []
    for source in list(profile.get("assets", [])) + discovered:
        asset = copy.deepcopy(source)
        root, _ = asset_members(asset)
        if isinstance(root, bpy.types.Object) and is_template_decal_root(root):
            asset["includeInRoom"] = False
            asset["_templateDecal"] = True
        result.append(asset)
    return result


def has_explicit_export_intent(obj):
    return any(key in obj and bool(obj[key]) for key in ("SIMDM_ExportEnabled", "export_enabled"))


def object_selector_aliases(obj):
    aliases = {obj.name, technical_name(obj)}
    for key in ("SIMDM_SourceTechnicalName", "SIMDM_技术名称", "SIMDM_TechnicalName"):
        value = obj.get(key)
        if value:
            aliases.add(str(value))
    return aliases


def find_object(selector):
    direct = bpy.data.objects.get(selector)
    if direct is not None:
        return direct
    matches = [obj for obj in bpy.data.objects if selector in object_selector_aliases(obj)]
    if len(matches) == 1:
        return matches[0]
    if len(matches) > 1:
        raise RuntimeError(f"Ambiguous technical object selector: {selector}")
    return None


def find_join_result(group):
    group_id = group.get("id")
    matches = [obj for obj in bpy.data.objects if str(obj.get("SIMDM_JoinGroupId", "")) == group_id]
    if len(matches) == 1:
        return matches[0]
    if len(matches) > 1:
        raise RuntimeError(f"Ambiguous joined result for group: {group_id}")
    return None


def descendants(root):
    result = []
    pending = list(root.children)
    while pending:
        obj = pending.pop(0)
        result.append(obj)
        pending.extend(obj.children)
    return result


def asset_members(asset):
    if asset.get("sourceObject"):
        root = find_object(asset["sourceObject"])
        if root is None:
            return None, []
        return root, [root] + descendants(root)
    collection = bpy.data.collections.get(asset.get("sourceCollection", ""))
    if collection is None:
        return None, []
    return collection, list(collection.all_objects)


def export_exclusion_reasons(obj, asset):
    """Return explicit export exclusions. Preview visibility is intentionally ignored."""
    reasons = []
    excluded_objects = set(asset.get("excludeObjects", []))
    excluded_collections = set(asset.get("excludeCollections", []))
    if obj.name in excluded_objects or technical_name(obj) in excluded_objects:
        reasons.append("Profile excludeObjects")
    if any(collection.name in excluded_collections for collection in obj.users_collection):
        reasons.append("Profile excludeCollections")
    if bool(obj.get("SIMDM_ExportExclude", False) or obj.get("export_exclude", False)):
        reasons.append("对象 export_exclude")
    for key in ("SIMDM_ExportEnabled", "export_enabled"):
        if key in obj and not bool(obj[key]):
            reasons.append(f"对象 {key}=False")
    for collection in obj.users_collection:
        if bool(collection.get("SIMDM_ExportExclude", False) or collection.get("export_exclude", False)):
            reasons.append(f"集合 {collection.name} export_exclude")
        for key in ("SIMDM_ExportEnabled", "export_enabled"):
            if key in collection and not bool(collection[key]):
                reasons.append(f"集合 {collection.name} {key}=False")
    return reasons


def exportable_asset_members(asset):
    root, members = asset_members(asset)
    if root is None:
        return None, [], {}
    member_names = {obj.name for obj in members}
    excluded = {}
    for obj in members:
        reasons = export_exclusion_reasons(obj, asset)
        parent = obj.parent
        while not reasons and parent is not None and parent.name in member_names:
            parent_reasons = export_exclusion_reasons(parent, asset)
            if parent_reasons:
                reasons.append(f"父对象 {parent.name} 已排除")
            parent = parent.parent
        if reasons:
            excluded[obj.name] = reasons
    exportable = [obj for obj in members if obj.name not in excluded]
    return root, exportable, excluded


def asset_geometry_record(asset):
    """Describe an asset hierarchy without its root placement or object display names."""
    root, members, _ = exportable_asset_members(asset)
    if root is None:
        raise RuntimeError(f"Missing asset source: {asset['assetId']}")
    object_root = root if isinstance(root, bpy.types.Object) else None
    root_inverse = object_root.matrix_world.inverted_safe() if object_root is not None else None
    member_names = {obj.name for obj in members}
    records = []
    for obj in members:
        matrix = root_inverse @ obj.matrix_world if root_inverse is not None else obj.matrix_world
        parent_chain = []
        parent = obj.parent
        while parent is not None and parent.name in member_names:
            parent_matrix = root_inverse @ parent.matrix_world if root_inverse is not None else parent.matrix_world
            parent_chain.append({
                "type": parent.type,
                "matrix": [round(float(value), 5) for row in parent_matrix for value in row],
            })
            parent = parent.parent
        records.append({
            "type": obj.type,
            "matrix": [round(float(value), 5) for row in matrix for value in row],
            "mesh": mesh_content_hash(obj) if obj.type == "MESH" else None,
            "materials": [slot.material.name if slot.material else None for slot in obj.material_slots],
            "childCount": sum(child.name in member_names for child in obj.children),
            "parentChain": parent_chain,
        })
    records.sort(key=lambda item: json.dumps(item, sort_keys=True, ensure_ascii=False))
    compatibility = {
        "category": asset.get("category", "Props"),
        "exportMode": asset.get("exportMode", "Hierarchy"),
        "modifierPolicy": asset.get("modifierPolicy", "Keep"),
        "colliderPolicy": asset.get("colliderPolicy", "None"),
    }
    return {"compatibility": compatibility, "objects": records}


def asset_geometry_hash(asset):
    payload = json.dumps(asset_geometry_record(asset), sort_keys=True, ensure_ascii=False)
    return hashlib.sha256(payload.encode("utf-8")).hexdigest()


def mesh_library_hash(obj):
    """Geometry identity for cross-file library matching, independent of names."""
    mesh = obj.data
    digest = hashlib.sha256()
    hash_text(digest, "SIMDM_LIBRARY_MESH_V1")
    hash_text(digest, (len(mesh.vertices), len(mesh.edges), len(mesh.loops), len(mesh.polygons)))
    for vertex in mesh.vertices:
        digest.update(struct.pack("<3f", *(round(float(x), 6) for x in vertex.co)))
    for edge in mesh.edges:
        hash_text(digest, tuple(edge.vertices))
    for polygon in mesh.polygons:
        hash_text(digest, tuple(mesh.loops[index].vertex_index for index in polygon.loop_indices))
        hash_text(digest, polygon.material_index)
    for layer in sorted(mesh.uv_layers, key=lambda item: item.name):
        hash_text(digest, ("UV", layer.name))
        for item in layer.data:
            digest.update(struct.pack("<2f", *(round(float(x), 6) for x in item.uv)))
    for attribute in sorted(mesh.color_attributes, key=lambda item: item.name):
        hash_text(digest, ("COLOR", attribute.name, attribute.domain, attribute.data_type))
        for item in attribute.data:
            color = getattr(item, "color", None)
            if color is not None:
                digest.update(struct.pack("<4f", *(round(float(x), 6) for x in color)))
    hash_text(digest, modifier_signature(obj))
    return digest.hexdigest()


def asset_library_record(asset):
    """Stable cross-file asset identity; material names never participate."""
    root, members, _ = exportable_asset_members(asset)
    if root is None:
        raise RuntimeError(f"Missing asset source: {asset['assetId']}")
    object_root = root if isinstance(root, bpy.types.Object) else None
    inverse = object_root.matrix_world.inverted_safe() if object_root else None
    records = []
    for obj in members:
        matrix = (inverse @ obj.matrix_world) if inverse else obj.matrix_world
        item = {"type": obj.type, "matrix": [round(float(v), 5) for row in matrix for v in row]}
        if obj.type == "MESH":
            item["geometryHash"] = mesh_library_hash(obj)
            item["materialFingerprints"] = [
                material_record(slot.material)["contentFingerprint"] if slot.material else None
                for slot in obj.material_slots]
            item["objectName"] = obj.name
        records.append(item)
    records.sort(key=lambda item: json.dumps(item, sort_keys=True, ensure_ascii=False))
    # Object display names are needed later to load the canonical Mesh, but
    # must not affect identity: different artists often name the same asset
    # differently.
    fingerprint_records = [{key: value for key, value in item.items() if key != "objectName"} for item in records]
    payload = {"category": asset.get("category", "Props"), "exportMode": asset.get("exportMode", "Hierarchy"), "objects": fingerprint_records}
    return {"fingerprint": hashlib.sha256(json.dumps(payload, sort_keys=True, ensure_ascii=False).encode("utf-8")).hexdigest(),
            "objects": [item for item in records if item["type"] == "MESH"]}


def load_asset_library_index():
    if not ASSET_LIBRARY_INDEX.exists():
        return {"schemaVersion": 1, "assets": [], "materials": []}
    index = load_json(ASSET_LIBRARY_INDEX)
    if index.get("schemaVersion") != 1:
        return {"schemaVersion": 1, "assets": [], "materials": []}
    index.setdefault("assets", [])
    index.setdefault("materials", [])
    return index


def library_material_duplicate_groups(profile, materials):
    """Find exact material datablocks in other repository Asset Library packs.

    Material identity is content-only, so multiple matches are not ambiguous:
    every candidate has already proven the same supported Principled response
    and texture bytes. A stable lexical rule selects the canonical datablock.
    """
    index = load_asset_library_index()
    local_by_fingerprint = defaultdict(list)
    for item in materials:
        if item.get("supported"):
            local_by_fingerprint[(
                item["contentFingerprint"], item.get("materialClass", "Unclassified")
            )].append(item["name"])
    groups = []
    for (fingerprint, material_class), source_names in sorted(local_by_fingerprint.items()):
        matches = [entry for entry in index.get("materials", [])
                   if entry.get("contentFingerprint") == fingerprint and
                   entry.get("materialClass", "Unclassified") == material_class and
                   entry.get("packId") != profile["packId"] and
                   entry.get("libraryBlend") and entry.get("materialName")]
        if not matches:
            continue
        matches.sort(key=lambda item: (
            str(item.get("libraryBlend", "")), str(item.get("packId", "")),
            str(item.get("materialName", ""))))
        canonical = matches[0]
        groups.append({
            "id": "library_material_exact_" + hashlib.sha1(
                f"{fingerprint}:{material_class}".encode("utf-8")).hexdigest()[:12],
            "fingerprint": fingerprint,
            "materialClass": material_class,
            "sourceMaterials": sorted(source_names),
            "members": sorted(source_names) + [
                f"{item['packId']}:{item['materialName']}" for item in matches],
            "canonical": canonical,
            "candidates": matches,
            "automatic": True,
            "reason": (
                "Principled 有效属性、贴图内容与映射完全一致；"
                "转换时自动链接稳定选定的 Blender Asset Library 材质，无需人工批准。"
            ),
        })
    return groups


def deleted_reference_impacts(rasterize_groups):
    """Look up missing Profile objects before deletion is synchronized."""
    assets = load_asset_library_index().get("assets", [])
    missing = {(group.get("id", ""), item.get("field", ""), item.get("object", ""))
               for group in rasterize_groups for item in group.get("missingReferences", [])
               if item.get("object")}
    impacts = []
    for group_id, field, object_name in sorted(missing):
        owners = []
        dependants = set()
        for entry in assets:
            if not any(item.get("objectName") == object_name for item in entry.get("objects", [])):
                continue
            reference = f"{entry.get('packId')}:{entry.get('assetId')}"
            owners.append({"reference": reference, "libraryBlend": entry.get("libraryBlend")})
            dependants.update(
                f"{candidate.get('packId')}:{candidate.get('assetId')}"
                for candidate in assets if candidate.get("canonicalReference") == reference)
        impacts.append({
            "groupId": group_id, "field": field, "object": object_name,
            "libraryOwners": owners, "canonicalDependants": sorted(dependants),
            "referenced": bool(owners or dependants),
        })
    return impacts


def library_duplicate_groups(profile):
    index = load_asset_library_index()
    groups = []
    for asset in effective_assets(profile):
        record = asset_library_record(asset)
        root, members, _ = exportable_asset_members(asset)
        existing_references = {
            str(obj.get("SIMDM_AssetLibraryReference", "")).strip()
            for obj in members if obj.type == "MESH" and
            str(obj.get("SIMDM_AssetLibraryReference", "")).strip()
        }
        matches = [entry for entry in index.get("assets", [])
                   if entry.get("fingerprint") == record["fingerprint"] and
                   not str(entry.get("canonicalReference", "")).strip() and
                   entry.get("packId") != profile["packId"]]
        # The index describes the last completed build, but a library file may
        # subsequently have been rebuilt as an alias of this very pack.  Never
        # offer a stale object-name snapshot as a canonical target: that used
        # to produce a checked review item which was silently skipped forever.
        validated = []
        for entry in matches:
            reference = f"{entry.get('packId')}:{entry.get('assetId')}"
            if existing_references == {reference}:
                continue
            library_file = repo_path(entry.get("libraryBlend", ""))
            expected_names = [item.get("objectName") for item in entry.get("objects", [])
                              if item.get("type") == "MESH" and item.get("objectName")]
            if not library_file.is_file() or not expected_names:
                continue
            try:
                with bpy.data.libraries.load(str(library_file), link=True) as (data_from, _):
                    available = set(data_from.objects)
                if all(name in available for name in expected_names):
                    validated.append(entry)
                else:
                    print(
                        "ART_PIPELINE_STALE_LIBRARY_INDEX=" +
                        f"{entry.get('packId')}:{entry.get('assetId')}:missing-objects")
            except Exception as error:
                print(
                    "ART_PIPELINE_STALE_LIBRARY_INDEX=" +
                    f"{entry.get('packId')}:{entry.get('assetId')}:{error}")
        matches = validated
        if matches:
            unique_candidate = len(matches) == 1
            groups.append({
                "id": "library_exact_" + hashlib.sha1((asset["assetId"] + record["fingerprint"]).encode("utf-8")).hexdigest()[:12],
                "assetId": asset["assetId"], "fingerprint": record["fingerprint"],
                "members": [asset["assetId"]] + [f"{item['packId']}:{item['assetId']}" for item in matches],
                "uniqueCandidate": unique_candidate,
                "reason": (
                    "几何、相对层级、有效材质属性和贴图内容完全一致，且只有一个候选；"
                    "已默认选中，执行后链接到统一 Blender Asset Library。"
                    if unique_candidate else
                    "几何、相对层级、有效材质属性和贴图内容完全一致，但命中多个候选；"
                    "需先明确统一资产，不能自动链接。"
                ),
                "candidates": matches,
            })
    return groups


def indexed_materials(profile):
    names = set()
    for asset in effective_assets(profile):
        _, members, _ = exportable_asset_members(asset)
        for obj in members:
            if obj.type == "MESH":
                names.update(material.name for material in obj.data.materials if material)
    return [bpy.data.materials[name] for name in sorted(names) if bpy.data.materials.get(name)]


def update_asset_library_index(profile):
    library = repo_path(profile["assetLibraryBlend"])
    # Fixtures and one-off exports may use a private library. They must not
    # pollute the repository-wide source of truth.
    if library.parent.resolve() != ASSET_LIBRARY_DIRECTORY.resolve():
        return
    index = load_asset_library_index()
    retained = [entry for entry in index.get("assets", []) if entry.get("packId") != profile["packId"]]
    retained_materials = [entry for entry in index.get("materials", [])
                          if entry.get("packId") != profile["packId"]]
    for asset in effective_assets(profile):
        record = asset_library_record(asset)
        root, _ = asset_members(asset)
        canonical_reference = (str(root.get("SIMDM_AssetLibraryReference", "")).strip()
                               if isinstance(root, bpy.types.Object) else "")
        entry = {"packId": profile["packId"], "assetId": asset["assetId"],
                 "category": asset.get("category", "Props"), "fingerprint": record["fingerprint"],
                 "libraryBlend": library.relative_to(REPOSITORY_ROOT).as_posix(),
                 "objects": record["objects"]}
        if canonical_reference:
            # Reused/alias assets remain searchable as provenance, but never
            # become canonical link targets. This prevents A -> B -> A cycles
            # when another pack audits the same content later.
            entry["canonicalReference"] = canonical_reference
        retained.append(entry)
    for material in indexed_materials(profile):
        # Linked materials already belong to another canonical library file;
        # do not re-register them as a new canonical and create provenance loops.
        if material.library is not None:
            continue
        record = material_record(material)
        if not record["supported"]:
            continue
        retained_materials.append({
            "packId": profile["packId"],
            "materialName": material.name,
            "contentFingerprint": record["contentFingerprint"],
            "materialClass": record.get("blenderMaterialClass") or "Unclassified",
            "libraryBlend": library.relative_to(REPOSITORY_ROOT).as_posix(),
        })
    write_json_atomic(ASSET_LIBRARY_INDEX, {
        "schemaVersion": 1,
        "generatedAtUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "assets": retained,
        "materials": retained_materials,
    })


def hash_text(digest, value):
    encoded = str(value).encode("utf-8", errors="surrogatepass")
    digest.update(struct.pack("<I", len(encoded)))
    digest.update(encoded)


def mesh_content_hash(obj):
    mesh = obj.data
    digest = hashlib.sha256()
    hash_text(digest, "SIMDM_MESH_V1")
    hash_text(digest, (len(mesh.vertices), len(mesh.edges), len(mesh.loops), len(mesh.polygons)))
    for vertex in mesh.vertices:
        digest.update(struct.pack("<3f", *(round(float(x), 6) for x in vertex.co)))
    for edge in mesh.edges:
        digest.update(struct.pack("<2I", *edge.vertices))
    for polygon in mesh.polygons:
        hash_text(digest, tuple(mesh.loops[index].vertex_index for index in polygon.loop_indices))
        hash_text(digest, polygon.material_index)
    for layer in sorted(mesh.uv_layers, key=lambda item: item.name):
        hash_text(digest, ("UV", layer.name))
        for item in layer.data:
            digest.update(struct.pack("<2f", *(round(float(x), 6) for x in item.uv)))
    for attribute in sorted(mesh.color_attributes, key=lambda item: item.name):
        hash_text(digest, ("COLOR", attribute.name, attribute.domain, attribute.data_type))
        for item in attribute.data:
            color = getattr(item, "color", None)
            if color is not None:
                digest.update(struct.pack("<4f", *(round(float(x), 6) for x in color)))
    hash_text(digest, [(slot.link, slot.material.name if slot.material else None) for slot in obj.material_slots])
    hash_text(digest, modifier_signature(obj))
    return digest.hexdigest()


def mesh_geometry_hash(obj):
    """Hash shareable Mesh data while intentionally excluding slot materials.

    Objects with this hash may share one Mesh datablock even when their
    effective materials differ, provided those materials are preserved as
    Object-linked slot overrides.
    """
    mesh = obj.data
    digest = hashlib.sha256()
    hash_text(digest, "SIMDM_MESH_GEOMETRY_V1")
    hash_text(digest, (len(mesh.vertices), len(mesh.edges), len(mesh.loops), len(mesh.polygons)))
    for vertex in mesh.vertices:
        digest.update(struct.pack("<3f", *(round(float(x), 6) for x in vertex.co)))
    for edge in mesh.edges:
        digest.update(struct.pack("<2I", *edge.vertices))
    for polygon in mesh.polygons:
        hash_text(digest, tuple(mesh.loops[index].vertex_index for index in polygon.loop_indices))
        hash_text(digest, polygon.material_index)
    for layer in sorted(mesh.uv_layers, key=lambda item: item.name):
        hash_text(digest, ("UV", layer.name))
        for item in layer.data:
            digest.update(struct.pack("<2f", *(round(float(x), 6) for x in item.uv)))
    for attribute in sorted(mesh.color_attributes, key=lambda item: item.name):
        hash_text(digest, ("COLOR", attribute.name, attribute.domain, attribute.data_type))
        for item in attribute.data:
            color = getattr(item, "color", None)
            if color is not None:
                digest.update(struct.pack("<4f", *(round(float(x), 6) for x in color)))
    hash_text(digest, modifier_signature(obj))
    return digest.hexdigest()


def modifier_signature(obj):
    result = []
    for modifier in obj.modifiers:
        record = {"type": modifier.type, "name": modifier.name}
        for field in ("width", "segments", "limit_method", "levels", "render_levels", "thickness", "offset"):
            if hasattr(modifier, field):
                value = getattr(modifier, field)
                record[field] = round(value, 6) if isinstance(value, float) else value
        result.append(record)
    return result


def join_block_reasons(obj):
    reasons = []
    lowered = (obj.name + " " + technical_name(obj)).lower()
    if any(token in lowered for token in BLOCKED_JOIN_TOKENS):
        reasons.append("名称表明它可能是门、抽屉、Decal 或碰撞代理")
    if obj.type != "MESH":
        reasons.append("不是 Mesh")
    if obj.type == "MESH" and getattr(obj.data, "shape_keys", None):
        reasons.append("包含 Shape Keys")
    if any(modifier.type in {"ARMATURE", "CLOTH", "SOFT_BODY"} for modifier in obj.modifiers):
        reasons.append("包含骨骼或模拟修改器")
    if obj.constraints:
        reasons.append("包含约束")
    if obj.animation_data:
        reasons.append("包含动画数据")
    if obj.get("SIMDM_NoJoin") or obj.get("SIMDM_ProtectUserTransform"):
        reasons.append("对象带有保护标记")
    return reasons


def object_record(obj):
    mesh = None
    if obj.type == "MESH":
        mesh = {
            "dataName": obj.data.name,
            "vertices": len(obj.data.vertices),
            "edges": len(obj.data.edges),
            "polygons": len(obj.data.polygons),
            "uvLayers": [layer.name for layer in obj.data.uv_layers],
            "materials": [slot.material.name if slot.material else None for slot in obj.material_slots],
            "contentHash": mesh_content_hash(obj),
        }
    return {
        "name": obj.name,
        "technicalName": technical_name(obj),
        "surfaceClass": custom_property_text(obj, ("SIMDM_SurfaceClass", "SIMDM_表面分类")),
        "templateDecal": is_template_decal_root(obj),
        "type": obj.type,
        "parent": obj.parent.name if obj.parent else None,
        "collections": [collection.name for collection in obj.users_collection],
        "location": round_values(obj.location),
        "rotationEuler": round_values(obj.rotation_euler),
        "scale": round_values(obj.scale),
        "dimensions": round_values(obj.dimensions),
        "hidden": bool(obj.hide_get() or obj.hide_viewport),
        "viewportHidden": bool(obj.hide_get() or obj.hide_viewport),
        "renderHidden": bool(obj.hide_render),
        "explicitExportEnabled": not bool(obj.get("SIMDM_ExportExclude", False) or obj.get("export_exclude", False)) and
                                 all(key not in obj or bool(obj[key]) for key in ("SIMDM_ExportEnabled", "export_enabled")),
        "assetMarked": bool(getattr(obj, "asset_data", None)),
        "reusable": bool(obj.get("SIMDM_ReusableAsset") or obj.get("SIMDM_可复用资产") or obj.get("SIMDM_资产基名")),
        "modifiers": modifier_signature(obj),
        "joinBlockedReasons": join_block_reasons(obj),
        "mesh": mesh,
    }


def material_record(material):
    supported = True
    reason = ""
    nodes = list(material.node_tree.nodes) if material.use_nodes and material.node_tree else []
    principled = next((node for node in nodes if node.type == "BSDF_PRINCIPLED"), None)
    image_nodes = [node for node in nodes if node.type == "TEX_IMAGE" and node.image]
    if material.use_nodes and principled is None and not image_nodes:
        supported = False
        reason = "节点图既没有 Principled BSDF，也没有可识别图像纹理"
    image_records = []
    for node in sorted(image_nodes, key=lambda item: item.name):
        path = bpy.path.abspath(node.image.filepath, library=node.image.library)
        image_records.append({
            "node": node.name,
            "path": path,
            "mappingScale": image_mapping_scale(node),
            # Content identity is deliberately independent of image file name.
            "contentSha256": sha256_file(path) if path and Path(path).is_file() else None,
        })
    def scalar(names, default):
        return round(float(input_default(principled, names, default)), 6)
    def color(names, default):
        return round_values(input_default(principled, names, default), 6)
    effective = {
        "shader": "Principled" if principled else "ImageOnly" if image_records else "Unsupported",
        "baseColor": color(("Base Color",), (0.8, 0.8, 0.8, 1.0)) if principled else None,
        "metallic": scalar(("Metallic",), 0.0) if principled else None,
        "roughness": scalar(("Roughness",), 0.5) if principled else None,
        "alpha": scalar(("Alpha",), 1.0) if principled else None,
        "emissionColor": color(("Emission Color", "Emission"), (0.0, 0.0, 0.0, 1.0)) if principled else None,
        "emissionStrength": scalar(("Emission Strength",), 0.0) if principled else None,
        "images": [{"contentSha256": item["contentSha256"],
                    "mappingScale": item["mappingScale"]} for item in image_records],
    }
    fingerprint = hashlib.sha256(json.dumps(effective, sort_keys=True).encode("utf-8")).hexdigest()
    return {
        "name": material.name,
        "blenderMaterialClass": custom_property_text(
            material, ("SIMDM_MaterialClass", "SIMDM_材质分类")),
        "supported": supported,
        "reason": reason,
        "nodeTypes": sorted({node.type for node in nodes}),
        "imagePaths": [item["path"] for item in image_records],
        "images": image_records,
        "effectiveProperties": effective,
        "contentFingerprint": fingerprint,
    }


def custom_property_text(owner, keys):
    """Read a stable, non-empty Blender custom-property string."""
    if owner is None:
        return None
    for key in keys:
        if key not in owner:
            continue
        value = str(owner.get(key, "")).strip()
        if value:
            return value
    return None


def material_usage_objects(profile):
    """Return exported Mesh users for each material, excluding preview-only noise."""
    users = defaultdict(dict)
    for asset in effective_assets(profile):
        _, members, _ = exportable_asset_members(asset)
        for obj in members:
            if obj.type != "MESH":
                continue
            for material in obj.data.materials:
                if material is not None:
                    users[material.name][obj.name] = obj
    return {name: list(objects.values()) for name, objects in users.items()}


def resolve_material_classifications(profile, material_names=None):
    """Resolve semantic material response from explicit Blender metadata.

    Profile overrides remain an intentional conversion override. Otherwise a
    Material datablock declaration is preferred over a Mesh-object declaration.
    Display names are never used as evidence. Mixed object declarations on one
    untagged Material are a blocker because Unity cannot assign two responses
    to the same exported material without splitting it first.
    """
    overrides = {item["sourceMaterial"]: item for item in profile.get("materialOverrides", [])}
    class_settings = profile.get("materialClasses", {})
    usage = material_usage_objects(profile)
    names = sorted(set(material_names if material_names is not None else usage.keys()))
    records = []
    blockers = []
    for name in names:
        material = bpy.data.materials.get(name)
        if material is None:
            continue
        override_class = str(overrides.get(name, {}).get("materialClass", "")).strip()
        material_class = custom_property_text(material, ("SIMDM_MaterialClass", "SIMDM_材质分类"))
        object_records = []
        object_classes = set()
        for obj in usage.get(name, []):
            value = custom_property_text(obj, ("SIMDM_SurfaceClass", "SIMDM_表面分类"))
            object_records.append({"object": obj.name, "surfaceClass": value})
            if value:
                object_classes.add(value)

        if override_class:
            effective = override_class
            provenance = "ProfileOverride"
        elif material_class:
            effective = material_class
            provenance = "BlenderMaterial"
        elif len(object_classes) == 1:
            effective = next(iter(object_classes))
            provenance = "BlenderObject"
        else:
            effective = "Unclassified"
            provenance = "Default"

        if not override_class and not material_class and len(object_classes) > 1:
            blockers.append(
                f"材质 {name} 被多个 Blender 表面分类共用（{', '.join(sorted(object_classes))}）；"
                "请拆分材质或在 Material 上设置 SIMDM_MaterialClass")
        if material_class and object_classes and any(value != material_class for value in object_classes):
            blockers.append(
                f"材质 {name} 的 SIMDM_MaterialClass={material_class} 与使用对象的 "
                f"SIMDM_SurfaceClass（{', '.join(sorted(object_classes))}）冲突")
        declared = [value for value in (override_class, material_class, *sorted(object_classes)) if value]
        unknown = sorted({value for value in declared if value not in class_settings})
        if unknown:
            blockers.append(
                f"材质 {name} 使用了未在 Profile materialClasses 定义的分类：{', '.join(unknown)}")
        records.append({
            "sourceMaterial": name,
            "materialClass": effective,
            "provenance": provenance,
            "profileOverride": override_class or None,
            "blenderMaterialClass": material_class,
            "objectDeclarations": object_records,
        })
    return records, sorted(set(blockers))


def persist_profile_material_class_metadata(profile):
    """One-time migration used by processed files and opt-in source writeback."""
    changed = []
    for override in profile.get("materialOverrides", []):
        material_class = str(override.get("materialClass", "")).strip()
        material = bpy.data.materials.get(override.get("sourceMaterial", ""))
        if not material_class or material is None:
            continue
        current = custom_property_text(material, ("SIMDM_MaterialClass", "SIMDM_材质分类"))
        if current and current != material_class:
            raise RuntimeError(
                f"Material {material.name} already declares SIMDM_MaterialClass={current}, "
                f"but Profile overrides it as {material_class}")
        if current != material_class:
            material["SIMDM_MaterialClass"] = material_class
            changed.append(material.name)
    return changed


def blender_to_unity_vector(value):
    """Match this pipeline's baked FBX placement: Blender (X,Y,Z) -> Unity (X,Z,Y)."""
    return [float(value.x), float(value.z), float(value.y)]


def extract_world_lookdev(scene):
    world = scene.world
    color = list(world.color) if world else [0.05, 0.05, 0.05]
    strength = 1.0
    environment_texture = None
    if world and world.use_nodes and world.node_tree:
        nodes = list(world.node_tree.nodes)
        background = next((node for node in nodes if node.type == "BACKGROUND"), None)
        if background:
            color = list(input_default(background, ("Color",), color))[:4]
            strength = float(input_default(background, ("Strength",), 1.0))
        environment = next((node for node in nodes if node.type == "TEX_ENVIRONMENT" and node.image), None)
        if environment:
            environment_texture = bpy.path.abspath(environment.image.filepath)
    return {"color": color[:4], "strength": strength, "environmentTexture": environment_texture}


def extract_camera_lookdev(scene):
    obj = scene.camera
    if obj is None or obj.type != "CAMERA":
        return None
    data = obj.data
    rotation = obj.matrix_world.to_quaternion()
    # Camera.angle_y and ortho_scale describe sensor/data properties, not
    # necessarily the projection Blender renders at the current resolution.
    # AUTO/HORIZONTAL sensor fit changes the effective vertical framing at
    # widescreen aspect ratios. view_frame(scene) is Blender's authoritative
    # post-fit frustum and also accounts for pixel aspect.
    frame = data.view_frame(scene=scene)
    frame_height = max(point.y for point in frame) - min(point.y for point in frame)
    frame_depth = sum(abs(point.z) for point in frame) / max(1, len(frame))
    effective_vertical_fov = math.degrees(2.0 * math.atan2(frame_height * 0.5, frame_depth))
    effective_ortho_size = frame_height * 0.5
    return {
        "name": obj.name,
        "projection": data.type,
        "position": blender_to_unity_vector(obj.matrix_world.translation),
        "forward": blender_to_unity_vector(rotation @ Vector((0, 0, -1))),
        "up": blender_to_unity_vector(rotation @ Vector((0, 1, 0))),
        "verticalFov": effective_vertical_fov,
        "orthoSize": effective_ortho_size,
        "nearClip": float(data.clip_start),
        "farClip": float(data.clip_end),
        "lensMm": float(data.lens),
        "sensorWidthMm": float(data.sensor_width),
        "shiftX": float(data.shift_x),
        "shiftY": float(data.shift_y),
    }


def extract_light_lookdev(obj):
    data = obj.data
    rotation = obj.matrix_world.to_quaternion()
    forward = rotation @ Vector((0, 0, -1))
    up = rotation @ Vector((0, 1, 0))
    return {
        "name": obj.name,
        "type": data.type,
        "position": blender_to_unity_vector(obj.matrix_world.translation),
        "forward": blender_to_unity_vector(forward),
        "up": blender_to_unity_vector(up),
        "color": list(data.color) + [1.0],
        "energyWatts": float(data.energy),
        "range": float(getattr(data, "cutoff_distance", 10.0) or 10.0),
        "size": float(getattr(data, "size", 0.0)),
        "sizeY": float(getattr(data, "size_y", getattr(data, "size", 0.0))),
        "shape": str(getattr(data, "shape", "")),
        "spotAngle": math.degrees(float(getattr(data, "spot_size", math.pi / 4))),
        "spotBlend": float(getattr(data, "spot_blend", 0.15)),
        "castShadow": bool(getattr(data, "use_shadow", True)),
        "previewHidden": bool(obj.hide_get() or obj.hide_viewport or obj.hide_render),
        "exportExcluded": bool(export_exclusion_reasons(obj, {})),
    }


def lookdev_material_record(material):
    nodes = list(material.node_tree.nodes) if material.use_nodes and material.node_tree else []
    principled = next((node for node in nodes if node.type == "BSDF_PRINCIPLED"), None)
    base = list(input_default(principled, ("Base Color",), material.diffuse_color))
    emission = list(input_default(principled, ("Emission Color", "Emission"), (0, 0, 0, 1)))
    return {
        "name": material.name,
        "baseColor": base[:4],
        "metallic": float(input_default(principled, ("Metallic",), material.metallic)),
        "roughness": float(input_default(principled, ("Roughness",), material.roughness)),
        "alpha": float(input_default(principled, ("Alpha",), base[3] if len(base) > 3 else 1.0)),
        "alphaMode": str(material.surface_render_method if hasattr(material, "surface_render_method") else material.blend_method),
        "emissionColor": emission[:4],
        "emissionStrength": float(input_default(principled, ("Emission Strength",), 0.0)),
        "doubleSided": not bool(getattr(material, "use_backface_culling", False)),
    }


def extract_lookdev(scene):
    view = scene.view_settings
    return {
        "render": {
            "engine": scene.render.engine,
            "width": int(scene.render.resolution_x * scene.render.resolution_percentage / 100),
            "height": int(scene.render.resolution_y * scene.render.resolution_percentage / 100),
            "filmTransparent": bool(scene.render.film_transparent),
        },
        "colorManagement": {
            "displayDevice": scene.display_settings.display_device,
            "viewTransform": view.view_transform,
            "look": view.look,
            "exposure": float(view.exposure),
            "gamma": float(view.gamma),
        },
        "camera": extract_camera_lookdev(scene),
        "world": extract_world_lookdev(scene),
        "lights": [extract_light_lookdev(obj) for obj in sorted(bpy.data.objects, key=lambda item: item.name)
                   if obj.type == "LIGHT"],
        "materials": [lookdev_material_record(material) for material in sorted(bpy.data.materials, key=lambda item: item.name)],
    }


def merge_lookdev_overrides(extracted, overrides):
    effective = copy.deepcopy(extracted)
    provenance = {}

    def seed(value, path=""):
        if isinstance(value, dict):
            for key, child in value.items():
                seed(child, f"{path}.{key}" if path else key)
        elif isinstance(value, list):
            for index, child in enumerate(value):
                seed(child, f"{path}[{index}]")
        else:
            provenance[path] = "Blender"

    def merge(target, source, path=""):
        for key, value in source.items():
            child_path = f"{path}.{key}" if path else key
            if isinstance(value, dict) and isinstance(target.get(key), dict):
                merge(target[key], value, child_path)
            else:
                target[key] = copy.deepcopy(value)
                provenance[child_path] = "override"

    seed(effective)
    merge(effective, overrides or {})
    return effective, provenance


def render_lookdev_reference(output, profile):
    scene = bpy.context.scene
    if scene.camera is None or not profile.get("lookdev", {}).get("captureReference", True):
        return None
    old_filepath = scene.render.filepath
    old_format = scene.render.image_settings.file_format
    old_percentage = scene.render.resolution_percentage
    maximum = max(64, int(profile.get("lookdev", {}).get("referenceMaxDimension", 1024)))
    largest = max(scene.render.resolution_x, scene.render.resolution_y, 1)
    try:
        scene.render.resolution_percentage = min(old_percentage, max(1, int(100 * maximum / largest)))
        scene.render.image_settings.file_format = "PNG"
        scene.render.filepath = str(output)
        Path(output).parent.mkdir(parents=True, exist_ok=True)
        bpy.ops.render.render(write_still=True)
        return str(Path(output).resolve()) if Path(output).exists() else None
    except Exception as error:
        print(f"[ArtPipeline] LookDev reference skipped: {error}")
        return None
    finally:
        scene.render.filepath = old_filepath
        scene.render.image_settings.file_format = old_format
        scene.render.resolution_percentage = old_percentage


def render_thumbnail(objects, output):
    if not objects:
        return False
    scene = bpy.context.scene
    old_camera = scene.camera
    old_engine = scene.render.engine
    old_resolution = (scene.render.resolution_x, scene.render.resolution_y, scene.render.resolution_percentage)
    old_film = scene.render.film_transparent
    old_filepath = scene.render.filepath
    hidden = {obj.name: obj.hide_render for obj in bpy.data.objects}
    camera_data = bpy.data.cameras.new("SIMDM_AuditCamera_Data")
    camera = bpy.data.objects.new("SIMDM_AuditCamera", camera_data)
    scene.collection.objects.link(camera)
    try:
        for obj in bpy.data.objects:
            obj.hide_render = obj not in objects
        points = [obj.matrix_world @ Vector(corner) for obj in objects if hasattr(obj, "bound_box") for corner in obj.bound_box]
        if not points:
            return False
        minimum = Vector((min(p.x for p in points), min(p.y for p in points), min(p.z for p in points)))
        maximum = Vector((max(p.x for p in points), max(p.y for p in points), max(p.z for p in points)))
        center = (minimum + maximum) / 2
        size = max((maximum - minimum).length, 0.5)
        camera.location = center + Vector((size * 0.9, -size * 1.25, size * 0.8))
        camera.rotation_euler = (center - camera.location).to_track_quat("-Z", "Y").to_euler()
        camera_data.type = "ORTHO"
        camera_data.ortho_scale = size * 1.15
        scene.camera = camera
        try:
            scene.render.engine = "BLENDER_WORKBENCH"
        except Exception:
            scene.render.engine = "BLENDER_EEVEE_NEXT"
        scene.render.resolution_x = 480
        scene.render.resolution_y = 300
        scene.render.resolution_percentage = 100
        scene.render.film_transparent = True
        scene.render.image_settings.file_format = "PNG"
        scene.render.filepath = str(output)
        Path(output).parent.mkdir(parents=True, exist_ok=True)
        bpy.ops.render.render(write_still=True)
        return Path(output).exists()
    except Exception as error:
        print(f"[ArtPipeline] Thumbnail skipped: {error}")
        return False
    finally:
        scene.camera = old_camera
        scene.render.engine = old_engine
        scene.render.resolution_x, scene.render.resolution_y, scene.render.resolution_percentage = old_resolution
        scene.render.film_transparent = old_film
        scene.render.filepath = old_filepath
        for name, value in hidden.items():
            obj = bpy.data.objects.get(name)
            if obj:
                obj.hide_render = value
        bpy.data.objects.remove(camera, do_unlink=True)
        if camera_data.users == 0:
            bpy.data.cameras.remove(camera_data)


def build_audit(profile, thumbnail_dir, capture_reference=True):
    objects = sorted(bpy.data.objects, key=lambda item: item.name)
    mesh_objects = [obj for obj in objects if obj.type == "MESH"]
    exact = defaultdict(list)
    signatures = defaultdict(list)
    for obj in mesh_objects:
        exact[mesh_content_hash(obj)].append(obj)
        signature = (
            len(obj.data.vertices), len(obj.data.edges), len(obj.data.polygons),
            tuple(round(float(value), 4) for value in obj.dimensions),
        )
        signatures[str(signature)].append(obj)

    exact_groups = []
    exact_member_sets = []
    thumb_root = Path(thumbnail_dir)
    for content_hash, members in sorted(exact.items(), key=lambda item: (-len(item[1]), item[0])):
        if len(members) < 2:
            continue
        # Multiple Objects intentionally reusing one Mesh datablock are already
        # normalized instances, not outstanding duplication work. Keep their
        # member set out of low-confidence candidates but do not ask the artist
        # to approve the same exact group on every audit.
        exact_member_sets.append(frozenset(obj.name for obj in members))
        if len({obj.data.as_pointer() for obj in members}) < 2:
            continue
        group_id = "exact_" + content_hash[:12]
        thumbnail = group_id + ".png"
        rendered = render_thumbnail([members[0]], thumb_root / thumbnail) if len(exact_groups) < 36 else False
        exact_groups.append({
            "id": group_id,
            "hash": content_hash,
            "members": [obj.name for obj in members],
            "canonical": members[0].name,
            "reason": "网格、拓扑、UV、颜色属性、材质槽和修改器签名完全一致",
            "thumbnail": thumbnail if rendered else None,
        })

    low_groups = []
    for signature, members in sorted(signatures.items(), key=lambda item: (-len(item[1]), item[0])):
        names = frozenset(obj.name for obj in members)
        # Already standardized instances intentionally share one datablock and
        # must never reappear as a coarse low-confidence candidate.
        if (len(members) < 2 or names in exact_member_sets or
                len({obj.data.as_pointer() for obj in members}) == 1):
            continue
        group_hash = hashlib.sha1(signature.encode("utf-8")).hexdigest()[:12]
        geometry_hashes = {mesh_geometry_hash(obj) for obj in members}
        material_slots = {
            json.dumps([(slot.link, slot.material.name if slot.material else None)
                        for slot in obj.material_slots], ensure_ascii=False)
            for obj in members
        }
        geometry_shareable = len(geometry_hashes) == 1
        preserve_materials = geometry_shareable and len(material_slots) > 1
        reason = (
            "几何、拓扑、UV、颜色属性和修改器完全一致；材质不同，可共享 Mesh 并保留 Object 级材质覆盖。"
            if preserve_materials else
            "几何、拓扑、UV、颜色属性、材质槽和修改器完全一致；可验证后共享 Mesh。"
            if geometry_shareable else
            "仅顶点/边/面数量与对象尺寸相同；标准化验证可能拒绝处理"
        )
        low_groups.append({
            "id": "candidate_" + group_hash,
            "members": [obj.name for obj in members],
            "reason": reason,
            "standardizationMode": (
                "SharedGeometryPreserveMaterials" if preserve_materials else
                "ExactSharedMesh" if geometry_shareable else
                "NeedsVerification"
            ),
            "geometryShareable": geometry_shareable,
            "thumbnail": None,
        })

    blocking = []
    rasterize_groups, rasterize_blockers = audit_rasterize_groups(profile)
    blocking.extend(rasterize_blockers)
    deletion_impacts = deleted_reference_impacts(rasterize_groups)
    exact_asset_groups = []
    assets_by_hash = defaultdict(list)
    asset_records = []
    mesh_count_contract_drifts = []
    empty_asset_contracts = []
    structural_warnings = []
    assets = effective_assets(profile)
    discovered_assets, invalid_discovered_assets = discover_assets(profile)
    reusable_metadata_cleanup_candidates = [
        item["object"] for item in invalid_discovered_assets
        if item.get("reason") == "可复用根不含 Mesh"
    ]
    for item in invalid_discovered_assets:
        issue = f"对象 {item['object']}：{item['reason']}"
        if item.get("reason") == "可复用根不含 Mesh":
            structural_warnings.append(issue + "；本次跳过，可清理残留可复用资产元数据")
        else:
            blocking.append(issue)
    for asset in assets:
        root, members, excluded = exportable_asset_members(asset)
        if root is not None:
            geometry_hash = asset_geometry_hash(asset)
            assets_by_hash[geometry_hash].append((asset, members))
            exported_meshes = [obj for obj in members if obj.type == "MESH"]
            export_curves = [obj for obj in members if obj.type == "CURVE"]
            convert_curves = bool(asset.get("convertCurves", False))
            if not exported_meshes and not (export_curves and convert_curves):
                empty_asset_contracts.append({
                    "assetId": asset["assetId"],
                    "source": asset.get("sourceObject") or asset.get("sourceCollection"),
                    "memberNames": [obj.name for obj in members],
                })
                structural_warnings.append(
                    f"资产 {asset['assetId']} 的源根节点存在，但没有可导出 Mesh")
            if export_curves and not convert_curves:
                blocking.append(
                    f"资产 {asset['assetId']} 含 {len(export_curves)} 个 Curve，但未显式启用 convertCurves")
            for curve in export_curves if convert_curves else []:
                if curve.animation_data or curve.constraints or getattr(curve.data, "shape_keys", None):
                    blocking.append(f"资产 {asset['assetId']} 的 Curve {curve.name} 含动画、约束或 Shape Keys，禁止自动转 Mesh")
            required = asset.get("requiredExportObjects", [])
            member_selectors = {value for obj in members for value in (obj.name, technical_name(obj))}
            missing_required = [name for name in required if name not in member_selectors]
            required_name_counts = asset.get("requiredNameCounts", [])
            missing_counts = []
            for contract in required_name_counts:
                prefix = contract.get("prefix", "")
                minimum = int(contract.get("minimum", 1))
                actual = sum(any(name.startswith(prefix) for name in (obj.name, technical_name(obj)))
                             for obj in members)
                if not prefix or actual < minimum:
                    missing_counts.append(f"{prefix or '<空前缀>'} {actual}/{minimum}")
            expected_mesh_count = asset.get("expectedMeshCount")
            if missing_required:
                blocking.append(f"资产 {asset['assetId']} 缺少必需导出对象：{', '.join(missing_required)}")
            if missing_counts:
                blocking.append(f"资产 {asset['assetId']} 结构件计数不足：{', '.join(missing_counts)}")
            if expected_mesh_count is not None and len(exported_meshes) != int(expected_mesh_count):
                mesh_count_contract_drifts.append({
                    "assetId": asset["assetId"],
                    "source": asset.get("sourceObject") or asset.get("sourceCollection"),
                    "expected": int(expected_mesh_count),
                    "actual": len(exported_meshes),
                    "changeKind": "Added" if len(exported_meshes) > int(expected_mesh_count) else "Removed",
                    "exportedMeshes": [obj.name for obj in exported_meshes],
                })
                blocking.append(
                    f"资产 {asset['assetId']} 导出 Mesh 数量 {len(exported_meshes)}，预期 {int(expected_mesh_count)}")
            asset_records.append({
                "assetId": asset["assetId"],
                "provenance": ("Blender TemplateDecal" if asset.get("_templateDecal") else
                               "Blender metadata" if asset.get("_discovered") else "Profile"),
                "source": asset.get("sourceObject") or asset.get("sourceCollection"),
                "includeInRoom": bool(asset.get("includeInRoom", True)),
                "templateDecal": bool(asset.get("_templateDecal", False)),
                "geometryHash": geometry_hash,
                "memberCount": len(members),
                "exportedMeshCount": len(exported_meshes),
                "curveCount": len(export_curves),
                "curvesScheduledForConversion": [obj.name for obj in export_curves] if convert_curves else [],
                "expectedMeshCount": expected_mesh_count,
                "requiredExportObjects": required,
                "requiredNameCounts": required_name_counts,
                "explicitlyExcluded": excluded,
                "previewHiddenButExported": [obj.name for obj in members
                                             if obj.hide_get() or obj.hide_viewport or obj.hide_render],
            })
    for content_hash, entries in sorted(assets_by_hash.items(), key=lambda item: (-len(item[1]), item[0])):
        if len(entries) < 2:
            continue
        group_id = "asset_exact_" + content_hash[:12]
        canonical_id = entries[0][0]["assetId"]
        already_canonicalized = all(
            isinstance(asset_members(asset)[0], bpy.types.Object) and
            str(asset_members(asset)[0].get("SIMDM_CanonicalAssetId", "")) == canonical_id
            for asset, _ in entries)
        thumbnail = group_id + ".png"
        rendered = render_thumbnail(entries[0][1], thumb_root / thumbnail) if len(exact_asset_groups) < 24 else False
        exact_asset_groups.append({
            "id": group_id,
            "hash": content_hash,
            "members": [asset["assetId"] for asset, _ in entries],
            "canonical": canonical_id,
            "alreadyCanonicalized": already_canonicalized,
            "requiresApproval": False,
            "reason": ("已写入规范资产别名；Unity 自动复用一个 Prefab" if already_canonicalized else
                       "复合资产层级、根节点内变换（1e-5 米容差）、Mesh、材质与导出策略一致；Unity 自动复用一个 Prefab"),
            "thumbnail": thumbnail if rendered else None,
        })

    covered_objects = set()
    for asset in assets:
        _, members = asset_members(asset)
        covered_objects.update(obj.name for obj in members)
    unclaimed_export_objects = []
    for obj in objects:
        if obj.name in covered_objects or obj.parent is not None or obj.type not in {"EMPTY", "MESH"}:
            continue
        if not has_explicit_export_intent(obj):
            continue
        if not any(member.type == "MESH" for member in [obj] + descendants(obj)):
            continue
        unclaimed_export_objects.append({
            "object": obj.name,
            "technicalName": explicit_technical_name(obj),
            "reason": "对象明确允许导出，但未归属 Profile 资产且未满足自动发现条件",
        })
    blocking.extend(f"未归属可导出对象：{item['object']}" for item in unclaimed_export_objects)

    join_groups = []
    for asset in assets:
        root, members = asset_members(asset)
        if root is None:
            selector = asset.get("sourceObject") or asset.get("sourceCollection")
            blocking.append(f"资产 {asset.get('assetId')} 找不到源：{selector}")
        for group in asset.get("joinGroups", []):
            existing_result = find_join_result(group)
            if existing_result is not None:
                join_groups.append({
                    "id": group["id"],
                    "assetId": asset["assetId"],
                    "objects": group.get("objects", []),
                    "resultName": existing_result.name,
                    "reason": "派生文件中已完成合并",
                    "blocked": False,
                    "alreadyJoined": True,
                })
                continue
            missing = [name for name in group.get("objects", []) if find_object(name) is None]
            blocked = []
            for name in group.get("objects", []):
                obj = find_object(name)
                if obj:
                    blocked.extend(f"{obj.name}: {reason}" for reason in join_block_reasons(obj))
            if missing:
                blocked.append("缺少对象：" + ", ".join(missing))
            join_groups.append({
                "id": group["id"],
                "assetId": asset["assetId"],
                "objects": group.get("objects", []),
                "resultName": group.get("resultName", ""),
                "reason": "；".join(blocked) if blocked else "Profile 显式声明的不可拆复合资产",
                "blocked": bool(blocked),
                "alreadyJoined": False,
            })
            blocking.extend(blocked)

    materials = [material_record(material) for material in sorted(bpy.data.materials, key=lambda item: item.name)]
    material_classifications, material_classification_blockers = resolve_material_classifications(profile)
    classifications_by_name = {item["sourceMaterial"]: item for item in material_classifications}
    for item in materials:
        classification = classifications_by_name.get(item["name"])
        if classification:
            item["materialClass"] = classification["materialClass"]
            item["materialClassProvenance"] = classification["provenance"]
    blocking.extend(material_classification_blockers)
    material_groups = defaultdict(list)
    for item in materials:
        if item["supported"]:
            material_groups[(
                item["contentFingerprint"], item.get("materialClass", "Unclassified")
            )].append(item["name"])
    exact_material_groups = [{
        "id": "material_exact_" + hashlib.sha1(
            f"{fingerprint}:{material_class}".encode("utf-8")).hexdigest()[:12],
        "hash": fingerprint, "materialClass": material_class,
        "canonical": names[0], "members": names,
        "reason": "有效 Principled 属性和贴图内容完全一致；名称不同不会阻止归一化。",
    } for (fingerprint, material_class), names in sorted(material_groups.items()) if len(names) > 1]
    fatal_issues = sorted(set(blocking))
    material_warnings = sorted(set(
        f"材质 {item['name']}：{item['reason']}" for item in materials if not item["supported"]))
    blocking.extend(material_warnings)
    extracted_lookdev = extract_lookdev(bpy.context.scene)
    effective_lookdev, lookdev_provenance = merge_lookdev_overrides(
        extracted_lookdev, profile.get("lookdevOverrides", {}))
    reference_render = (render_lookdev_reference(thumb_root / "lookdev_reference.png", profile)
                        if capture_reference else None)
    return {
        "schemaVersion": SCHEMA_VERSION,
        "packId": profile["packId"],
        "blendFile": bpy.data.filepath,
        "sourceSha256": sha256_file(bpy.data.filepath),
        "blenderVersion": bpy.app.version_string,
        "generatedAtUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "objectCount": len(objects),
        "meshCount": len(mesh_objects),
        "collectionCount": len(bpy.data.collections),
        "materialCount": len(bpy.data.materials),
        "modifierCount": sum(len(obj.modifiers) for obj in objects),
        "objects": [object_record(obj) for obj in objects],
        "materials": materials,
        "materialClassifications": material_classifications,
        "exactMaterialDuplicateGroups": exact_material_groups,
        "libraryMaterialDuplicateGroups": library_material_duplicate_groups(profile, materials),
        "exactDuplicateGroups": exact_groups,
        "exactAssetDuplicateGroups": exact_asset_groups,
        "libraryDuplicateGroups": library_duplicate_groups(profile),
        "assetRecords": asset_records,
        "meshCountContractDrifts": mesh_count_contract_drifts,
        "emptyAssetContracts": empty_asset_contracts,
        "structuralWarnings": structural_warnings,
        "discoveredAssets": discovered_assets,
        "invalidDiscoveredAssets": invalid_discovered_assets,
        "reusableMetadataCleanupCandidates": reusable_metadata_cleanup_candidates,
        "unclaimedExportObjects": unclaimed_export_objects,
        "lowConfidenceGroups": low_groups,
        "joinGroups": join_groups,
        "rasterizeGroups": rasterize_groups,
        "deletedReferenceImpacts": deletion_impacts,
        "fatalIssues": fatal_issues,
        "materialWarnings": material_warnings,
        "blockingIssues": sorted(set(blocking)),
        "lookdev": {
            "extracted": extracted_lookdev,
            "effective": effective_lookdev,
            "provenance": lookdev_provenance,
            "referenceRender": reference_render,
            "referenceSha256": sha256_file(reference_render) if reference_render else None,
        },
    }


def apply_exact_deduplication(audit, decision):
    """Normalize all exact Mesh datablocks; Object instances are retained."""
    groups = {group["id"]: group for group in audit.get("exactDuplicateGroups", [])}
    changed = 0
    orphan_candidates = set()
    # Exact data equality is safe to normalize automatically. The decision
    # field is accepted for compatibility with older approval manifests.
    for group_id in groups:
        group = groups.get(group_id)
        if not group:
            raise RuntimeError(f"Decision references unknown duplicate group: {group_id}")
        canonical = bpy.data.objects.get(group["canonical"])
        if canonical is None or canonical.type != "MESH":
            raise RuntimeError(f"Duplicate canonical object is missing: {group['canonical']}")
        expected_hash = group["hash"]
        for name in group["members"]:
            obj = bpy.data.objects.get(name)
            if obj is None or obj.type != "MESH" or mesh_content_hash(obj) != expected_hash:
                raise RuntimeError(f"Duplicate group changed since audit: {name}")
            if obj != canonical and obj.data != canonical.data:
                orphan_candidates.add(obj.data)
                obj.data = canonical.data
                changed += 1
    for mesh in orphan_candidates:
        if mesh.users == 0:
            bpy.data.meshes.remove(mesh)
    return changed


def mark_asset_duplicate_aliases(profile, audit):
    """Persist exact asset reuse without deleting placed Object roots."""
    assets = {asset["assetId"]: asset for asset in effective_assets(profile)}
    marked = []
    for group in audit.get("exactAssetDuplicateGroups", []):
        canonical_id = group["canonical"]
        for asset_id in group["members"]:
            asset = assets.get(asset_id)
            if asset is None:
                raise RuntimeError(f"Asset duplicate group changed since audit: {asset_id}")
            root, _ = asset_members(asset)
            if not isinstance(root, bpy.types.Object) or asset_geometry_hash(asset) != group["hash"]:
                raise RuntimeError(f"Asset duplicate group changed since audit: {asset_id}")
            root["SIMDM_CanonicalAssetId"] = canonical_id
            marked.append({"assetId": asset_id, "canonicalAssetId": canonical_id})
    return marked


def convert_profile_curves(profile):
    """Convert explicitly approved static asset Curves to Mesh in-place."""
    converted = []
    seen = set()
    selection = [obj.name for obj in bpy.context.selected_objects]
    active = bpy.context.view_layer.objects.active.name if bpy.context.view_layer.objects.active else None
    try:
        for asset in effective_assets(profile):
            if not bool(asset.get("convertCurves", False)):
                continue
            _, members, _ = exportable_asset_members(asset)
            for obj in list(members):
                if obj.type != "CURVE" or obj.as_pointer() in seen:
                    continue
                seen.add(obj.as_pointer())
                if obj.animation_data or obj.constraints or getattr(obj.data, "shape_keys", None):
                    raise RuntimeError(f"Curve {obj.name} contains animation, constraints or Shape Keys")
                hidden = (obj.hide_get(), obj.hide_viewport, obj.hide_render)
                bpy.ops.object.select_all(action="DESELECT")
                obj.hide_set(False)
                obj.hide_viewport = False
                obj.select_set(True)
                bpy.context.view_layer.objects.active = obj
                bpy.ops.object.convert(target="MESH")
                obj.hide_set(hidden[0])
                obj.hide_viewport = hidden[1]
                obj.hide_render = hidden[2]
                converted.append(obj.name)
    finally:
        bpy.ops.object.select_all(action="DESELECT")
        for name in selection:
            obj = bpy.data.objects.get(name)
            if obj and not obj.hide_get():
                obj.select_set(True)
        if active and bpy.data.objects.get(active):
            bpy.context.view_layer.objects.active = bpy.data.objects[active]
    return converted


def apply_exact_material_deduplication(audit):
    """Normalize supported exact materials without deleting Object instances."""
    changed = 0
    for group in audit.get("exactMaterialDuplicateGroups", []):
        canonical = bpy.data.materials.get(group["canonical"])
        if canonical is None:
            raise RuntimeError(f"Material canonical is missing: {group['canonical']}")
        expected = group["hash"]
        members = set(group["members"])
        for obj in bpy.data.objects:
            if obj.type != "MESH" or obj.data is None or obj.data.library is not None:
                continue
            for index, slot in enumerate(obj.material_slots):
                material = slot.material
                if (material and material != canonical and material.name in members and
                        material_record(material)["contentFingerprint"] == expected):
                    obj.data.materials[index] = canonical
                    changed += 1
        for name in group["members"]:
            material = bpy.data.materials.get(name)
            if material and material != canonical and material.users == 0:
                bpy.data.materials.remove(material)
    return changed


def apply_library_material_links(audit):
    """Replace exact local materials with canonical linked library datablocks.

    The audit contains no approval bit for this operation. Exact material
    identity is deterministic, and all approximate/unsupported materials are
    excluded before a group can be emitted.
    """
    linked = []
    changed = 0
    for group in audit.get("libraryMaterialDuplicateGroups", []):
        expected = group.get("fingerprint")
        canonical_record = group.get("canonical", {})
        library_file = repo_path(canonical_record.get("libraryBlend", ""), True)
        requested_name = canonical_record.get("materialName", "")
        if not expected or not requested_name:
            raise RuntimeError(f"Invalid Asset Library material group: {group.get('id', '')}")
        with bpy.data.libraries.load(str(library_file), link=True) as (data_from, data_to):
            if requested_name not in data_from.materials:
                raise RuntimeError(
                    f"Asset Library material {requested_name} is missing from {library_file.name}")
            data_to.materials = [requested_name]
        canonical = data_to.materials[0] if data_to.materials else None
        if canonical is None or material_record(canonical)["contentFingerprint"] != expected:
            raise RuntimeError(
                f"Asset Library material {requested_name} changed since audit")
        local_candidates = []
        for obj in bpy.data.objects:
            if obj.type != "MESH" or obj.data is None or obj.data.library is not None:
                continue
            for index, slot in enumerate(obj.material_slots):
                material = slot.material
                if material is None or material == canonical:
                    continue
                if material_record(material)["contentFingerprint"] == expected:
                    local_candidates.append(material)
                    obj.data.materials[index] = canonical
                    changed += 1
        for material in set(local_candidates):
            if material.users == 0 and material.library is None:
                bpy.data.materials.remove(material)
        linked.append({
            "groupId": group["id"],
            "fingerprint": expected,
            "sourceMaterials": group.get("sourceMaterials", []),
            "canonicalReference": (
                f"{canonical_record.get('packId')}:{canonical_record.get('materialName')}"),
            "libraryBlend": canonical_record.get("libraryBlend"),
            "replacedSlotCount": len(local_candidates),
        })
    return changed, linked


def apply_library_mesh_links(profile, audit, decision):
    """Replace confirmed exact matches with linked library Mesh datablocks.

    This runs only in the derived file. Object transforms, hierarchy and count
    stay local; only the reusable geometry/material data becomes a Blender
    library reference. Ambiguous mappings stop instead of guessing.
    """
    groups = {group["id"]: group for group in audit.get("libraryDuplicateGroups", [])}
    assets = {asset["assetId"]: asset for asset in effective_assets(profile)}
    linked_assets = []
    for group_id in decision.get("approvedLibraryDuplicateGroups", []):
        group = groups.get(group_id)
        if not group:
            raise RuntimeError(f"Decision references unknown asset-library duplicate group: {group_id}")
        asset = assets.get(group["assetId"])
        candidates = group.get("candidates", [])
        if asset is None or len(candidates) != 1:
            raise RuntimeError(f"Asset-library link {group_id} requires exactly one canonical candidate")
        candidate = candidates[0]
        if str(candidate.get("canonicalReference", "")).strip():
            raise RuntimeError(f"Asset-library link {group_id} targets an alias instead of a canonical asset")
        library_file = repo_path(candidate["libraryBlend"], True)
        remote_by_key = defaultdict(list)
        for item in candidate.get("objects", []):
            key = (item.get("geometryHash"), tuple(item.get("materialFingerprints", [])), tuple(item.get("matrix", [])))
            remote_by_key[key].append(item.get("objectName"))
        root, members, _ = exportable_asset_members(asset)
        inverse = root.matrix_world.inverted_safe() if isinstance(root, bpy.types.Object) else None
        local_meshes = [obj for obj in members if obj.type == "MESH"]
        mappings = []
        for obj in local_meshes:
            matrix = (inverse @ obj.matrix_world) if inverse else obj.matrix_world
            key = (mesh_library_hash(obj), tuple(material_record(slot.material)["contentFingerprint"] if slot.material else None
                                                    for slot in obj.material_slots),
                   tuple(round(float(value), 5) for row in matrix for value in row))
            names = remote_by_key.get(key, [])
            if len(names) != 1:
                raise RuntimeError(f"Asset-library link {group_id} cannot uniquely map mesh {obj.name}")
            expected_materials = tuple(material_record(slot.material)["contentFingerprint"] if slot.material else None
                                       for slot in obj.material_slots)
            mappings.append((obj, names[0], expected_materials))
        with bpy.data.libraries.load(str(library_file), link=True) as (data_from, data_to):
            available = set(data_from.objects)
            requested = [name for _, name, _ in mappings]
            missing = [name for name in requested if name not in available]
            data_to.objects = [] if missing else requested
        if missing:
            raise RuntimeError(
                f"Asset-library link {group_id} is stale; canonical objects are missing: " +
                ", ".join(missing))
        linked_objects = {obj.name: obj for obj in data_to.objects if obj is not None}
        resolved = []
        invalid_reason = None
        for local, remote_name, expected_materials in mappings:
            remote = linked_objects.get(remote_name)
            if remote is None or remote.type != "MESH" or remote.data is None:
                invalid_reason = f"failed-to-load:{remote_name}"
                break
            actual_materials = tuple(material_record(slot.material)["contentFingerprint"] if slot.material else None
                                     for slot in remote.material_slots)
            if actual_materials != expected_materials:
                invalid_reason = f"material-slots-changed:{remote_name}"
                break
            resolved.append((local, remote))
        if invalid_reason:
            raise RuntimeError(
                f"Asset-library link {group_id} failed exact validation: {invalid_reason}")
        for local, remote in resolved:
            local.data = remote.data
            local["SIMDM_AssetLibraryReference"] = f"{candidate['packId']}:{candidate['assetId']}"
        linked_assets.append(asset["assetId"])
    return linked_assets


def apply_join_groups(profile, decision):
    approved = set(decision.get("approvedJoinGroups", []))
    joined = []
    for asset in effective_assets(profile):
        for group in asset.get("joinGroups", []):
            if group["id"] not in approved:
                continue
            existing_result = find_join_result(group)
            if existing_result is not None:
                joined.append(group["id"])
                continue
            objects = [find_object(name) for name in group.get("objects", [])]
            if any(obj is None for obj in objects):
                raise RuntimeError(f"Join group {group['id']} has missing objects")
            mesh_objects = [obj for obj in objects if obj.type == "MESH"]
            reasons = [reason for obj in mesh_objects for reason in join_block_reasons(obj)]
            if reasons:
                raise RuntimeError(f"Join group {group['id']} is blocked: {'; '.join(reasons)}")
            for obj in mesh_objects:
                # Exact deduplication may have made this component share its
                # Mesh with placements outside the Join group. Join and
                # modifier application mutate Mesh data, so isolate every
                # participating object first and leave external instances
                # untouched.
                if obj.data is not None and obj.data.users > 1:
                    obj.data = obj.data.copy()
                bpy.ops.object.select_all(action="DESELECT")
                obj.hide_set(False)
                obj.hide_viewport = False
                obj.select_set(True)
                bpy.context.view_layer.objects.active = obj
                for modifier in list(obj.modifiers):
                    bpy.ops.object.modifier_apply(modifier=modifier.name)
            bpy.ops.object.select_all(action="DESELECT")
            for obj in mesh_objects:
                obj.select_set(True)
            active = mesh_objects[0]
            bpy.context.view_layer.objects.active = active
            bpy.ops.object.join()
            active.name = group.get("resultName") or active.name
            active["SIMDM_JoinGroupId"] = group["id"]
            active["SIMDM_OwnerAssetId"] = asset["assetId"]
            joined.append(group["id"])
    return joined


def ensure_asset_metadata(profile):
    marked = []
    for asset in effective_assets(profile):
        root, members = asset_members(asset)
        if root is None:
            raise RuntimeError(f"Missing asset source: {asset['assetId']}")
        original_technical_name = technical_name(root)
        if original_technical_name not in (root.name, asset["assetId"]):
            root["SIMDM_SourceTechnicalName"] = original_technical_name
        root["SIMDM_AssetId"] = asset["assetId"]
        root["SIMDM_技术名称"] = asset["assetId"]
        root["SIMDM_TechnicalName"] = asset["assetId"]
        root["SIMDM_Category"] = asset.get("category", "Props")
        root["SIMDM_ColliderPolicy"] = asset.get("colliderPolicy", "None")
        root["SIMDM_ExportMode"] = asset.get("exportMode", "Hierarchy")
        if hasattr(root, "asset_mark"):
            root.asset_mark()
            if root.asset_data:
                root.asset_data.catalog_id = str(uuid.uuid5(CATALOG_NAMESPACE, asset.get("category", "Props")))
        for obj in members:
            obj["SIMDM_OwnerAssetId"] = asset["assetId"]
            if not any(key in obj for key in
                       ("SIMDM_ExportEnabled", "export_enabled", "SIMDM_ExportExclude", "export_exclude")):
                obj["SIMDM_ExportEnabled"] = True
        marked.append(asset["assetId"])
    return marked


def write_catalog_file(library_dir):
    categories = ["Architecture", "Furniture", "Props", "Interactive", "Decals"]
    lines = ["VERSION 1", ""]
    for category in categories:
        catalog_id = uuid.uuid5(CATALOG_NAMESPACE, category)
        lines.append(f"{catalog_id}:{category}:{category}")
    lines.append("")
    Path(library_dir).mkdir(parents=True, exist_ok=True)
    (Path(library_dir) / ".blender_assets.cats.txt").write_text("\n".join(lines), encoding="utf-8")


def backup_and_replace(temporary, target):
    temporary = Path(temporary)
    target = Path(target)
    target.parent.mkdir(parents=True, exist_ok=True)
    if target.exists():
        backup_root = REPOSITORY_ROOT / "Blender" / "Backups" / "ArtPipeline"
        backup_root.mkdir(parents=True, exist_ok=True)
        stamp = time.strftime("%Y%m%d_%H%M%S", time.localtime())
        shutil.copy2(target, backup_root / f"{target.stem}_{stamp}{target.suffix}")
    os.replace(temporary, target)


def safe_asset_filename(value):
    cleaned = re.sub(r"[^A-Za-z0-9_]+", "_", value).strip("_")
    return cleaned or "Asset_" + hashlib.sha1(value.encode("utf-8")).hexdigest()[:10]


def blender_to_unity_transform(obj):
    location, rotation, scale = obj.matrix_world.decompose()
    return {
        "position": [round(location.x, 6), round(location.z, 6), round(location.y, 6)],
        "rotation": [round(-rotation.x, 7), round(-rotation.z, 7), round(-rotation.y, 7), round(rotation.w, 7)],
        "scale": [round(scale.x, 6), round(scale.z, 6), round(scale.y, 6)],
    }


def asset_export_hash(asset):
    root, members, _ = exportable_asset_members(asset)
    if root is None:
        raise RuntimeError(f"Missing asset source: {asset['assetId']}")
    records = []
    for obj in sorted(members, key=lambda item: item.name):
        matrix = obj.matrix_local if isinstance(root, bpy.types.Object) else obj.matrix_world
        records.append({
            "name": technical_name(obj),
            "type": obj.type,
            "matrix": [round(float(value), 7) for row in matrix for value in row],
            "mesh": mesh_content_hash(obj) if obj.type == "MESH" else None,
            "materials": [slot.material.name if slot.material else None for slot in obj.material_slots],
        })
    payload = json.dumps({"asset": asset, "objects": records}, sort_keys=True, ensure_ascii=False).encode("utf-8")
    return hashlib.sha256(payload).hexdigest()


def asset_export_metadata(asset):
    root, members, _ = exportable_asset_members(asset)
    if root is None:
        raise RuntimeError(f"Missing asset source: {asset['assetId']}")
    placement = blender_to_unity_transform(root) if isinstance(root, bpy.types.Object) else {
        "position": [0, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1]
    }
    # Effective materials may be Object-linked overrides on intentionally
    # shared Mesh datablocks. Reading ``obj.data.materials`` here drops those
    # distinctions (for example left/right decal textures on one quad), so the
    # Unity handoff would reference bindings whose materials were never built.
    materials = [
        slot.material.name
        for obj in members if obj.type == "MESH"
        for slot in obj.material_slots if slot.material
    ]
    exported_names = [obj.name for obj in members if obj.type in {"EMPTY", "MESH"}]
    exported_mesh_count = sum(obj.type == "MESH" for obj in members)
    return placement, list(dict.fromkeys(materials)), exported_names, exported_mesh_count


def evaluated_material_triangle_counts(obj):
    """Return the triangles FBX will retain for every authored material slot.

    Counts from ``obj.data.polygons`` are not an export contract: FBX applies
    modifiers and drops zero-area triangles.  Both details matter for
    recovering material slots after FBX reorders its SubMeshes.
    """
    counts = [0] * len(obj.material_slots)
    evaluated = obj.evaluated_get(bpy.context.evaluated_depsgraph_get())
    mesh = evaluated.to_mesh()
    try:
        mesh.calc_loop_triangles()
        for triangle in mesh.loop_triangles:
            # Unity's FBX importer omits degenerate triangles. Counting them
            # here would make an otherwise exact slot mapping appear missing.
            if triangle.area <= 1.0e-12:
                continue
            material_index = mesh.polygons[triangle.polygon_index].material_index
            if 0 <= material_index < len(counts):
                counts[material_index] += 1
    finally:
        evaluated.to_mesh_clear()
    return counts


def asset_material_bindings(asset):
    """Emit Blender object-slot bindings instead of relying on FBX slot order.

    An FBX can contain many renderers. A flat material list cannot preserve
    which wall, trim or panel owns which slot after Unity disables FBX material
    import, and an asset-level fallback silently paints geometry incorrectly.
    """
    _, members, _ = exportable_asset_members(asset)
    meshes = [obj for obj in members if obj.type == "MESH"]
    object_visibility = {
        obj.name: (obj.hide_get(), obj.hide_viewport, obj.hide_render)
        for obj in meshes
    }
    collection_visibility = {
        collection.name: (collection.hide_viewport, collection.hide_render)
        for collection in bpy.data.collections
    }
    layer_visibility = []

    def capture_layers(layer_collection):
        for child in layer_collection.children:
            layer_visibility.append((child, child.exclude, child.hide_viewport))
            capture_layers(child)

    capture_layers(bpy.context.view_layer.layer_collection)
    try:
        # A preview-hidden Collection is still exportable. Evaluating its Mesh
        # while the Collection/LayerCollection remains hidden can silently
        # return the undeformed base Mesh even though FBX applies modifiers.
        # Match export visibility temporarily so triangle counts describe the
        # actual FBX SubMeshes, then restore every authored preview flag.
        for collection in bpy.data.collections:
            collection.hide_viewport = False
            collection.hide_render = False
        for layer_collection, _, _ in layer_visibility:
            layer_collection.exclude = False
            layer_collection.hide_viewport = False
        for obj in meshes:
            obj.hide_set(False)
            obj.hide_viewport = False
            obj.hide_render = False
        bpy.context.view_layer.update()
        bindings = []
        for obj in meshes:
            triangle_counts = evaluated_material_triangle_counts(obj)
            bindings.append({
                "objectName": obj.name,
                "materials": [slot.material.name if slot.material else None for slot in obj.material_slots],
                "triangleCounts": triangle_counts,
                "shadowCastingMode": "On" if bool(obj.get("SIMDM_CastShadows", True)) else "Off",
                "receiveShadows": "On" if bool(obj.get("SIMDM_ReceiveShadows", True)) else "Off",
            })
        return bindings
    finally:
        for name, state in object_visibility.items():
            obj = bpy.data.objects.get(name)
            if obj is not None:
                obj.hide_set(state[0])
                obj.hide_viewport = state[1]
                obj.hide_render = state[2]
        for layer_collection, was_excluded, hidden in reversed(layer_visibility):
            layer_collection.hide_viewport = hidden
            layer_collection.exclude = was_excluded
        for name, state in collection_visibility.items():
            collection = bpy.data.collections.get(name)
            if collection is not None:
                collection.hide_viewport = state[0]
                collection.hide_render = state[1]
        bpy.context.view_layer.update()


def effective_asset_material_names(export_reported_materials, bindings):
    """Close an asset's material list over its renderer-slot bindings.

    FBX cache/export reporting is useful evidence, but renderer bindings are
    the final source of truth. Keeping this deterministic closure here makes
    Object-linked overrides self-healing instead of a late Unity failure.
    """
    return list(dict.fromkeys(
        [name for name in export_reported_materials if name] +
        [name for binding in bindings
         for name in (binding.get("materials") or []) if name]
    ))


def isolate_shared_meshes_for_export(meshes):
    """Give FBX temporary single-user Meshes without changing the .blend.

    Blender can validly instance one Mesh datablock many times, but its FBX
    exporter may lose material-slot indices when several selected Objects use
    that datablock. The repository/Asset Library remains deduplicated; only
    the transient FBX export view is isolated.
    """
    isolated = []
    for obj in meshes:
        if obj.data is None or obj.data.users <= 1:
            continue
        original = obj.data
        temporary = original.copy()
        obj.data = temporary
        isolated.append((obj, original, temporary))
    return isolated


def restore_export_meshes(isolated):
    for obj, original, temporary in isolated:
        if obj.data == temporary:
            obj.data = original
        if temporary.users == 0:
            bpy.data.meshes.remove(temporary)


def export_asset_fbx(asset, output_dir):
    root, members, excluded = exportable_asset_members(asset)
    if root is None:
        raise RuntimeError(f"Missing asset source: {asset['assetId']}")
    exportable = [obj for obj in members if obj.type in {"EMPTY", "MESH"}]
    meshes = [obj for obj in exportable if obj.type == "MESH"]
    if not meshes:
        raise RuntimeError(f"Asset has no meshes: {asset['assetId']}")
    output = Path(output_dir) / (safe_asset_filename(asset["assetId"]) + ".fbx")
    output.parent.mkdir(parents=True, exist_ok=True)
    selection = [obj.name for obj in bpy.context.selected_objects]
    active = bpy.context.view_layer.objects.active.name if bpy.context.view_layer.objects.active else None
    visibility = {obj.name: (obj.hide_get(), obj.hide_viewport, obj.hide_render) for obj in exportable}
    collection_visibility = {
        collection.name: (collection.hide_viewport, collection.hide_render)
        for collection in bpy.data.collections
    }
    layer_visibility = []

    def collect_layer_visibility(layer_collection):
        for child in layer_collection.children:
            layer_visibility.append((child, child.exclude, child.hide_viewport))
            collect_layer_visibility(child)

    collect_layer_visibility(bpy.context.view_layer.layer_collection)
    root_transform = None
    isolated_meshes = []
    temporary_view_collection = None
    placement = {"position": [0, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1]}
    if isinstance(root, bpy.types.Object):
        placement = blender_to_unity_transform(root)
        root_transform = root.matrix_world.copy()
    try:
        # Asset-library/template roots may intentionally live in a Collection that is
        # not linked to the authored Scene. They are still valid export assets. Link
        # only those objects into a transient Scene collection so Blender 5.x permits
        # selection, then remove the link without changing the processed blend.
        missing_from_view_layer = [obj for obj in exportable
                                   if obj.name not in bpy.context.view_layer.objects]
        if missing_from_view_layer:
            temporary_view_collection = bpy.data.collections.new("__SIMDM_EXPORT_TEMP__")
            bpy.context.scene.collection.children.link(temporary_view_collection)
            for obj in missing_from_view_layer:
                temporary_view_collection.objects.link(obj)
            bpy.context.view_layer.update()
        isolated_meshes = isolate_shared_meshes_for_export(meshes)
        # Blender 5.2's FBX exporter may omit selected geometry when its
        # Collection or LayerCollection is hidden, even after the Object's own
        # preview flags are cleared. Selection is the export boundary, so it is
        # safe to reveal the scene hierarchy transiently and restore every flag.
        for collection in bpy.data.collections:
            collection.hide_viewport = False
            collection.hide_render = False
        for layer_collection, _, _ in layer_visibility:
            layer_collection.exclude = False
            layer_collection.hide_viewport = False
        bpy.context.view_layer.update()
        bpy.ops.object.select_all(action="DESELECT")
        for obj in exportable:
            obj.hide_set(False)
            obj.hide_viewport = False
            obj.hide_render = False
            obj.select_set(True)
        if isinstance(root, bpy.types.Object):
            bpy.context.view_layer.objects.active = root
            root.location = (0, 0, 0)
            root.rotation_euler = (0, 0, 0)
            root.scale = (1, 1, 1)
        else:
            bpy.context.view_layer.objects.active = meshes[0]
        bpy.context.view_layer.update()
        bpy.ops.export_scene.fbx(
            filepath=str(output), use_selection=True, object_types={"EMPTY", "MESH"},
            use_mesh_modifiers=True, apply_unit_scale=True, apply_scale_options="FBX_SCALE_UNITS",
            axis_forward="-Z", axis_up="Y", bake_space_transform=False, add_leaf_bones=False,
            bake_anim=False, path_mode="AUTO", embed_textures=False,
        )
    finally:
        restore_export_meshes(isolated_meshes)
        if temporary_view_collection is not None:
            for obj in list(temporary_view_collection.objects):
                temporary_view_collection.objects.unlink(obj)
            bpy.context.scene.collection.children.unlink(temporary_view_collection)
            bpy.data.collections.remove(temporary_view_collection)
        if isinstance(root, bpy.types.Object) and root_transform is not None:
            root.matrix_world = root_transform
        for name, state in visibility.items():
            obj = bpy.data.objects.get(name)
            if obj:
                obj.hide_set(state[0])
                obj.hide_viewport = state[1]
                obj.hide_render = state[2]
                obj.select_set(False)
        for layer_collection, was_excluded, hidden in reversed(layer_visibility):
            layer_collection.hide_viewport = hidden
            layer_collection.exclude = was_excluded
        for name, state in collection_visibility.items():
            collection = bpy.data.collections.get(name)
            if collection is not None:
                collection.hide_viewport = state[0]
                collection.hide_render = state[1]
        bpy.context.view_layer.update()
        for name in selection:
            obj = bpy.data.objects.get(name)
            if obj and not obj.hide_get():
                obj.select_set(True)
        if active and bpy.data.objects.get(active):
            bpy.context.view_layer.objects.active = bpy.data.objects[active]
    # Match ``asset_export_metadata()`` exactly. Object-linked material
    # overrides are part of the effective FBX renderer contract even when the
    # underlying Mesh datablock is shared. Returning only ``obj.data.materials``
    # here made cache misses omit materials that cache hits correctly retained.
    return (output, placement,
            [slot.material.name for obj in meshes for slot in obj.material_slots if slot.material],
            [obj.name for obj in exportable], len(meshes), excluded)


def input_default(node, names, default):
    for name in names:
        socket = node.inputs.get(name) if node else None
        if socket is not None:
            return socket.default_value
    return default


def image_mapping_scale(image_node):
    """Return the XY scale authored immediately upstream of an image texture.

    Blender's Generated/Mapping/Image pattern is common for modular surfaces.
    FBX carries mesh UVs but not shader Mapping nodes, so Unity must receive the
    repeat scale explicitly or a 10x10 floor silently becomes one giant tile.
    """
    vector = image_node.inputs.get("Vector") if image_node else None
    if vector is None:
        return [1.0, 1.0]
    for link in vector.links:
        mapping = link.from_node
        if mapping.type != "MAPPING":
            continue
        scale = input_default(mapping, ("Scale",), (1.0, 1.0, 1.0))
        return [float(scale[0]), float(scale[1])]
    return [1.0, 1.0]


def image_uses_generated_coordinates(image_node):
    """Whether an Image Texture is explicitly driven by Generated coordinates.

    FBX carries mesh UVs, not Blender's Texture Coordinate/Mapping node graph.
    The derived file therefore needs an equivalent UV0 for this common
    Generated -> Mapping -> Image Texture authoring pattern.
    """
    vector = image_node.inputs.get("Vector") if image_node else None
    if vector is None:
        return False
    pending = [link.from_socket for link in vector.links]
    visited = set()
    while pending:
        socket = pending.pop()
        key = (socket.node.as_pointer(), socket.identifier)
        if key in visited:
            continue
        visited.add(key)
        if socket.node.type == "TEX_COORD":
            return socket.name == "Generated"
        if socket.node.type == "MAPPING":
            mapping_input = socket.node.inputs.get("Vector")
            if mapping_input:
                pending.extend(link.from_socket for link in mapping_input.links)
    return False


def material_image_coordinate_modes(material):
    if material is None or not material.use_nodes or material.node_tree is None:
        return []
    images = [node for node in material.node_tree.nodes if node.type == "TEX_IMAGE" and node.image]
    return ["Generated" if image_uses_generated_coordinates(node) else "UV" for node in images]


def apply_generated_texture_uvs():
    """Bake Blender Generated XY coordinates into UV0 in the derived file.

    Blender's Image Texture uses Generated XYZ normalized to the undeformed
    local mesh bounds. Its default FLAT projection consumes X/Y. Unity URP/Lit
    cannot sample Generated coordinates, so meshes whose image textures are
    *all* explicitly Generated receive the equivalent normalized XY UVs.

    Mixed Generated/UV materials are deliberately left unchanged: rewriting
    their UV0 would damage the authored UV material and requires texture baking
    or a custom shader instead of an unsafe guess.
    """
    converted = []
    skipped_mixed = []
    visited_meshes = set()
    for obj in bpy.data.objects:
        if obj.type != "MESH" or obj.data.as_pointer() in visited_meshes:
            continue
        mesh = obj.data
        visited_meshes.add(mesh.as_pointer())
        modes = [mode for material in mesh.materials for mode in material_image_coordinate_modes(material)]
        if "Generated" not in modes:
            continue
        if any(mode != "Generated" for mode in modes):
            skipped_mixed.append(mesh.name)
            continue
        if not mesh.vertices or not mesh.loops:
            continue
        minimum = Vector(tuple(min(vertex.co[index] for vertex in mesh.vertices) for index in range(3)))
        maximum = Vector(tuple(max(vertex.co[index] for vertex in mesh.vertices) for index in range(3)))
        extent = maximum - minimum
        # Reuse UV0 when present so FBX/Unity cannot choose an older layer as
        # TEXCOORD0. This is safe because every textured material on the mesh
        # was proven to use Generated rather than authored UV coordinates.
        layer = mesh.uv_layers[0] if mesh.uv_layers else mesh.uv_layers.new(name="UVMap")
        layer.name = "SIMDM_GeneratedXY"
        mesh.uv_layers.active = layer
        layer.active_render = True
        for loop in mesh.loops:
            coordinate = mesh.vertices[loop.vertex_index].co
            u = (coordinate.x - minimum.x) / extent.x if abs(extent.x) > 1e-8 else 0.0
            v = (coordinate.y - minimum.y) / extent.y if abs(extent.y) > 1e-8 else 0.0
            layer.data[loop.index].uv = (u, v)
        converted.append(mesh.name)
    if skipped_mixed:
        print("[ArtPipeline] Generated UV skipped for mixed-coordinate meshes: " + ", ".join(sorted(skipped_mixed)))
    return converted, skipped_mixed


def static_transparent_mix_opacity(nodes):
    """Return the authored opacity for a simple Transparent/Principled mix.

    Blender artists commonly author glass with a Transparent BSDF mixed into a
    Principled BSDF.  URP has no equivalent node graph in this pipeline, so a
    constant Mix Shader factor must become the URP base-color alpha.  Linked
    factors (usually texture alpha for decals) are deliberately left alone:
    Unity then reads the texture alpha instead of baking an incorrect constant.
    """
    for mix in (node for node in nodes if node.type == "MIX_SHADER"):
        transparent_inputs = []
        for index, socket in enumerate(mix.inputs):
            if socket.name == "Shader" and any(link.from_node.type == "BSDF_TRANSPARENT" for link in socket.links):
                transparent_inputs.append(index)
        if not transparent_inputs:
            continue
        factor = mix.inputs.get("Fac") or mix.inputs.get("Factor")
        if factor is None or factor.is_linked:
            continue
        # Mix factor 0 selects the first shader input and 1 selects the second.
        # Input 1 is at index 1 because index 0 is Factor.
        value = max(0.0, min(1.0, float(factor.default_value)))
        return value if 1 in transparent_inputs else 1.0 - value
    return None


def extract_materials(material_names, profile):
    overrides = {item["sourceMaterial"]: item for item in profile.get("materialOverrides", [])}
    material_classes = profile.get("materialClasses", {})
    double_sided_materials = {
        slot.material.name
        for obj in bpy.data.objects
        if obj.get("SIMDM_DoubleSidedModel") and obj.type == "MESH"
        for slot in obj.material_slots
        if slot.material is not None
    }
    classification_records, classification_blockers = resolve_material_classifications(profile, material_names)
    if classification_blockers:
        raise RuntimeError("Material classification blockers: " + "; ".join(classification_blockers))
    classifications = {item["sourceMaterial"]: item for item in classification_records}
    texture_root = repo_path(profile["unity"]["textureRoot"])
    texture_root.mkdir(parents=True, exist_ok=True)
    result = []
    for source_name in sorted(set(material_names)):
        material = bpy.data.materials.get(source_name)
        if material is None:
            continue
        override = overrides.get(source_name, {})
        classification = classifications.get(source_name, {})
        material_class = str(classification.get("materialClass", "Unclassified"))
        class_settings = material_classes.get(material_class, {})
        nodes = list(material.node_tree.nodes) if material.use_nodes and material.node_tree else []
        principled = next((node for node in nodes if node.type == "BSDF_PRINCIPLED"), None)
        base = list(input_default(principled, ("Base Color",), material.diffuse_color))
        metallic = float(input_default(principled, ("Metallic",), material.metallic))
        roughness = float(input_default(principled, ("Roughness",), material.roughness))
        alpha_socket = principled.inputs.get("Alpha") if principled else None
        alpha_linked = bool(alpha_socket and alpha_socket.is_linked)
        alpha = float(input_default(principled, ("Alpha",), base[3] if len(base) > 3 else 1.0))
        transparent_mix_opacity = static_transparent_mix_opacity(nodes)
        if transparent_mix_opacity is not None:
            # Preserve an explicit Principled alpha if it is already lower.
            alpha = min(alpha, transparent_mix_opacity)
            if len(base) > 3:
                base[3] = min(float(base[3]), transparent_mix_opacity)
        emission = list(input_default(principled, ("Emission Color", "Emission"), (0, 0, 0, 1)))
        emission_strength = float(input_default(principled, ("Emission Strength",), 0.0))
        image_node = next((node for node in nodes if node.type == "TEX_IMAGE" and node.image), None)
        texture_unity = None
        explicit_texture = override.get("baseTexture")
        # A material contract may intentionally remove a legacy image texture
        # (for example the waiting-hall wall/floor maps) so the module uses the
        # same clean, uniform response as the emergency clinic.  This is
        # different from an omitted baseTexture, which still means "inherit the
        # authored Blender image".
        clear_base_texture = bool(override.get("clearBaseTexture", False))
        source_texture = repo_path(explicit_texture, True) if explicit_texture and not clear_base_texture else None
        if source_texture is None and image_node and not clear_base_texture:
            candidate = Path(bpy.path.abspath(
                image_node.image.filepath, library=image_node.image.library))
            # A few legacy Blender image datablocks resolve to a directory
            # (for example an empty // filepath).  They are not copyable
            # textures and must not abort the entire asset handoff.
            if candidate.is_file():
                source_texture = candidate
        if source_texture and source_texture.is_file():
            target = texture_root / source_texture.name
            if not target.exists() or sha256_file(target) != sha256_file(source_texture):
                shutil.copy2(source_texture, target)
            texture_unity = target.relative_to(REPOSITORY_ROOT).as_posix()
        # `safe_asset_filename()` intentionally strips non-ASCII characters for
        # portable FBX paths.  That made distinct Chinese material names collapse
        # to the same Unity material path.  Keep the readable stem but add a
        # stable source-name digest so every authored material remains distinct.
        material_id = override.get("unityMaterial") or (
            "M_" + safe_asset_filename(profile["packId"]) + "_" +
            safe_asset_filename(source_name) + "_" + hashlib.sha1(source_name.encode("utf-8")).hexdigest()[:10]
        )
        # A semantic class may normalize the response of several authored
        # materials (for example left/right blood decals whose source tints
        # differ). A material-specific override remains the highest priority.
        base = list(override.get("baseColor", class_settings.get("baseColor", base)))
        albedo_multiplier = max(0.0, float(class_settings.get("albedoMultiplier", 1.0)))
        base[:3] = [max(0.0, min(1.0, float(channel) * albedo_multiplier)) for channel in base[:3]]
        emission = override.get("emissionColor", emission)
        transparent = override.get(
            "transparent",
            alpha < 0.999 or
            alpha_linked or
            any(node.type == "BSDF_TRANSPARENT" for node in nodes))
        item = {
            "materialId": material_id,
            "sourceName": source_name,
            "materialClass": material_class,
            "materialClassProvenance": classification.get("provenance", "Default"),
            "albedoMultiplier": albedo_multiplier,
            "baseTexture": texture_unity,
            "baseTextureScale": override.get(
                "baseTextureScale", image_mapping_scale(image_node) if image_node else [1.0, 1.0]),
            "baseColor": list(base)[:4],
            "metallic": override.get("metallic", class_settings.get("metallic", metallic)),
            "smoothness": override.get("smoothness", class_settings.get("smoothness", 1.0 - roughness)),
            "transparent": transparent,
            # Blender materials are commonly authored double-sided. Preserve
            # that intent for transparent surfaces (especially wall decals
            # whose mirrored placements reverse their normals) without making
            # every closed opaque environment mesh double-sided in Unity.
            "doubleSided": override.get(
                "doubleSided",
                source_name in double_sided_materials or
                bool(transparent and not getattr(material, "use_backface_culling", False))),
            "alphaCutoff": override.get("alphaCutoff", 0.0),
            "emissionColor": list(emission)[:4],
            "emissionIntensity": override.get(
                "emissionIntensity", class_settings.get("emissionIntensity", emission_strength)),
        }
        unity_identity = {
            key: item[key] for key in (
                "baseTextureScale", "baseColor", "metallic", "smoothness",
                "transparent", "doubleSided", "alphaCutoff", "emissionColor", "emissionIntensity")
        }
        unity_identity["baseTextureContentSha256"] = (
            sha256_file(source_texture) if source_texture and source_texture.is_file() else None)
        item["unityFingerprint"] = hashlib.sha256(
            json.dumps(unity_identity, sort_keys=True, ensure_ascii=False).encode("utf-8")).hexdigest()
        result.append(item)
    return result


def processing_cache_paths(profile):
    root = REPOSITORY_ROOT / "Library" / "ArtPipeline" / "ProcessedCache" / safe_asset_filename(profile["packId"])
    return root / "manifest.json", root / "unity-handoff.json"


def processing_fingerprint(profile, decision, audit):
    payload = {
        "version": PROCESSING_CACHE_VERSION,
        "sourceSha256": audit["sourceSha256"],
        "profileSha256": profile.get("_profileSha256", ""),
        "decision": decision,
    }
    return hashlib.sha256(json.dumps(payload, sort_keys=True, ensure_ascii=False).encode("utf-8")).hexdigest()


def try_reuse_processed_pipeline(profile, decision, audit, handoff_path):
    manifest_path, cached_handoff_path = processing_cache_paths(profile)
    if not manifest_path.exists() or not cached_handoff_path.exists():
        return False
    manifest = load_json(manifest_path)
    if manifest.get("fingerprint") != processing_fingerprint(profile, decision, audit):
        return False
    handoff = load_json(cached_handoff_path)
    required = [repo_path(profile["processedBlend"]), repo_path(profile["assetLibraryBlend"])]
    required.extend(repo_path(asset["fbxPath"]) for asset in handoff.get("assets", []))
    if not all(path.exists() for path in required):
        return False
    write_json_atomic(handoff_path, handoff)
    print(f"[ArtPipeline] Reused processed Blender pipeline for {profile['packId']}")
    return True


def execute_pipeline(profile, decision, audit, handoff_path):
    if sha256_file(bpy.data.filepath) != audit["sourceSha256"]:
        raise RuntimeError("Source blend changed after audit")
    if audit.get("fatalIssues"):
        raise RuntimeError("Audit has non-overridable export blockers: " + "; ".join(audit["fatalIssues"]))
    if audit.get("materialWarnings") and not decision.get("acceptMaterialWarnings"):
        raise RuntimeError("Audit has material warnings that were not accepted")
    if try_reuse_processed_pipeline(profile, decision, audit, handoff_path):
        print(f"ART_PIPELINE_HANDOFF={handoff_path}")
        return

    # An explicitly configured asset whose root remains but contains no export
    # Mesh is a stale optional contract, not a reason to block every other
    # asset. Suppress it from this build and from the rebuilt pack index. The
    # web UI still offers an explicit Profile cleanup action.
    empty_asset_ids = {item.get("assetId") for item in audit.get("emptyAssetContracts", [])}
    if empty_asset_ids:
        profile = copy.deepcopy(profile)
        profile["assets"] = [asset for asset in profile.get("assets", [])
                             if asset.get("assetId") not in empty_asset_ids]
        print("[ArtPipeline] Skipped empty asset contracts: " + ", ".join(sorted(empty_asset_ids)))

    processed = repo_path(profile["processedBlend"])
    processed.parent.mkdir(parents=True, exist_ok=True)
    working = processed.with_name(processed.stem + ".working.blend")
    bpy.ops.wm.save_as_mainfile(filepath=str(working), copy=True)

    # Asset duplicate hashes describe the untouched audited scene. Persist
    # aliases before library linking, material canonicalization, curve
    # conversion, or Join intentionally changes that representation.
    canonical_asset_aliases = mark_asset_duplicate_aliases(profile, audit)
    migrated_material_classes = persist_profile_material_class_metadata(profile)
    converted_curves = convert_profile_curves(profile)
    deduplicated = apply_exact_deduplication(audit, decision)
    deduplicated_materials = apply_exact_material_deduplication(audit)
    library_material_slots, library_linked_materials = apply_library_material_links(audit)
    rasterized_groups = apply_rasterize_groups(profile, REPOSITORY_ROOT)
    library_linked = apply_library_mesh_links(profile, audit, decision)
    joined = apply_join_groups(profile, decision)
    generated_uv_meshes, generated_uv_skipped = apply_generated_texture_uvs()
    cleared_reusable_markers = clear_empty_reusable_root_markers(
        audit.get("reusableMetadataCleanupCandidates", []))
    marked = ensure_asset_metadata(profile)
    bpy.context.scene["SIMDM_ArtPipelinePackId"] = profile["packId"]
    bpy.context.scene["SIMDM_ArtPipelineSchemaVersion"] = SCHEMA_VERSION
    bpy.context.scene["SIMDM_ArtPipelineSourceSha256"] = audit["sourceSha256"]
    bpy.ops.wm.save_as_mainfile(filepath=str(working), copy=True)
    backup_and_replace(working, processed)

    library = repo_path(profile["assetLibraryBlend"])
    write_catalog_file(library.parent)
    has_external_links = any(
        (obj.type == "MESH" and obj.data is not None and obj.data.library is not None) or
        any(slot.material is not None and slot.material.library is not None
            for slot in obj.material_slots)
        for obj in bpy.data.objects
    )
    if has_external_links and library.is_file():
        print(f"[ArtPipeline] Preserved linked Asset Library {library}")
    else:
        library_working = library.with_name(library.stem + ".working.blend")
        bpy.ops.wm.save_as_mainfile(filepath=str(library_working), copy=True)
        backup_and_replace(library_working, library)
    # Index only the completed, repository-owned library copy. Source files are
    # never indexed as link targets and are never modified.
    update_asset_library_index(profile)

    model_root = repo_path(profile["unity"]["modelRoot"])
    model_root.mkdir(parents=True, exist_ok=True)
    cache_path = model_root / ".artpipeline-cache.json"
    export_cache = load_json(cache_path) if cache_path.exists() else {"schemaVersion": SCHEMA_VERSION, "assets": {}}
    new_cache = {"schemaVersion": SCHEMA_VERSION, "packId": profile["packId"], "assets": {}}
    exported = []
    all_materials = []
    profile_assets = effective_assets(profile)
    # mark_asset_duplicate_aliases already validated every member against the
    # untouched audit snapshot. Reuse that result after cleanup instead of
    # comparing deliberately linked/canonicalized assets to their old hashes.
    aliases = {item["assetId"]: item["canonicalAssetId"] for item in canonical_asset_aliases}

    for asset in profile_assets:
        if asset["assetId"] in aliases and aliases[asset["assetId"]] != asset["assetId"]:
            continue
        equivalent_assets = [candidate for candidate in profile_assets
                             if aliases.get(candidate["assetId"], candidate["assetId"]) == asset["assetId"]]
        target = model_root / (safe_asset_filename(asset["assetId"]) + ".fbx")
        fingerprint_payload = f"{PROCESSING_CACHE_VERSION}:{asset_export_hash(asset)}".encode("utf-8")
        fingerprint = hashlib.sha256(fingerprint_payload).hexdigest()
        cached = export_cache.get("assets", {}).get(asset["assetId"], {})
        if target.exists() and cached.get("hash") == fingerprint:
            path = target
            placement, materials, exported_names, exported_mesh_count = asset_export_metadata(asset)
            _, _, excluded = exportable_asset_members(asset)
            print(f"[ArtPipeline] Reused unchanged FBX {target}")
        else:
            path, placement, materials, exported_names, exported_mesh_count, excluded = export_asset_fbx(asset, model_root)
        new_cache["assets"][asset["assetId"]] = {"hash": fingerprint, "fbxPath": path.relative_to(REPOSITORY_ROOT).as_posix()}
        material_bindings = asset_material_bindings(asset)
        effective_materials = effective_asset_material_names(materials, material_bindings)
        all_materials.extend(effective_materials)
        required_actual_names = []
        required_selectors = asset.get("requiredExportObjects", [])
        _, required_members, _ = exportable_asset_members(asset)
        for selector in required_selectors:
            match = next((obj for obj in required_members
                          if obj.name == selector or technical_name(obj) == selector), None)
            if match is not None:
                required_actual_names.append(match.name)
        placements = []
        for equivalent in equivalent_assets:
            equivalent_root, _ = asset_members(equivalent)
            if equivalent.get("includeInRoom", True) and isinstance(equivalent_root, bpy.types.Object):
                placements.append(blender_to_unity_transform(equivalent_root))
            elif equivalent.get("includeInRoom", True):
                placements.append({"position": [0, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1]})
        exported.append({
            "assetId": asset["assetId"],
            "displayName": asset.get("displayName", asset["assetId"]),
            "category": asset.get("category", "Props"),
            "fbxPath": path.relative_to(REPOSITORY_ROOT).as_posix(),
            "prefabPath": (repo_path(profile["unity"]["prefabRoot"]) / ("PF_" + safe_asset_filename(asset["assetId"]) + ".prefab")).relative_to(REPOSITORY_ROOT).as_posix(),
            "colliderPolicy": asset.get("colliderPolicy", "None"),
            "includeInRoom": bool(placements),
            "placement": placement,
            "placements": placements,
            "sourceAssetIds": [item["assetId"] for item in equivalent_assets],
            "sourceMaterials": effective_materials,
            "materialBindings": material_bindings,
            "exportedObjectNames": exported_names,
            "exportedMeshCount": exported_mesh_count,
            "expectedMeshCount": asset.get("expectedMeshCount", exported_mesh_count),
            "requiredObjectNames": required_actual_names,
            "requiredNameCounts": asset.get("requiredNameCounts", []),
            "explicitlyExcludedObjectNames": sorted(excluded),
        })
    materials = extract_materials(all_materials, profile)
    generated_material_names = {item["sourceName"] for item in materials}
    missing_material_bindings = [
        f"{asset['assetId']} / {binding['objectName']} / {name}"
        for asset in exported
        for binding in asset.get("materialBindings", [])
        for name in (binding.get("materials") or [])
        if name and name not in generated_material_names
    ]
    if missing_material_bindings:
        raise RuntimeError(
            "Renderer material closure failed before Unity handoff: " +
            " | ".join(missing_material_bindings))
    write_json_atomic(cache_path, new_cache)
    handoff = {
        "schemaVersion": SCHEMA_VERSION,
        "packId": profile["packId"],
        "sourceSha256": audit["sourceSha256"],
        "profileSha256": profile.get("_profileSha256", ""),
        "processedBlend": processed.relative_to(REPOSITORY_ROOT).as_posix(),
        "assetLibraryBlend": library.relative_to(REPOSITORY_ROOT).as_posix(),
        "deduplicatedObjectCount": deduplicated,
        "deduplicatedMaterialSlotCount": deduplicated_materials,
        "libraryMaterialReplacedSlotCount": library_material_slots,
        "libraryLinkedMaterials": library_linked_materials,
        "convertedCurveObjects": converted_curves,
        "rasterizedGroups": rasterized_groups,
        "libraryLinkedAssetIds": library_linked,
        "canonicalAssetAliases": canonical_asset_aliases,
        "joinedGroups": joined,
        "generatedUvMeshes": generated_uv_meshes,
        "generatedUvSkippedMixedMeshes": generated_uv_skipped,
        "markedAssets": marked,
        "clearedReusableMetadata": cleared_reusable_markers,
        "migratedMaterialClasses": migrated_material_classes,
        "assets": exported,
        "materials": materials,
        "lookdev": audit.get("lookdev", {}),
    }
    write_json_atomic(handoff_path, handoff)
    manifest_path, cached_handoff_path = processing_cache_paths(profile)
    write_json_atomic(cached_handoff_path, handoff)
    write_json_atomic(manifest_path, {"schemaVersion": 1, "fingerprint": processing_fingerprint(profile, decision, audit)})
    print(f"ART_PIPELINE_HANDOFF={handoff_path}")


def write_source_pipeline(profile, decision, audit, backup_path, report_path):
    """Persist approved cleanup into a source blend with explicit safeguards.

    The normal pipeline remains source-read-only. This opt-in command exists
    for artist-owned maintenance passes and is intentionally unavailable
    unless the individual Profile enables it. A repository-local backup and
    exact source/profile fingerprints are mandatory before the first write.
    """
    writeback = profile.get("sourceWriteback", {})
    if not bool(writeback.get("enabled", False)):
        raise RuntimeError("Profile does not enable sourceWriteback")
    source = repo_path(profile["sourceBlend"], True)
    opened = Path(bpy.data.filepath).resolve()
    if opened != source:
        raise RuntimeError(f"write-source opened unexpected blend: {opened}")
    current_sha = sha256_file(source)
    if current_sha != audit.get("sourceSha256"):
        raise RuntimeError("Source blend changed after audit; write-source refused")
    if decision.get("sourceSha256") != current_sha:
        raise RuntimeError("Decision source fingerprint does not match")
    if decision.get("profileSha256") != profile.get("_profileSha256"):
        raise RuntimeError("Decision profile fingerprint does not match")
    if audit.get("fatalIssues"):
        raise RuntimeError("Audit has non-overridable blockers")
    if audit.get("materialWarnings") and not decision.get("acceptMaterialWarnings"):
        raise RuntimeError("Audit material warnings were not accepted")

    backup = repo_path(backup_path)
    if backup.exists():
        raise RuntimeError(f"Source backup already exists: {backup}")
    backup.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(source, backup)
    backup_sha = sha256_file(backup)
    if backup_sha != current_sha:
        raise RuntimeError("Source backup checksum mismatch")

    mesh_count_before = len(bpy.data.meshes)
    material_count_before = len(bpy.data.materials)
    # Validate and persist asset-level aliases against the untouched audited
    # scene. Later cleanup may replace local Mesh datablocks with linked
    # library data or canonicalize material slots; both are intentional but
    # would make an audit-time asset hash unsuitable for validation.
    canonical_asset_aliases = mark_asset_duplicate_aliases(profile, audit)
    migrated_material_classes = persist_profile_material_class_metadata(profile)
    converted_curves = convert_profile_curves(profile)
    deduplicated = apply_exact_deduplication(audit, decision)
    deduplicated_materials = apply_exact_material_deduplication(audit)
    library_material_slots, library_linked_materials = apply_library_material_links(audit)
    rasterized_groups = apply_rasterize_groups(profile, REPOSITORY_ROOT)
    library_linked = apply_library_mesh_links(profile, audit, decision)
    joined = apply_join_groups(profile, decision)
    cleared_reusable_markers = clear_empty_reusable_root_markers(
        audit.get("reusableMetadataCleanupCandidates", []))
    marked = ensure_asset_metadata(profile)
    bpy.context.scene["SIMDM_ArtPipelinePackId"] = profile["packId"]
    bpy.context.scene["SIMDM_ArtPipelineSchemaVersion"] = SCHEMA_VERSION
    bpy.context.scene["SIMDM_ArtPipelineSourceBackup"] = backup.relative_to(REPOSITORY_ROOT).as_posix()
    bpy.context.scene["SIMDM_ArtPipelineSourceSha256BeforeWriteback"] = current_sha
    bpy.ops.wm.save_as_mainfile(filepath=str(source))
    result = {
        "schemaVersion": SCHEMA_VERSION,
        "packId": profile["packId"],
        "sourceBlend": source.relative_to(REPOSITORY_ROOT).as_posix(),
        "backupBlend": backup.relative_to(REPOSITORY_ROOT).as_posix(),
        "sourceSha256Before": current_sha,
        "sourceSha256After": sha256_file(source),
        "backupSha256": backup_sha,
        "deduplicatedObjectCount": deduplicated,
        "deduplicatedMaterialSlotCount": deduplicated_materials,
        "libraryMaterialReplacedSlotCount": library_material_slots,
        "libraryLinkedMaterials": library_linked_materials,
        "convertedCurveObjects": converted_curves,
        "rasterizedGroups": rasterized_groups,
        "meshDatablockCountBefore": mesh_count_before,
        "meshDatablockCountAfter": len(bpy.data.meshes),
        "materialDatablockCountBefore": material_count_before,
        "materialDatablockCountAfter": len(bpy.data.materials),
        "libraryLinkedAssetIds": library_linked,
        "canonicalAssetAliases": canonical_asset_aliases,
        "joinedGroups": joined,
        "markedAssets": marked,
        "clearedReusableMetadata": cleared_reusable_markers,
        "migratedMaterialClasses": migrated_material_classes,
    }
    write_json_atomic(report_path, result)
    print(f"ART_PIPELINE_SOURCE_WRITEBACK={report_path}")


def register_library(directory):
    directory = repo_path(directory, True)
    libraries = bpy.context.preferences.filepaths.asset_libraries
    existing = next((item for item in libraries if Path(item.path).resolve() == directory), None)
    if existing is None:
        library = libraries.new(name="SimDM", directory=str(directory))
        try:
            library.import_method = "APPEND_REUSE"
        except TypeError:
            library.import_method = "APPEND"
        bpy.ops.wm.save_userpref()
    indexed_material_count = rebuild_asset_library_material_index(directory)
    print(f"ART_PIPELINE_LIBRARY_REGISTERED={directory}")
    print(f"ART_PIPELINE_LIBRARY_MATERIALS_INDEXED={indexed_material_count}")


def rebuild_asset_library_material_index(directory):
    """Backfill exact material fingerprints for all existing library packs."""
    if directory.resolve() != ASSET_LIBRARY_DIRECTORY.resolve():
        return 0
    index = load_asset_library_index()
    pack_by_blend = defaultdict(set)
    for asset in index.get("assets", []):
        if asset.get("libraryBlend") and asset.get("packId"):
            pack_by_blend[asset["libraryBlend"]].add(asset["packId"])
    materials = []
    for relative, pack_ids in sorted(pack_by_blend.items()):
        library_file = repo_path(relative, True)
        with bpy.data.libraries.load(str(library_file), link=True) as (data_from, data_to):
            requested_names = sorted(
                item.name if hasattr(item, "name") else str(item)
                for item in data_from.materials)
            # Blender replaces the assigned list entries with loaded datablocks
            # when the context exits, so retain an independent name snapshot.
            data_to.materials = list(requested_names)
        pack_id = sorted(pack_ids)[0]
        for requested_name, material in zip(requested_names, data_to.materials):
            if material is None:
                continue
            record = material_record(material)
            if record["supported"]:
                materials.append({
                    "packId": pack_id,
                    "materialName": requested_name,
                    "contentFingerprint": record["contentFingerprint"],
                    "libraryBlend": relative,
                })
        for material in data_to.materials:
            if material is not None and material.users == 0:
                bpy.data.materials.remove(material)
    write_json_atomic(ASSET_LIBRARY_INDEX, {
        "schemaVersion": 1,
        "generatedAtUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "assets": index.get("assets", []),
        "materials": materials,
    })
    return len(materials)


def main():
    args = parse_args()
    if args.command == "register-library":
        register_library(args.directory)
        return
    profile = load_json(args.profile)
    profile["_profileSha256"] = sha256_file(args.profile)
    if profile.get("schemaVersion") != SCHEMA_VERSION:
        raise RuntimeError("Unsupported profile schemaVersion")
    if args.command == "audit":
        audit = build_audit(profile, args.thumbnails, capture_reference=not args.skip_reference_render)
        write_json_atomic(args.output, audit)
        print(f"ART_PIPELINE_AUDIT={args.output}")
        return
    decision = load_json(args.decision)
    audit = load_json(args.audit)
    if args.command == "write-source":
        write_source_pipeline(profile, decision, audit, args.backup, args.report)
        return
    execute_pipeline(profile, decision, audit, args.handoff)


if __name__ == "__main__":
    main()
