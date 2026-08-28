using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SimDM.ArtPipelineLab;

public sealed class ProfileSettingsRequest
{
    public string ProfileSha256 { get; set; } = "";
    public JsonObject Changes { get; set; } = new();
    public string? EdgarSourceSha256 { get; set; }
}

// A narrow editing surface: never round-trip the typed profile, which omits
// Blender-specific properties. Patch only exposed fields and preserve the rest.
public static class ProfileSettings
{
    private static readonly Dictionary<string, object> Defaults = new()
    {
        ["edgar.enabled"] = false, ["edgar.allowRotation"] = true,
        ["render.portableLighting.enabled"] = true,
        ["sourceWriteback.automatic"] = false,
        ["render.portableLighting.bakeEdgarConnectors"] = false,
        ["render.portableLighting.doubleSidedConnectorBake"] = false,
        ["render.blenderLightIntensityMultiplier"] = 1f,
        ["render.lightmapResolution"] = 20f, ["render.lightmapMaxSize"] = 2048,
        ["render.lightmapper"] = "GPU", ["render.reflectionProbe.enabled"] = true,
        ["render.sceneMeshBatching.enabled"] = true, ["render.decalBatching.enabled"] = true,
        ["lookdev.calibrationMaxIterations"] = 0,
    };

    public static JsonNode? Read(JsonObject profile, string path)
    {
        JsonNode? node = profile;
        foreach (string key in path.Split('.')) node = node?[key];
        return node;
    }

    public static JsonObject Values(JsonObject profile)
    {
        var result = new JsonObject();
        foreach (var (key, fallback) in Defaults)
            result[key] = Read(profile, key)?.DeepClone() ?? JsonSerializer.SerializeToNode(fallback);
        result["edgar.occupiedCells"] = Read(profile, "edgar.occupiedCells")?.DeepClone() ?? new JsonArray();
        result["edgar.doors"] = Read(profile, "edgar.doors")?.DeepClone() ?? new JsonArray();
        result["edgar.generatorSettings"] = Read(profile, "edgar.generatorSettings")?.DeepClone() ?? JsonValue.Create("Assets/Resources/Level/GeneratorSettings.asset");
        result["edgar.doorPrefab"] = Read(profile, "edgar.doorPrefab")?.DeepClone() ?? JsonValue.Create("Assets/Resources/Level/Door.prefab");
        result["materialClasses"] = profile["materialClasses"]?.DeepClone() ?? new JsonObject();
        foreach (string name in new[] { "Glass", "Metal" })
            if (result["materialClasses"]![name] is null)
                result["materialClasses"]![name] = new JsonObject { ["albedoMultiplier"] = 1f };
        return result;
    }

    public static JsonObject Patch(JsonObject original, JsonObject changes)
    {
        var result = (JsonObject)original.DeepClone();
        foreach (var (key, value) in changes)
        {
            if (key == "materialClasses")
            {
                if (value is not JsonObject classes) throw new InvalidOperationException("材质分类格式无效。");
                if (result["materialClasses"] is null) result["materialClasses"] = new JsonObject();
                var target = result["materialClasses"]!.AsObject();
                foreach (var (name, settings) in classes)
                {
                    if (target[name] is null && name is "Glass" or "Metal") target[name] = new JsonObject { ["albedoMultiplier"] = 1f };
                    if (target[name] is not JsonObject existing || settings is not JsonObject fields)
                        throw new InvalidOperationException("只能调整已有材质分类。");
                    foreach (var (field, number) in fields)
                    {
                        if (field is not ("albedoMultiplier" or "metallic" or "smoothness" or "emissionIntensity"))
                            throw new InvalidOperationException("不支持的材质设置：" + field);
                        if (number is null) { existing.Remove(field); continue; }
                        Number(number, 0, field == "albedoMultiplier" ? 4 : field == "emissionIntensity" ? 10000 : 1, field);
                        existing[field] = number.DeepClone();
                    }
                }
                continue;
            }
            if (value is null) throw new InvalidOperationException("设置不能为空：" + key);
            if (Defaults.TryGetValue(key, out var fallback))
            {
                if (fallback is bool && (value is not JsonValue bv || !bv.TryGetValue<bool>(out _)))
                    throw new InvalidOperationException("开关格式无效：" + key);
                if (fallback is float or int)
                {
                    double n = Number(value, key == "render.lightmapResolution" ? 1 : 0,
                        key == "render.lightmapMaxSize" ? 4096 : key == "render.lightmapResolution" ? 100 : key == "lookdev.calibrationMaxIterations" ? 6 : 10, key);
                    if (fallback is int && n != Math.Truncate(n)) throw new InvalidOperationException("需要整数：" + key);
                    if (key == "render.lightmapMaxSize" && !new[] { 512d, 1024d, 2048d, 4096d }.Contains(n))
                        throw new InvalidOperationException("贴图上限请选择 512 / 1024 / 2048 / 4096。");
                }
                if (key == "render.lightmapper" && value.GetValue<string>() is not ("GPU" or "CPU"))
                    throw new InvalidOperationException("请选择 GPU 或 CPU 烘焙。");
            }
            else if (key is "edgar.doors" or "edgar.occupiedCells")
            {
                if (value is not JsonArray array || array.Count > 4096)
                    throw new InvalidOperationException("房间结构格式无效或数量过多。");
            }
            else if (key is "edgar.generatorSettings" or "edgar.doorPrefab")
            {
                string path = value.GetValue<string>();
                if (!path.StartsWith("Assets/", StringComparison.Ordinal) || path.Contains("..") || path.Contains('\\') ||
                    !path.EndsWith(key == "edgar.doorPrefab" ? ".prefab" : ".asset", StringComparison.Ordinal))
                    throw new InvalidOperationException("Edgar 资源必须是 Assets 内的相对路径。");
            }
            else throw new InvalidOperationException("不支持的设置：" + key);
            var parts = key.Split('.');
            JsonObject parent = result;
            foreach (string part in parts[..^1])
            {
                if (parent[part] is null) parent[part] = new JsonObject();
                parent = parent[part]!.AsObject();
            }
            parent[parts[^1]] = value.DeepClone();
        }
        // Explicitly saving this option authorizes future approved runs; it does not run them.
        if (changes["sourceWriteback.automatic"]?.GetValue<bool>() == true)
            result["sourceWriteback"]!["enabled"] = true;
        return result;
    }

    private static double Number(JsonNode node, double min, double max, string label)
    {
        double n = node.Deserialize<double>();
        if (!double.IsFinite(n) || n < min || n > max)
            throw new InvalidOperationException($"{label} 范围为 {min}–{max}。");
        return n;
    }

    public static Float3? CellSize(PipelinePaths paths, string resource)
    {
        string file = paths.ResolveRepositoryPath(resource);
        if (!File.Exists(file)) return null;
        var match = Regex.Match(File.ReadAllText(file), @"CellSize:\s*\{x:\s*([\d.]+),\s*y:\s*([\d.]+),\s*z:\s*([\d.]+)\}");
        if (!match.Success) return null;
        float Parse(int i) => float.Parse(match.Groups[i].Value, System.Globalization.CultureInfo.InvariantCulture);
        return new Float3(Parse(1), Parse(2), Parse(3));
    }

    public static void ValidateEdgar(ArtPipelineProfile profile, PipelinePaths paths)
    {
        var edgar = profile.Edgar;
        if (!edgar.Enabled) return;
        if (string.IsNullOrWhiteSpace(profile.Unity.EdgarPrefab)) throw new InvalidOperationException("Profile 缺少关卡 Prefab 输出路径。");
        paths.ResolveRepositoryPath(edgar.GeneratorSettings, true);
        paths.ResolveRepositoryPath(edgar.DoorPrefab, true);
        if (edgar.OccupiedCells.Count == 0 || edgar.Doors.Count == 0)
            throw new InvalidOperationException("Edgar 自动识别尚未完成，请先读取连接点；不确定项可交给 AI 分析。");
        if (edgar.OccupiedCells.Distinct().Count() != edgar.OccupiedCells.Count)
            throw new InvalidOperationException("房间占格不能重复。");
        if (edgar.Doors.Select(d => d.Name).Distinct().Count() != edgar.Doors.Count)
            throw new InvalidOperationException("门连接点名称不能重复。");
        foreach (var door in edgar.Doors)
        {
            if (string.IsNullOrWhiteSpace(door.Name) || door.Width < 1 || door.Height < 1 || door.Repeat < 0 ||
                door.Width > 64 || door.Height > 64 || door.Repeat > 64 ||
                door.Direction.Y != 0 || Math.Abs((long)door.Direction.X) + Math.Abs((long)door.Direction.Z) != 1 ||
                !float.IsFinite(door.Position.X) || !float.IsFinite(door.Position.Y) || !float.IsFinite(door.Position.Z))
                throw new InvalidOperationException("门连接点的名称、方向、尺寸或坐标无效。");
        }
        // Geometry/door clearance validation remains with Unity's actual Edgar loader.
    }
}
