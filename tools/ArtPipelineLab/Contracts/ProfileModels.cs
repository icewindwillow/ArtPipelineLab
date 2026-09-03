using System.Text.Json.Serialization;

namespace SimDM.ArtPipelineLab;

public static class PipelineSchema
{
    public const int CurrentVersion = 1;
}

public sealed class ArtPipelineProfile
{
    public int SchemaVersion { get; set; } = PipelineSchema.CurrentVersion;
    public string PackId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string EnvironmentType { get; set; } = "";
    public string SourceBlend { get; set; } = "";
    public string ProcessedBlend { get; set; } = "";
    public string AssetLibraryBlend { get; set; } = "";
    public SourceWritebackProfile SourceWriteback { get; set; } = new();
    public UnityOutputProfile Unity { get; set; } = new();
    public RoomProfile Room { get; set; } = new();
    public RenderProfile Render { get; set; } = new();
    public LookdevCaptureProfile Lookdev { get; set; } = new();
    public Dictionary<string, object?> LookdevOverrides { get; set; } = new();
    public EdgarProfile Edgar { get; set; } = new();
    public BoundaryFacadeProfile BoundaryFacade { get; set; } = new();
    public List<AssetProfile> Assets { get; set; } = new();
    public List<RasterizeGroupProfile> RasterizeGroups { get; set; } = new();
    public List<MaterialOverrideProfile> MaterialOverrides { get; set; } = new();
    public Dictionary<string, MaterialClassProfile> MaterialClasses { get; set; } = new();
}

public sealed class SourceWritebackProfile
{
    public bool Automatic { get; set; }
    public bool Enabled { get; set; }
}

public sealed class LookdevCaptureProfile
{
    public bool CaptureReference { get; set; } = true;
    public int ReferenceMaxDimension { get; set; } = 1024;
    public int CalibrationMaxIterations { get; set; } = 0;
    public float CalibrationMinImprovement { get; set; } = 0.005f;
}

public sealed class UnityOutputProfile
{
    public string ModelRoot { get; set; } = "Assets/Resources/Model/ArtPipeline";
    public string TextureRoot { get; set; } = "Assets/Textures/ArtPipeline";
    public string MaterialRoot { get; set; } = "Assets/Materials/ArtPipeline";
    public string PrefabRoot { get; set; } = "Assets/Resources/Prefab/ArtPipeline";
    public string ArtShellPrefab { get; set; } = "";
    public string ValidationScene { get; set; } = "";
    public string EdgarPrefab { get; set; } = "";
}

public sealed class RoomProfile
{
    public Float3 Pivot { get; set; } = new();
    public Float3 SizeMeters { get; set; } = new();
    public List<string> PreviewHidden { get; set; } = new();
}

public sealed class RenderProfile
{
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public float LightmapResolution { get; set; } = 20f;
    public int LightmapMaxSize { get; set; } = 2048;
    public string Lightmapper { get; set; } = "GPU";
    public float BlenderLightIntensityMultiplier { get; set; } = 1f;
    public string OutputPng { get; set; } = "";
    public ReflectionProbeProfile ReflectionProbe { get; set; } = new();
    public ExteriorFillProfile ExteriorFill { get; set; } = new();
    public SpecularProxyProfile SpecularProxy { get; set; } = new();
    public DecalBatchingProfile DecalBatching { get; set; } = new();
    public SceneMeshBatchingProfile SceneMeshBatching { get; set; } = new();
    public PortableLightingProfile PortableLighting { get; set; } = new();
    public Float3 CameraPosition { get; set; } = new(-10, -10, 14);
    public Float3 CameraTarget { get; set; } = new(5, 1, 5);
    public List<LightProfile> Lights { get; set; } = new();
}

/// <summary>
/// Unity-side, room-placement-only batching. It never changes source Blender
/// assets or Asset Library entries, and it deliberately keeps sensitive decal
/// material families on their individual real-time rendering path.
/// </summary>
public sealed class DecalBatchingProfile
{
    public bool Enabled { get; set; } = true;
    public int MinimumInstanceCount { get; set; } = 2;
    public bool CombineAlphaClipped { get; set; } = true;
    public bool CombineTransparent { get; set; }
    public List<string> ExcludeMaterialClasses { get; set; } = new()
    {
        "GroundPaper", "GroundBloodDecal", "WallArtwork",
    };
}

/// <summary>
/// Room-placement-only static mesh batching. Blender identifies safe Meshes
/// during audit; dynamic, soft, hinged, transparent and decal candidates are
/// excluded before Unity combines matching material groups.
/// </summary>
public sealed class SceneMeshBatchingProfile
{
    public bool Enabled { get; set; } = true;
    public int MinimumRendererCount { get; set; } = 2;
    public bool CombineAlphaClipped { get; set; } = true;
    public bool CombineTransparent { get; set; }
}

public sealed class PortableLightingProfile
{
    public bool Enabled { get; set; } = true;
    public string Mode { get; set; } = "PrivateLightmap";
    public bool IncludeDirectionalMap { get; set; } = true;
    public bool IncludeShadowMask { get; set; }
    public bool IncludeReflectionCubemap { get; set; } = true;
    public bool CompressColorLightmap { get; set; }
    public string RotationPolicy { get; set; } = "RotateWithRoom";
    public string TransparentPolicy { get; set; } = "Realtime";
    public string DynamicObjectPolicy { get; set; } = "LightProbes";
    public bool BakeEdgarConnectors { get; set; }
    public bool DoubleSidedConnectorBake { get; set; }
    public bool VertexColorFallback { get; set; }
}

public sealed class ReflectionProbeProfile
{
    public bool Enabled { get; set; } = true;
    public int Resolution { get; set; } = 256;
    public float BlendDistance { get; set; } = 0.5f;
    public bool BoxProjection { get; set; } = true;
}

public sealed class ExteriorFillProfile
{
    public bool Enabled { get; set; }
    // When enabled, exterior facade renderers are baked in a dedicated
    // validation scene and extracted to a separate portable lighting asset.
    public bool SeparatePortableBake { get; set; }
    public List<string> IsolatedAssetIds { get; set; } = new();
    public Float4 Color { get; set; } = new(0.55f, 0.72f, 0.8f, 1f);
    public float Intensity { get; set; } = 12f;
    public float Distance { get; set; } = 2.5f;
    public bool CastShadow { get; set; } = true;
}

public sealed class SpecularProxyProfile
{
    public bool Enabled { get; set; }
    public float IntensityMultiplier { get; set; } = 1f;
    public float RangeMultiplier { get; set; } = 1f;
    public float SpotAngle { get; set; } = 110f;
    public float InnerSpotRatio { get; set; } = 0.65f;
    public int RenderingLayer { get; set; } = 2;
    public float MetallicThreshold { get; set; } = 0.35f;
}

public sealed class LightProfile
{
    public string Name { get; set; } = "Area Light";
    public string Type { get; set; } = "Area";
    public Float3 Position { get; set; } = new();
    public Float3 Euler { get; set; } = new(50, -30, 0);
    public Float4 Color { get; set; } = new(1, 1, 1, 1);
    public float Intensity { get; set; } = 500f;
    public float Range { get; set; } = 10f;
    public float AreaSize { get; set; } = 4f;
    public bool Baked { get; set; } = true;
}

public sealed class EdgarProfile
{
    public bool Enabled { get; set; }
    public string GeneratorSettings { get; set; } = "Assets/Resources/Level/GeneratorSettings.asset";
    public string DoorPrefab { get; set; } = "Assets/Resources/Level/Door.prefab";
    public bool AllowRotation { get; set; } = true;
    public List<Int3> OccupiedCells { get; set; } = new();
    public List<EdgarDoorProfile> Doors { get; set; } = new();
}

public sealed class EdgarDoorProfile
{
    public string Name { get; set; } = "Door";
    public Float3 Position { get; set; } = new();
    public Int3 Direction { get; set; } = new(1, 0, 0);
    public int Width { get; set; } = 1;
    public int Height { get; set; } = 1;
    public int Repeat { get; set; }
}

public sealed class BoundaryFacadeProfile
{
    public bool Enabled { get; set; }
    public string DefaultCellPrefab { get; set; } = "";
    public List<BoundaryFacadeOverrideProfile> Overrides { get; set; } = new();
}

public sealed class BoundaryFacadeOverrideProfile
{
    public Int3 LocalCell { get; set; } = new();
    public string Direction { get; set; } = "North";
    public string Prefab { get; set; } = "";
}

public sealed class AssetProfile
{
    public string AssetId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Category { get; set; } = "Props";
    public string? SourceObject { get; set; }
    public string? SourceCollection { get; set; }
    public string ExportMode { get; set; } = "Hierarchy";
    public string? ExportRole { get; set; }
    public string ModifierPolicy { get; set; } = "Keep";
    public string ColliderPolicy { get; set; } = "None";
    public bool IncludeInRoom { get; set; } = true;
    public bool DefinesBoundaryOpening { get; set; }
    public int? ExpectedMeshCount { get; set; }
    public List<string> RequiredExportObjects { get; set; } = new();
    public List<RequiredNameCountProfile> RequiredNameCounts { get; set; } = new();
    public List<string> ExcludeObjects { get; set; } = new();
    public List<string> ExcludeCollections { get; set; } = new();
    public List<JoinGroupProfile> JoinGroups { get; set; } = new();
}

public sealed class RequiredNameCountProfile
{
    public string Prefix { get; set; } = "";
    public int Minimum { get; set; } = 1;
}

public sealed class JoinGroupProfile
{
    public string Id { get; set; } = "";
    public List<string> Objects { get; set; } = new();
    public string ResultName { get; set; } = "";
}

public sealed class RasterizeGroupProfile
{
    public string Id { get; set; } = "";
    public string RootObject { get; set; } = "";
    public string BackgroundObject { get; set; } = "";
    public List<string> ContentObjects { get; set; } = new();
    public string OutputObject { get; set; } = "";
    public string OutputMaterial { get; set; } = "";
    public string TexturePath { get; set; } = "";
    public string ProjectionAxis { get; set; } = "-Y";
    public int Width { get; set; } = 2048;
    public int? Height { get; set; }
    public float SurfaceOffset { get; set; } = 0.002f;
    public float Roughness { get; set; } = 0.72f;
    public List<RasterColorAdjustmentProfile> ColorAdjustments { get; set; } = new();
}

public sealed class RasterColorAdjustmentProfile
{
    public string Id { get; set; } = "";
    public List<float> Region { get; set; } = new() { 0f, 0f, 1f, 1f };
    public float HueMin { get; set; }
    public float HueMax { get; set; } = 1f;
    public float SaturationMin { get; set; }
    public float SaturationMax { get; set; } = 1f;
    public float ValueMin { get; set; }
    public float ValueMax { get; set; } = 1f;
    public float TargetValueMax { get; set; } = 1f;
}

public sealed class MaterialOverrideProfile
{
    public string SourceMaterial { get; set; } = "";
    public string UnityMaterial { get; set; } = "";
    public string MaterialClass { get; set; } = "";
    public string? BaseTexture { get; set; }
    public List<float>? BaseTextureScale { get; set; }
    // Profile JSON shares the Blender-side schema, where colors are RGBA arrays.
    // Keep these as arrays so the web host can validate the same file Blender reads.
    public List<float>? BaseColor { get; set; }
    public float? Metallic { get; set; }
    public float? Smoothness { get; set; }
    public bool? Transparent { get; set; }
    public float? AlphaCutoff { get; set; }
    public List<float>? EmissionColor { get; set; }
    public float? EmissionIntensity { get; set; }
}

public sealed class MaterialClassProfile
{
    public float AlbedoMultiplier { get; set; } = 1f;
    public float? Metallic { get; set; }
    public float? Smoothness { get; set; }
    public float? EmissionIntensity { get; set; }
}

public record Float3(float X = 0, float Y = 0, float Z = 0);
public record Float4(float X = 0, float Y = 0, float Z = 0, float W = 1);
public record Int3(int X = 0, int Y = 0, int Z = 0);
