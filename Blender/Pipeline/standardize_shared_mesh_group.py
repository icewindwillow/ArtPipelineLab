"""Safely replace an exact Blender object group with one shared Mesh datablock.

Run with Blender in background mode. Arguments after ``--`` use either
``--object-regex`` / ``--objects-json`` for a single group, or a server-generated
``--groups-json`` list for an atomic multi-group operation. Web writeback also
supplies the audited source hash and a repository-local backup path.

The script intentionally refuses approximate matches. Geometry, topology, UVs,
material slots and modifier signatures must be identical before any mutation.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import shutil
import struct
import sys
from pathlib import Path

import bpy
from mathutils import Vector


def _pack_float(value: float) -> bytes:
    return struct.pack("<d", round(float(value), 9))


def _mesh_geometry_signature(obj: bpy.types.Object) -> str:
    mesh = obj.data
    digest = hashlib.sha256()
    for vertex in mesh.vertices:
        digest.update(struct.pack("<I", vertex.index))
        for component in vertex.co:
            digest.update(_pack_float(component))
    for edge in mesh.edges:
        digest.update(struct.pack("<2I", *edge.vertices))
    for polygon in mesh.polygons:
        digest.update(struct.pack("<I", polygon.material_index))
        digest.update(struct.pack("<I", len(polygon.loop_indices)))
        for loop_index in polygon.loop_indices:
            digest.update(struct.pack("<I", mesh.loops[loop_index].vertex_index))
    for uv_layer in mesh.uv_layers:
        digest.update(uv_layer.name.encode("utf-8"))
        for uv_loop in uv_layer.data:
            digest.update(_pack_float(uv_loop.uv.x))
            digest.update(_pack_float(uv_loop.uv.y))
    for attribute in sorted(mesh.color_attributes, key=lambda item: item.name):
        digest.update(f"{attribute.name}:{attribute.domain}:{attribute.data_type}".encode("utf-8"))
        for item in attribute.data:
            color = getattr(item, "color", None)
            if color is not None:
                for component in color:
                    digest.update(_pack_float(component))
    return digest.hexdigest()


def _material_slot_signature(obj: bpy.types.Object) -> list[dict[str, str | None]]:
    return [
        {"link": slot.link, "material": slot.material.name if slot.material else None}
        for slot in obj.material_slots
    ]


def _modifier_signature(obj: bpy.types.Object) -> list[dict[str, object]]:
    result: list[dict[str, object]] = []
    tracked = (
        "width", "segments", "limit_method", "angle_limit", "offset_type",
        "thickness", "levels", "render_levels", "use_clamp_overlap",
    )
    for modifier in obj.modifiers:
        item: dict[str, object] = {"name": modifier.name, "type": modifier.type}
        for field in tracked:
            if hasattr(modifier, field):
                value = getattr(modifier, field)
                item[field] = round(value, 9) if isinstance(value, float) else value
        result.append(item)
    return result


def _world_bbox(obj: bpy.types.Object) -> list[list[float]]:
    return [
        [round(value, 7) for value in (obj.matrix_world @ Vector(corner))]
        for corner in obj.bound_box
    ]


def _sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def main() -> int:
    raw_args = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    parser = argparse.ArgumentParser()
    selector = parser.add_mutually_exclusive_group(required=True)
    selector.add_argument("--object-regex")
    selector.add_argument("--objects-json")
    selector.add_argument("--groups-json")
    parser.add_argument("--mesh-name")
    parser.add_argument("--report", required=True)
    parser.add_argument("--backup")
    parser.add_argument("--expected-source-sha256")
    args = parser.parse_args(raw_args)

    source = Path(bpy.data.filepath).resolve()
    source_sha_before = _sha256_file(source)
    if args.expected_source_sha256 and source_sha_before.lower() != args.expected_source_sha256.lower():
        raise RuntimeError("Source blend changed after audit; standardization refused")
    if args.groups_json:
        raw_groups = json.loads(Path(args.groups_json).read_text(encoding="utf-8-sig"))
        if not isinstance(raw_groups, list) or not raw_groups:
            raise RuntimeError("groups-json must contain a non-empty group array")
        groups = []
        for index, item in enumerate(raw_groups):
            if not isinstance(item, dict):
                raise RuntimeError(f"groups-json item {index} must be an object")
            group_id = item.get("id")
            mesh_name = item.get("meshName")
            object_names = item.get("objects")
            if (not isinstance(group_id, str) or not group_id or
                    not isinstance(mesh_name, str) or not mesh_name or
                    not isinstance(object_names, list) or len(object_names) < 2 or
                    any(not isinstance(name, str) or not name for name in object_names)):
                raise RuntimeError(f"groups-json item {index} is invalid")
            if len(object_names) != len(set(object_names)):
                raise RuntimeError(f"Group {group_id} contains duplicate object names")
            groups.append({"id": group_id, "meshName": mesh_name, "objectNames": object_names})
    elif args.objects_json:
        if not args.mesh_name:
            raise RuntimeError("--mesh-name is required with --objects-json")
        object_names = json.loads(Path(args.objects_json).read_text(encoding="utf-8-sig"))
        if not isinstance(object_names, list) or not object_names or any(not isinstance(name, str) for name in object_names):
            raise RuntimeError("objects-json must contain a non-empty string array")
        if len(object_names) != len(set(object_names)):
            raise RuntimeError("objects-json contains duplicate object names")
        groups = [{"id": "single", "meshName": args.mesh_name, "objectNames": object_names}]
    else:
        if not args.mesh_name:
            raise RuntimeError("--mesh-name is required with --object-regex")
        matcher = re.compile(args.object_regex)
        object_names = sorted(obj.name for obj in bpy.data.objects
                              if obj.type == "MESH" and matcher.fullmatch(obj.name))
        groups = [{"id": "single", "meshName": args.mesh_name, "objectNames": object_names}]

    all_names = [name for group in groups for name in group["objectNames"]]
    overlaps = sorted(name for name in set(all_names) if all_names.count(name) > 1)
    if overlaps:
        raise RuntimeError(f"Objects occur in more than one selected group: {overlaps}")

    # Validate every group before creating a backup or mutating any datablock.
    prepared = []
    for group in groups:
        object_names = group["objectNames"]
        missing = [name for name in object_names if bpy.data.objects.get(name) is None]
        non_mesh = [name for name in object_names if bpy.data.objects.get(name) and bpy.data.objects[name].type != "MESH"]
        if missing or non_mesh:
            raise RuntimeError(f"Group {group['id']} has invalid targets; missing={missing}, nonMesh={non_mesh}")
        objects = sorted((bpy.data.objects[name] for name in object_names), key=lambda obj: obj.name)
        if len(objects) < 2:
            raise RuntimeError(f"Group {group['id']} expected at least 2 Mesh objects, found {len(objects)}")
        unsafe = []
        for obj in objects:
            reasons = []
            if getattr(obj.data, "shape_keys", None):
                reasons.append("Shape Keys")
            if obj.animation_data or obj.data.animation_data:
                reasons.append("animation data")
            if obj.constraints:
                reasons.append("constraints")
            if any(modifier.type in {"ARMATURE", "CLOTH", "SOFT_BODY"} for modifier in obj.modifiers):
                reasons.append("armature/simulation modifier")
            if reasons:
                unsafe.append(f"{obj.name}: {', '.join(reasons)}")
        if unsafe:
            raise RuntimeError(f"Group {group['id']} has unsafe targets: " + "; ".join(unsafe))
        signatures = {_mesh_geometry_signature(obj) for obj in objects}
        modifiers = {json.dumps(_modifier_signature(obj), sort_keys=True, ensure_ascii=False) for obj in objects}
        if len(signatures) != 1:
            raise RuntimeError(
                f"Group {group['id']} Mesh geometry/UV/color data is not exact: found {len(signatures)} signatures")
        if len(modifiers) != 1:
            raise RuntimeError(f"Group {group['id']} modifier stacks are not exact: found {len(modifiers)} signatures")
        material_signatures = {
            json.dumps(_material_slot_signature(obj), sort_keys=True, ensure_ascii=False)
            for obj in objects
        }
        prepared.append({
            **group,
            "objects": objects,
            "signature": next(iter(signatures)),
            "preserveObjectMaterials": len(material_signatures) > 1,
        })

    backup_sha = None
    backup_path = None
    if args.backup:
        backup_path = Path(args.backup).resolve()
        if backup_path.exists():
            raise RuntimeError(f"Backup already exists: {backup_path}")
        backup_path.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(source, backup_path)
        backup_sha = _sha256_file(backup_path)
        if backup_sha != source_sha_before:
            raise RuntimeError("Source backup checksum mismatch")

    objects = [obj for group in prepared for obj in group["objects"]]
    before = {
        obj.name: {
            "mesh": obj.data.name,
            "matrixWorld": [[round(value, 7) for value in row] for row in obj.matrix_world],
            "worldBounds": _world_bbox(obj),
            "materialSlots": _material_slot_signature(obj),
            "effectiveMaterials": [slot.material.name if slot.material else None for slot in obj.material_slots],
            "modifiers": _modifier_signature(obj),
        }
        for obj in objects
    }
    group_reports = []
    all_removed_meshes: list[str] = []
    for group in prepared:
        group_objects = group["objects"]
        old_meshes = {obj.data for obj in group_objects}
        canonical_mesh = group_objects[0].data
        canonical_mesh.name = group["meshName"]
        canonical_mesh["SIMDM_AssetId"] = group["meshName"]
        canonical_mesh["SIMDM_StandardizedSharedMesh"] = True
        captured_materials = {
            obj.name: [slot.material for slot in obj.material_slots]
            for obj in group_objects
        }
        for obj in group_objects:
            obj.data = canonical_mesh
            obj["SIMDM_SharedMeshId"] = group["meshName"]
            if group["preserveObjectMaterials"]:
                if len(obj.material_slots) != len(captured_materials[obj.name]):
                    raise RuntimeError(f"Material slot count changed while standardizing {obj.name}")
                for slot, material in zip(obj.material_slots, captured_materials[obj.name]):
                    slot.link = "OBJECT"
                    slot.material = material
        removed_meshes = []
        for mesh in old_meshes:
            if mesh != canonical_mesh and mesh.users == 0:
                removed_meshes.append(mesh.name)
                bpy.data.meshes.remove(mesh)
        all_removed_meshes.extend(removed_meshes)
        group_reports.append({
            "id": group["id"],
            "objectCount": len(group_objects),
            "canonicalObject": group_objects[0].name,
            "canonicalMesh": canonical_mesh.name,
            "canonicalMeshUsers": canonical_mesh.users,
            "meshSignature": group["signature"],
            "removedMeshDatablocks": sorted(removed_meshes),
            "materialMode": ("ObjectOverridesPreserved" if group["preserveObjectMaterials"]
                             else "SharedDataMaterials"),
            "objects": sorted(obj.name for obj in group_objects),
        })

    after = {
        obj.name: {
            "mesh": obj.data.name,
            "matrixWorld": [[round(value, 7) for value in row] for row in obj.matrix_world],
            "worldBounds": _world_bbox(obj),
            "materialSlots": _material_slot_signature(obj),
            "effectiveMaterials": [slot.material.name if slot.material else None for slot in obj.material_slots],
            "modifiers": _modifier_signature(obj),
        }
        for obj in objects
    }
    common_verified_fields = ["matrixWorld", "worldBounds", "modifiers"]
    for group in prepared:
        verified_fields = common_verified_fields + [
            "effectiveMaterials" if group["preserveObjectMaterials"] else "materialSlots"
        ]
        for obj in group["objects"]:
            name = obj.name
            for field in verified_fields:
                if before[name][field] != after[name][field]:
                    raise RuntimeError(f"Verification failed: {name} changed field {field}")
        if len({obj.data.as_pointer() for obj in group["objects"]}) != 1:
            raise RuntimeError(f"Verification failed: group {group['id']} does not share one Mesh datablock")

    bpy.ops.wm.save_as_mainfile(filepath=bpy.data.filepath, check_existing=False)
    source_sha_after = _sha256_file(source)
    report = {
        "blend": bpy.data.filepath,
        "objectRegex": args.object_regex,
        "groupCount": len(group_reports),
        "objectCount": len(objects),
        "groups": group_reports,
        "removedMeshDatablocks": sorted(all_removed_meshes),
        "verifiedFields": common_verified_fields + ["effectiveMaterials/materialSlots"],
        "objects": sorted(before),
        "sourceSha256Before": source_sha_before,
        "sourceSha256After": source_sha_after,
        "backupBlend": str(backup_path) if backup_path else None,
        "backupSha256": backup_sha,
    }
    report_path = Path(args.report)
    report_path.parent.mkdir(parents=True, exist_ok=True)
    report_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print("SIMDM_SHARED_MESH_STANDARDIZATION_OK=" + json.dumps(report, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    main()
