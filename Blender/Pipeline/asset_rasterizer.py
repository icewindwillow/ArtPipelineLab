"""Profile-driven, idempotent rasterization for static sign/label content."""

from __future__ import annotations

import os
from pathlib import Path

import bpy
import numpy as np
from mathutils import Matrix, Vector


def _object(name):
    return bpy.data.objects.get(name)


def _bounds(obj):
    points = [obj.matrix_world @ vertex.co for vertex in obj.data.vertices]
    return (
        Vector(tuple(min(point[index] for point in points) for index in range(3))),
        Vector(tuple(max(point[index] for point in points) for index in range(3))),
    )


def audit_groups(profile):
    records = []
    blockers = []
    for group in profile.get("rasterizeGroups", []):
        output = _object(group.get("outputObject", ""))
        content_names = group.get("contentObjects", [])
        content = [_object(name) for name in content_names]
        missing = [name for name, obj in zip(content_names, content) if obj is None]
        background = _object(group.get("backgroundObject", ""))
        root = _object(group.get("rootObject", ""))
        already = output is not None
        missing_references = []
        vertex_count = sum(len(obj.data.vertices) for obj in content if obj and obj.type == "MESH")
        if already and group.get("syncExistingGeometry", False):
            reference_name = group.get("syncReferenceObject", "")
            reference = _object(reference_name)
            if root is None:
                missing_references.append({"field": "rootObject", "object": group.get("rootObject", "")})
                blockers.append(f"贴图化组 {group.get('id')} 几何同步缺少 rootObject")
            if reference is None or reference.type != "MESH":
                missing_references.append({"field": "syncReferenceObject", "object": reference_name})
                blockers.append(f"贴图化组 {group.get('id')} 缺少 Mesh syncReferenceObject：{reference_name}")
        if not already:
            if root is None:
                blockers.append(f"贴图化组 {group.get('id')} 缺少 rootObject")
            if background is None or background.type != "MESH":
                blockers.append(f"贴图化组 {group.get('id')} 缺少 Mesh backgroundObject")
            if missing:
                blockers.append(f"贴图化组 {group.get('id')} 缺少内容对象：{', '.join(missing)}")
        records.append({
            "id": group.get("id", ""),
            "rootObject": group.get("rootObject"),
            "contentObjects": content_names,
            "outputObject": group.get("outputObject"),
            "texturePath": group.get("texturePath"),
            "sourceVertexCount": vertex_count,
            "alreadyRasterized": already,
            "willRasterize": not already and not missing and root is not None and background is not None,
            "missingReferences": missing_references,
        })
    return records, blockers


def _base_source(material):
    if not material or not material.use_nodes or not material.node_tree:
        return None, tuple(material.diffuse_color if material else (0.8, 0.8, 0.8, 1.0))
    principled = next((node for node in material.node_tree.nodes if node.type == "BSDF_PRINCIPLED"), None)
    if principled is None:
        return None, tuple(material.diffuse_color)
    base = principled.inputs.get("Base Color")
    if base and base.is_linked:
        source = base.links[0].from_node
        if source.type == "TEX_IMAGE" and source.image:
            return source.image, tuple(base.default_value)
    return None, tuple(base.default_value if base else material.diffuse_color)


def _flat_material(source, suffix):
    image, color = _base_source(source)
    material = bpy.data.materials.new(f"__APL_RASTER_{suffix}")
    material.use_nodes = True
    nodes = material.node_tree.nodes
    nodes.clear()
    output = nodes.new("ShaderNodeOutputMaterial")
    emission = nodes.new("ShaderNodeEmission")
    emission.inputs["Strength"].default_value = 1.0
    if image is None:
        emission.inputs["Color"].default_value = color
        material.node_tree.links.new(emission.outputs["Emission"], output.inputs["Surface"])
        return material
    texture = nodes.new("ShaderNodeTexImage")
    texture.image = image
    texture.interpolation = "Linear"
    transparent = nodes.new("ShaderNodeBsdfTransparent")
    mix = nodes.new("ShaderNodeMixShader")
    material.node_tree.links.new(texture.outputs["Color"], emission.inputs["Color"])
    material.node_tree.links.new(texture.outputs["Alpha"], mix.inputs["Fac"])
    material.node_tree.links.new(transparent.outputs["BSDF"], mix.inputs[1])
    material.node_tree.links.new(emission.outputs["Emission"], mix.inputs[2])
    material.node_tree.links.new(mix.outputs["Shader"], output.inputs["Surface"])
    return material


def _axis_contract(value):
    contracts = {
        "-Y": (Vector((0, -1, 0)), 0, 2, 1),
        "+Y": (Vector((0, 1, 0)), 0, 2, 1),
        "-X": (Vector((-1, 0, 0)), 1, 2, 0),
        "+X": (Vector((1, 0, 0)), 1, 2, 0),
        "-Z": (Vector((0, 0, -1)), 0, 1, 2),
        "+Z": (Vector((0, 0, 1)), 0, 1, 2),
    }
    if value not in contracts:
        raise RuntimeError(f"Unsupported rasterize projectionAxis: {value}")
    return contracts[value]


def _render(group, background, content, output_path):
    scene = bpy.context.scene
    normal, horizontal_axis, vertical_axis, depth_axis = _axis_contract(group.get("projectionAxis", "-Y"))
    minimum, maximum = _bounds(background)
    center = (minimum + maximum) * 0.5
    horizontal_span = maximum[horizontal_axis] - minimum[horizontal_axis]
    vertical_span = maximum[vertical_axis] - minimum[vertical_axis]
    width = int(group.get("width", 2048))
    height = int(round(width * vertical_span / horizontal_span))
    if group.get("height"):
        height = int(group["height"])

    camera_data = bpy.data.cameras.new("__APL_RASTER_CAMERA_DATA")
    camera = bpy.data.objects.new("__APL_RASTER_CAMERA", camera_data)
    scene.collection.objects.link(camera)
    camera.location = center + normal * 2.0
    camera.rotation_euler = ((-normal).to_track_quat("-Z", "Y")).to_euler()
    camera_data.type = "ORTHO"
    camera_data.ortho_scale = horizontal_span

    render = scene.render
    old = (scene.camera, render.engine, render.resolution_x, render.resolution_y,
           render.resolution_percentage, render.film_transparent, render.filepath,
           render.image_settings.file_format, render.image_settings.color_mode)
    hidden = {obj.name: obj.hide_render for obj in bpy.data.objects}
    materials = {}
    temporary = []
    try:
        visible = {background.name, camera.name, *(obj.name for obj in content)}
        for obj in bpy.data.objects:
            obj.hide_render = obj.name not in visible
        for object_index, obj in enumerate([background, *content]):
            if obj.type != "MESH":
                continue
            materials[obj.name] = list(obj.data.materials)
            for slot_index, source in enumerate(materials[obj.name]):
                flat = _flat_material(source, f"{object_index}_{slot_index}")
                temporary.append(flat)
                obj.data.materials[slot_index] = flat
        output_path.parent.mkdir(parents=True, exist_ok=True)
        scene.camera = camera
        render.engine = "BLENDER_EEVEE"
        render.resolution_x = width
        render.resolution_y = height
        render.resolution_percentage = 100
        render.film_transparent = False
        render.filepath = str(output_path)
        render.image_settings.file_format = "PNG"
        render.image_settings.color_mode = "RGBA"
        bpy.context.view_layer.update()
        bpy.ops.render.render(write_still=True)
    finally:
        for name, original in materials.items():
            obj = _object(name)
            if obj:
                obj.data.materials.clear()
                for material in original:
                    obj.data.materials.append(material)
        for name, value in hidden.items():
            obj = _object(name)
            if obj:
                obj.hide_render = value
        (scene.camera, render.engine, render.resolution_x, render.resolution_y,
         render.resolution_percentage, render.film_transparent, render.filepath,
         render.image_settings.file_format, render.image_settings.color_mode) = old
        bpy.data.objects.remove(camera, do_unlink=True)
        if camera_data.users == 0:
            bpy.data.cameras.remove(camera_data)
        for material in temporary:
            if material.users == 0:
                bpy.data.materials.remove(material)
    return minimum, maximum, normal, horizontal_axis, vertical_axis, depth_axis, width, height


def _create_plane(group, root, output_path, contract):
    minimum, maximum, normal, horizontal_axis, vertical_axis, depth_axis, width, height = contract
    depth = minimum[depth_axis] if normal[depth_axis] < 0 else maximum[depth_axis]
    depth += normal[depth_axis] * float(group.get("surfaceOffset", 0.002))
    corners = []
    for horizontal, vertical in ((0, 0), (1, 0), (1, 1), (0, 1)):
        point = Vector((0, 0, 0))
        point[horizontal_axis] = maximum[horizontal_axis] if horizontal else minimum[horizontal_axis]
        point[vertical_axis] = maximum[vertical_axis] if vertical else minimum[vertical_axis]
        point[depth_axis] = depth
        corners.append(tuple(point))
    if (Vector(corners[1]) - Vector(corners[0])).cross(Vector(corners[2]) - Vector(corners[0])).dot(normal) < 0:
        corners = [corners[0], corners[3], corners[2], corners[1]]
    mesh = bpy.data.meshes.new(group["outputObject"] + "_Mesh")
    mesh.from_pydata(corners, [], [(0, 1, 2, 3)])
    mesh.update()
    uv = mesh.uv_layers.new(name="UVMap")
    for loop, coordinate in zip(mesh.polygons[0].loop_indices, ((0, 0), (1, 0), (1, 1), (0, 1))):
        uv.data[loop].uv = coordinate
    image = bpy.data.images.load(str(output_path), check_existing=False)
    blend_directory = Path(bpy.data.filepath).resolve().parent
    image.filepath = "//" + os.path.relpath(output_path, blend_directory).replace(os.sep, "/")
    material = bpy.data.materials.get(group["outputMaterial"]) or bpy.data.materials.new(group["outputMaterial"])
    material.use_nodes = True
    principled = next(node for node in material.node_tree.nodes if node.type == "BSDF_PRINCIPLED")
    texture = next((node for node in material.node_tree.nodes if node.type == "TEX_IMAGE"), None)
    if texture is None:
        texture = material.node_tree.nodes.new("ShaderNodeTexImage")
        material.node_tree.links.new(texture.outputs["Color"], principled.inputs["Base Color"])
    texture.image = image
    principled.inputs["Roughness"].default_value = float(group.get("roughness", 0.72))
    mesh.materials.append(material)
    obj = bpy.data.objects.new(group["outputObject"], mesh)
    root.users_collection[0].objects.link(obj)
    obj.parent = root
    obj["SIMDM_NoCollision"] = True
    obj["SIMDM_AssetRole"] = "RasterizedContent"
    obj["SIMDM_RasterizedFrom"] = list(group.get("contentObjects", []))
    obj["SIMDM_TextureResolution"] = [width, height]
    obj["SIMDM_CastShadows"] = bool(group.get("castShadows", False))
    obj["SIMDM_ReceiveShadows"] = bool(group.get("receiveShadows", True))
    return obj


def _replace_plane_geometry(obj, root, world_corners):
    """Replace a generated plane without preserving stale object transforms.

    Rasterized output meshes are authored in the root's local space. Rebuilding
    them this way preserves a user's chosen size while removing accidental
    object-level translation/rotation that would expose the backing plate.
    """
    materials = list(obj.data.materials) if obj.type == "MESH" and obj.data else []
    old_mesh = obj.data if obj.type == "MESH" else None
    inverse = root.matrix_world.inverted_safe()
    local_corners = [tuple(inverse @ Vector(corner)) for corner in world_corners]
    mesh = bpy.data.meshes.new(obj.name + "_Mesh")
    mesh.from_pydata(local_corners, [], [(0, 1, 2, 3)])
    mesh.update()
    uv = mesh.uv_layers.new(name="UVMap")
    for loop, coordinate in zip(mesh.polygons[0].loop_indices, ((0, 0), (1, 0), (1, 1), (0, 1))):
        uv.data[loop].uv = coordinate
    for material in materials:
        mesh.materials.append(material)
    obj.parent = root
    obj.matrix_parent_inverse = Matrix.Identity(4)
    obj.matrix_basis = Matrix.Identity(4)
    obj.data = mesh
    if old_mesh is not None and old_mesh.users == 0:
        bpy.data.meshes.remove(old_mesh)
    bpy.context.view_layer.update()


def _sync_existing_plane(group, root, reference, output):
    """Center an existing raster plane on its frame while preserving its size."""
    normal, horizontal_axis, vertical_axis, depth_axis = _axis_contract(group.get("projectionAxis", "-Y"))
    output_minimum, output_maximum = _bounds(output)
    reference_minimum, reference_maximum = _bounds(reference)
    horizontal_span = output_maximum[horizontal_axis] - output_minimum[horizontal_axis]
    vertical_span = output_maximum[vertical_axis] - output_minimum[vertical_axis]
    recovered_legacy_axis = horizontal_span <= 1e-8 or vertical_span <= 1e-8
    if recovered_legacy_axis:
        # Early versions of the rasterizer could author a west-wall plane in
        # the old -Y projection. Once the Profile is corrected to +X, that
        # legacy plane has zero width on the intended Y/Z surface. Recover its
        # authored face from the stable frame instead of requiring the artist
        # to delete/recreate the asset by hand.
        inset = max(0.0, float(group.get("syncSurfaceInset", 0.0)))
        horizontal_span = reference_maximum[horizontal_axis] - reference_minimum[horizontal_axis] - inset * 2.0
        vertical_span = reference_maximum[vertical_axis] - reference_minimum[vertical_axis] - inset * 2.0
    if horizontal_span <= 1e-8 or vertical_span <= 1e-8:
        raise RuntimeError(f"Rasterized output and sync reference have degenerate bounds: {output.name}")
    center = (reference_minimum + reference_maximum) * 0.5
    depth = reference_minimum[depth_axis] if normal[depth_axis] < 0 else reference_maximum[depth_axis]
    depth += normal[depth_axis] * float(group.get("syncSurfaceOffset", group.get("surfaceOffset", 0.002)))
    corners = []
    for horizontal, vertical in ((-1, -1), (1, -1), (1, 1), (-1, 1)):
        point = center.copy()
        point[horizontal_axis] += horizontal * horizontal_span * 0.5
        point[vertical_axis] += vertical * vertical_span * 0.5
        point[depth_axis] = depth
        corners.append(tuple(point))
    if (Vector(corners[1]) - Vector(corners[0])).cross(Vector(corners[2]) - Vector(corners[0])).dot(normal) < 0:
        corners = [corners[0], corners[3], corners[2], corners[1]]
    _replace_plane_geometry(output, root, corners)
    output["SIMDM_CastShadows"] = bool(group.get("castShadows", False))
    output["SIMDM_ReceiveShadows"] = bool(group.get("receiveShadows", True))
    output["SIMDM_RasterGeometryReference"] = reference.name
    output["SIMDM_RasterProjectionAxis"] = group.get("projectionAxis", "-Y")
    output["SIMDM_RasterRecoveredLegacyAxis"] = recovered_legacy_axis


def _apply_texture_adjustments(group, output_path):
    """Apply bounded, idempotent color clamps to an authored raster texture.

    Regions use normalized top-left image coordinates.  targetValueMax is a
    clamp rather than a multiplier, so rerunning the pipeline cannot make the
    texture progressively darker.
    """
    adjustments = group.get("colorAdjustments", [])
    if not adjustments or not output_path.exists():
        return 0
    image = bpy.data.images.load(str(output_path), check_existing=True)
    image.reload()
    if image.size[0] == 0 or image.size[1] == 0:
        return 0
    width, height = image.size[:]
    pixels = np.asarray(image.pixels[:], dtype=np.float32).reshape((height, width, 4))
    # Blender 5.2 exposes loaded PNG image pixels in the image's encoded sRGB
    # space here.  Do not apply a second transfer function or the selector will
    # hit the wrong colors and produce overly dark signage.
    rgb = np.clip(pixels[:, :, :3].copy(), 0.0, 1.0)
    changed = np.zeros((height, width), dtype=bool)
    x_coords = (np.arange(width, dtype=np.float32) + 0.5) / width
    y_coords = 1.0 - (np.arange(height, dtype=np.float32) + 0.5) / height
    for adjustment in adjustments:
        region = adjustment.get("region", [0.0, 0.0, 1.0, 1.0])
        x_min, y_min, x_max, y_max = (float(value) for value in region)
        spatial = ((x_coords[None, :] >= x_min) & (x_coords[None, :] <= x_max) &
                   (y_coords[:, None] >= y_min) & (y_coords[:, None] <= y_max))
        maximum = rgb.max(axis=2)
        minimum = rgb.min(axis=2)
        delta = maximum - minimum
        saturation = np.divide(delta, maximum, out=np.zeros_like(delta), where=maximum > 1e-6)
        hue = np.zeros_like(maximum)
        nonzero = delta > 1e-6
        red = nonzero & (maximum == rgb[:, :, 0])
        green = nonzero & (maximum == rgb[:, :, 1])
        blue = nonzero & (maximum == rgb[:, :, 2])
        hue[red] = np.mod((rgb[:, :, 1][red] - rgb[:, :, 2][red]) / delta[red], 6.0)
        hue[green] = (rgb[:, :, 2][green] - rgb[:, :, 0][green]) / delta[green] + 2.0
        hue[blue] = (rgb[:, :, 0][blue] - rgb[:, :, 1][blue]) / delta[blue] + 4.0
        hue /= 6.0
        selected = (spatial & (hue >= float(adjustment.get("hueMin", 0.0))) &
                    (hue <= float(adjustment.get("hueMax", 1.0))) &
                    (saturation >= float(adjustment.get("saturationMin", 0.0))) &
                    (saturation <= float(adjustment.get("saturationMax", 1.0))) &
                    (maximum >= float(adjustment.get("valueMin", 0.0))) &
                    (maximum <= float(adjustment.get("valueMax", 1.0))))
        target = float(adjustment.get("targetValueMax", 1.0))
        selected &= maximum > target + 1e-5
        if not np.any(selected):
            continue
        scale = np.ones_like(maximum)
        scale[selected] = target / maximum[selected]
        rgb[selected] *= scale[selected, None]
        changed |= selected
    changed_count = int(np.count_nonzero(changed))
    if changed_count:
        pixels[:, :, :3] = np.clip(rgb, 0.0, 1.0)
        image.pixels.foreach_set(pixels.reshape(-1))
        image.update()
        image.filepath_raw = str(output_path)
        image.file_format = "PNG"
        image.save()
    return changed_count


def apply_groups(profile, repository_root):
    results = []
    for group in profile.get("rasterizeGroups", []):
        existing = _object(group.get("outputObject", ""))
        if existing is not None:
            if group.get("syncExistingGeometry", False):
                root = _object(group.get("rootObject", ""))
                reference = _object(group.get("syncReferenceObject", ""))
                if root is None or reference is None or reference.type != "MESH":
                    raise RuntimeError(f"Rasterize geometry sync reference changed after audit: {group.get('id')}")
                _sync_existing_plane(group, root, reference, existing)
            # Renderer intent remains profile-controlled even when the artist
            # deliberately removes a former geometry reference and keeps the
            # manually positioned raster plane.
            existing["SIMDM_CastShadows"] = bool(group.get("castShadows", False))
            existing["SIMDM_ReceiveShadows"] = bool(group.get("receiveShadows", True))
            output_path = (Path(repository_root) / group["texturePath"]).resolve()
            adjusted = _apply_texture_adjustments(group, output_path)
            results.append({"id": group.get("id"), "status": "alreadyRasterized", "outputObject": existing.name,
                            "adjustedPixelCount": adjusted,
                            "geometrySynchronized": bool(group.get("syncExistingGeometry", False))})
            continue
        root = _object(group["rootObject"])
        background = _object(group["backgroundObject"])
        content = [_object(name) for name in group.get("contentObjects", [])]
        if root is None or background is None or any(obj is None for obj in content):
            raise RuntimeError(f"Rasterize group changed after audit: {group.get('id')}")
        source_vertices = sum(len(obj.data.vertices) for obj in content if obj.type == "MESH")
        output_path = (Path(repository_root) / group["texturePath"]).resolve()
        if Path(repository_root).resolve() not in output_path.parents:
            raise RuntimeError(f"Rasterize texture escapes repository: {group['texturePath']}")
        contract = _render(group, background, content, output_path)
        adjusted = _apply_texture_adjustments(group, output_path)
        output = _create_plane(group, root, output_path, contract)
        for obj in content:
            bpy.data.objects.remove(obj, do_unlink=True)
        results.append({
            "id": group.get("id"), "status": "rasterized", "outputObject": output.name,
            "sourceVertexCount": source_vertices, "outputVertexCount": 4,
            "texturePath": group["texturePath"], "adjustedPixelCount": adjusted,
        })
    return results
