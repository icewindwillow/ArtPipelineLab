from __future__ import annotations

import math
from pathlib import Path

import bpy
from mathutils import Vector


ROOT_NAME = "【整体】西墙候诊提示牌_失去意识"
PANEL_NAME = "西墙候诊提示牌_暖白面板"
FRAME_NAME = "西墙候诊提示牌_深色外框"
CONTENT_NAMES = (
    "西墙候诊提示牌_主标题.001",
    "西墙候诊提示牌_罚款说明.001",
    "西墙候诊提示牌_卡通医生",
)
OUTPUT_OBJECT_NAME = "西墙候诊提示牌_内容贴图"
OUTPUT_MATERIAL_NAME = "M_大厅_候诊提示牌_烘焙内容"
TEXTURE_RELATIVE_PATH = "Textures/HospitalWaitingHall/T_WestWallNotice_Unconsciousness_Albedo.png"
RENDER_WIDTH = 2048
RENDER_HEIGHT = 1100


def require_object(name: str) -> bpy.types.Object:
    obj = bpy.data.objects.get(name)
    if obj is None:
        raise RuntimeError(f"Missing required object: {name}")
    return obj


def mesh_world_bounds(obj: bpy.types.Object) -> tuple[Vector, Vector]:
    points = [obj.matrix_world @ vertex.co for vertex in obj.data.vertices]
    return (
        Vector(tuple(min(point[index] for point in points) for index in range(3))),
        Vector(tuple(max(point[index] for point in points) for index in range(3))),
    )


def principled_base_source(material: bpy.types.Material):
    if not material or not material.use_nodes or not material.node_tree:
        return None, (0.8, 0.8, 0.8, 1.0)
    principled = next(
        (node for node in material.node_tree.nodes if node.type == "BSDF_PRINCIPLED"),
        None,
    )
    if principled is None:
        return None, tuple(material.diffuse_color)
    base = principled.inputs.get("Base Color")
    if base and base.is_linked:
        source = base.links[0].from_node
        if source.type == "TEX_IMAGE" and source.image:
            return source.image, tuple(base.default_value)
    return None, tuple(base.default_value if base else material.diffuse_color)


def make_flat_material(source: bpy.types.Material, index: int) -> bpy.types.Material:
    image, color = principled_base_source(source)
    material = bpy.data.materials.new(f"__APL_NOTICE_FLAT_{index}")
    material.use_nodes = True
    nodes = material.node_tree.nodes
    nodes.clear()
    output = nodes.new("ShaderNodeOutputMaterial")
    emission = nodes.new("ShaderNodeEmission")
    emission.inputs["Strength"].default_value = 1.0
    if image is not None:
        texture = nodes.new("ShaderNodeTexImage")
        texture.image = image
        texture.interpolation = "Linear"
        material.node_tree.links.new(texture.outputs["Color"], emission.inputs["Color"])
        transparent = nodes.new("ShaderNodeBsdfTransparent")
        mix = nodes.new("ShaderNodeMixShader")
        material.node_tree.links.new(texture.outputs["Alpha"], mix.inputs["Fac"])
        material.node_tree.links.new(transparent.outputs["BSDF"], mix.inputs[1])
        material.node_tree.links.new(emission.outputs["Emission"], mix.inputs[2])
        material.node_tree.links.new(mix.outputs["Shader"], output.inputs["Surface"])
    else:
        emission.inputs["Color"].default_value = color
        material.node_tree.links.new(emission.outputs["Emission"], output.inputs["Surface"])
    return material


def render_flat_content(panel: bpy.types.Object, content: list[bpy.types.Object], output_path: Path) -> None:
    scene = bpy.context.scene
    render = scene.render
    original = {
        "camera": scene.camera,
        "engine": scene.render.engine,
        "resolution_x": render.resolution_x,
        "resolution_y": render.resolution_y,
        "resolution_percentage": render.resolution_percentage,
        "film_transparent": render.film_transparent,
        "filepath": render.filepath,
        "file_format": render.image_settings.file_format,
        "color_mode": render.image_settings.color_mode,
        "world_color": tuple(scene.world.color) if scene.world else None,
    }
    original_hidden = {obj.name: obj.hide_render for obj in bpy.data.objects}
    original_materials = {}
    temporary_materials = []
    camera_data = bpy.data.cameras.new("__APL_NOTICE_CAMERA_DATA")
    camera = bpy.data.objects.new("__APL_NOTICE_CAMERA", camera_data)
    scene.collection.objects.link(camera)

    panel_min, panel_max = mesh_world_bounds(panel)
    center = (panel_min + panel_max) * 0.5
    width = panel_max.x - panel_min.x
    height = panel_max.z - panel_min.z
    camera.location = Vector((center.x, panel_min.y - 2.0, center.z))
    camera.rotation_euler = (math.pi * 0.5, 0.0, 0.0)
    camera_data.type = "ORTHO"
    # Blender's orthographic scale follows the horizontal span for this
    # landscape render. The render aspect is chosen to match the panel.
    camera_data.ortho_scale = width

    try:
        visible = {panel.name, *(obj.name for obj in content), camera.name}
        for obj in bpy.data.objects:
            obj.hide_render = obj.name not in visible

        for object_index, obj in enumerate([panel, *content]):
            if obj.type != "MESH":
                continue
            original_materials[obj.name] = list(obj.data.materials)
            for slot_index, source in enumerate(original_materials[obj.name]):
                flat = make_flat_material(source, object_index * 16 + slot_index)
                temporary_materials.append(flat)
                obj.data.materials[slot_index] = flat

        output_path.parent.mkdir(parents=True, exist_ok=True)
        scene.camera = camera
        scene.render.engine = "BLENDER_EEVEE"
        render.resolution_x = RENDER_WIDTH
        render.resolution_y = RENDER_HEIGHT
        render.resolution_percentage = 100
        render.film_transparent = False
        render.filepath = str(output_path)
        render.image_settings.file_format = "PNG"
        render.image_settings.color_mode = "RGBA"
        scene.world.color = (0.0, 0.0, 0.0)
        bpy.ops.render.render(write_still=True)
    finally:
        for obj_name, materials in original_materials.items():
            obj = bpy.data.objects.get(obj_name)
            if obj is None:
                continue
            obj.data.materials.clear()
            for material in materials:
                obj.data.materials.append(material)
        for obj_name, hidden in original_hidden.items():
            obj = bpy.data.objects.get(obj_name)
            if obj is not None:
                obj.hide_render = hidden
        scene.camera = original["camera"]
        scene.render.engine = original["engine"]
        render.resolution_x = original["resolution_x"]
        render.resolution_y = original["resolution_y"]
        render.resolution_percentage = original["resolution_percentage"]
        render.film_transparent = original["film_transparent"]
        render.filepath = original["filepath"]
        render.image_settings.file_format = original["file_format"]
        render.image_settings.color_mode = original["color_mode"]
        if scene.world and original["world_color"] is not None:
            scene.world.color = original["world_color"]
        bpy.data.objects.remove(camera, do_unlink=True)
        bpy.data.cameras.remove(camera_data)
        for material in temporary_materials:
            bpy.data.materials.remove(material)


def create_content_plane(root: bpy.types.Object, panel: bpy.types.Object, output_path: Path) -> bpy.types.Object:
    existing = bpy.data.objects.get(OUTPUT_OBJECT_NAME)
    if existing is not None:
        bpy.data.objects.remove(existing, do_unlink=True)

    panel_min, panel_max = mesh_world_bounds(panel)
    y = panel_min.y - 0.020
    vertices = [
        (panel_min.x, y, panel_min.z),
        (panel_max.x, y, panel_min.z),
        (panel_max.x, y, panel_max.z),
        (panel_min.x, y, panel_max.z),
    ]
    mesh = bpy.data.meshes.new(f"{OUTPUT_OBJECT_NAME}_Mesh")
    mesh.from_pydata(vertices, [], [(0, 1, 2, 3)])
    mesh.update()
    uv_layer = mesh.uv_layers.new(name="UVMap")
    for loop, uv in zip(mesh.polygons[0].loop_indices, ((0, 0), (1, 0), (1, 1), (0, 1))):
        uv_layer.data[loop].uv = uv

    image = bpy.data.images.load(str(output_path), check_existing=False)
    image.name = "T_WestWallNotice_Unconsciousness_Albedo"
    image.filepath = f"//{TEXTURE_RELATIVE_PATH}"
    image.colorspace_settings.name = "sRGB"

    old_material = bpy.data.materials.get(OUTPUT_MATERIAL_NAME)
    if old_material is not None:
        bpy.data.materials.remove(old_material, do_unlink=True)
    material = bpy.data.materials.new(OUTPUT_MATERIAL_NAME)
    material.use_nodes = True
    principled = next(node for node in material.node_tree.nodes if node.type == "BSDF_PRINCIPLED")
    texture = material.node_tree.nodes.new("ShaderNodeTexImage")
    texture.image = image
    texture.interpolation = "Linear"
    material.node_tree.links.new(texture.outputs["Color"], principled.inputs["Base Color"])
    principled.inputs["Roughness"].default_value = 0.72
    mesh.materials.append(material)

    obj = bpy.data.objects.new(OUTPUT_OBJECT_NAME, mesh)
    root.users_collection[0].objects.link(obj)
    obj.parent = root
    obj["SIMDM_NoCollision"] = True
    obj["SIMDM_AssetRole"] = "RasterizedNoticeContent"
    obj["SIMDM_RasterizedFrom"] = list(CONTENT_NAMES)
    obj["SIMDM_TextureResolution"] = [RENDER_WIDTH, RENDER_HEIGHT]
    return obj


def main() -> None:
    root = require_object(ROOT_NAME)
    panel = require_object(PANEL_NAME)
    require_object(FRAME_NAME)
    content = [require_object(name) for name in CONTENT_NAMES]
    before_vertices = sum(len(obj.data.vertices) for obj in content if obj.type == "MESH")
    project_root = Path(bpy.data.filepath).resolve().parent
    output_path = project_root / TEXTURE_RELATIVE_PATH

    render_flat_content(panel, content, output_path)
    create_content_plane(root, panel, output_path)
    for obj in content:
        bpy.data.objects.remove(obj, do_unlink=True)

    root["SIMDM_RasterizedContent"] = True
    root["SIMDM_RasterizedSourceVertexCount"] = before_vertices
    root["SIMDM_RasterizedTexture"] = f"//{TEXTURE_RELATIVE_PATH}"
    bpy.ops.wm.save_as_mainfile(filepath=bpy.data.filepath)
    print(f"ART_PIPELINE_RASTERIZED_NOTICE={output_path}")
    print(f"ART_PIPELINE_RASTERIZED_VERTICES={before_vertices}->4")


if __name__ == "__main__":
    main()
