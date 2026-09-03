using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SimDM.ArtPipelineLab;

public static class BackendSelfTests
{
    public static void Run(JsonSerializerOptions json)
    {
        var paths = new PipelinePaths();
        int passed = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("SELF_TEST_FAILED: " + name);
            passed++;
        }
        Check(Directory.Exists(paths.RepositoryRoot), "repository root");
        Check(paths.ResolveRepositoryPath("Assets").StartsWith(paths.RepositoryRoot, StringComparison.Ordinal), "safe relative path");
        Check(!BlenderPipelineClient.TryParseVisibleResponse("", out _),
            "empty Blender MCP response is unavailable, not parsed as JSON");
        Check(!BlenderPipelineClient.TryParseVisibleResponse("not-json", out _),
            "malformed Blender MCP response is unavailable");
        Check(BlenderPipelineClient.TryParseVisibleResponse("{\"status\":\"ok\"}", out string? visibleError) && visibleError is null,
            "valid Blender MCP response succeeds");
        Check(BlenderPipelineClient.TryParseVisibleResponse("{\"status\":\"error\",\"message\":\"fixture\"}", out visibleError) && visibleError == "fixture",
            "structured Blender MCP execution error remains an error");
        bool escaped = false;
        try { paths.ResolveRepositoryPath("../outside"); } catch (InvalidOperationException) { escaped = true; }
        Check(escaped, "path traversal rejected");
        foreach (string profilePath in Directory.EnumerateFiles(paths.ProfilesRoot, "*.json"))
        {
            string id = Path.GetFileNameWithoutExtension(profilePath);
            ArtPipelineProfile profile = paths.LoadProfile(id, json);
            Check(profile.PackId.Length > 0, "profile " + id);
        }
        ArtPipelineProfile writebackProfile = paths.LoadProfile("hospital_modular_v02", json);
        Check(writebackProfile.SourceWriteback.Enabled, "source writeback profile capability");
        ArtPipelineProfile portableProfile = paths.LoadProfile("hospital_waiting_hall", json);
        Check(portableProfile.Render.PortableLighting.Enabled &&
              string.Equals(portableProfile.Render.PortableLighting.Mode, "PrivateLightmap", StringComparison.Ordinal) &&
              string.Equals(portableProfile.Render.Lightmapper, "GPU", StringComparison.OrdinalIgnoreCase),
            "web profile exposes GPU private lighting plan");
        Check(portableProfile.Assets.Any(asset => asset.IncludeInRoom),
            "portable lighting has explicit ArtShell inputs");
        Check(portableProfile.Render.PortableLighting.TransparentPolicy == "Realtime" &&
              portableProfile.Render.PortableLighting.DynamicObjectPolicy == "LightProbes",
            "portable lighting realtime exclusion policies");
        SourceWritebackPaths writebackPaths = paths.GetSourceWritebackPaths(
            writebackProfile, "0123456789abcdef", new DateTimeOffset(2026, 8, 25, 12, 34, 56, TimeSpan.Zero));
        Check(writebackPaths.BackupRelativePath.StartsWith("Blender/Backups/ArtPipeline/", StringComparison.Ordinal),
            "source backup is repository scoped");
        Check(writebackPaths.ReportRelativePath == "Library/ArtPipeline/Jobs/0123456789abcdef/source-writeback.json",
            "source writeback report is job scoped");
        MeshStandardizationPaths standardizationPaths = paths.GetMeshStandardizationPaths(
            writebackProfile, "0123456789abcdef", new DateTimeOffset(2026, 8, 25, 12, 34, 56, TimeSpan.Zero));
        Check(standardizationPaths.BackupRelativePath.StartsWith(
                "Blender/Backups/ArtPipeline/", StringComparison.Ordinal),
            "mesh standardization backup is repository scoped");
        Check(standardizationPaths.ReportRelativePath ==
              "Library/ArtPipeline/Jobs/0123456789abcdef/mesh-standardization.json",
            "mesh standardization report is job scoped");
        Check(standardizationPaths.ObjectListRelativePath ==
              "Library/ArtPipeline/Jobs/0123456789abcdef/mesh-standardization-objects.json",
            "mesh standardization object list is job scoped");
        var settingsOriginal = JsonNode.Parse("""
            {"render":{"lightmapResolution":20,"unknown":{"keep":true}},"sourceBlend":"Blender/kept.blend",
            "materialClasses":{"GroundPaper":{"albedoMultiplier":1,"baseColor":[0.6,0.5,0.4,1],"extra":"keep"}}}
            """)!.AsObject();
        var settingsPatch = ProfileSettings.Patch(settingsOriginal, JsonNode.Parse("""
            {"render.lightmapResolution":32,"edgar.enabled":false,"materialClasses":{"GroundPaper":{"albedoMultiplier":0.7,"smoothness":null}}}
            """)!.AsObject());
        Check(settingsPatch["render"]!["unknown"]!["keep"]!.GetValue<bool>() &&
              settingsPatch["materialClasses"]!["GroundPaper"]!["baseColor"] is JsonArray &&
              settingsOriginal["render"]!["lightmapResolution"]!.GetValue<int>() == 20,
              "settings patch preserves unknown fields, class colors and original data");
        Check(ProfileSettings.Values(settingsOriginal)["edgar.enabled"]!.GetValue<bool>() == false,
            "settings default does not force Edgar");
        Check(ProfileSettings.Values(settingsOriginal)["render.portableLighting.enabled"]!.GetValue<bool>() &&
              new PortableLightingProfile().Enabled && !new PortableLightingProfile().BakeEdgarConnectors,
              "private room lighting defaults on without rebaking connector doors");
        var explicitOff = JsonNode.Parse("{\"render\":{\"portableLighting\":{\"enabled\":false}}}")!.AsObject();
        Check(!ProfileSettings.Values(explicitOff)["render.portableLighting.enabled"]!.GetValue<bool>() &&
              !explicitOff.Deserialize<ArtPipelineProfile>(json)!.Render.PortableLighting.Enabled,
              "explicit saved lighting opt-out survives defaults");
        Check(!ProfileSettings.Values(settingsOriginal)["sourceWriteback.automatic"]!.GetValue<bool>(),
              "existing writeback capability does not silently opt into automatic source edits");
        var autoCleanup = ProfileSettings.Patch(settingsOriginal, new JsonObject { ["sourceWriteback.automatic"] = true });
        Check(autoCleanup["sourceWriteback"]!["enabled"]!.GetValue<bool>() && autoCleanup["sourceWriteback"]!["automatic"]!.GetValue<bool>() && settingsOriginal["sourceWriteback"] is null,
              "explicit automatic cleanup setting grants capability without mutating original");
        var surfaceValues = ProfileSettings.Values(settingsOriginal)["materialClasses"]!;
        Check(surfaceValues["Glass"] is JsonObject && surfaceValues["Metal"] is JsonObject,
            "glass and metal appear independently before any explicit class override");
        var surfacePatch = ProfileSettings.Patch(settingsOriginal, JsonNode.Parse("""
            {"materialClasses":{"Glass":{"albedoMultiplier":0.8},"Metal":{"albedoMultiplier":1.3}}}
            """)!.AsObject());
        Check(surfacePatch["materialClasses"]!["Glass"]!["albedoMultiplier"]!.Deserialize<double>() == 0.8 &&
            surfacePatch["materialClasses"]!["Metal"]!["albedoMultiplier"]!.Deserialize<double>() == 1.3,
            "glass and metal settings persist independently");
        foreach (string invalid in new[] {
            "{\"sourceBlend\":\"Blender/other.blend\"}", "{\"render.lightmapResolution\":0}",
            "{\"render.lightmapMaxSize\":123}", "{\"edgar.enabled\":\"yes\"}",
            "{\"materialClasses\":{\"NewClass\":{\"albedoMultiplier\":1}}}",
            "{\"materialClasses\":{\"GroundPaper\":{\"baseColor\":[1,1,1,1]}}}",
            "{\"materialClasses\":{\"GroundPaper\":{\"albedoMultiplier\":5}}}",
            "{\"edgar.generatorSettings\":\"Assets/../outside.asset\"}" })
        {
            bool rejected = false;
            try { ProfileSettings.Patch(settingsOriginal, JsonNode.Parse(invalid)!.AsObject()); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "invalid settings rejected: " + invalid);
        }
        var clinic = paths.LoadProfile("hospital_emergency_reception_clinic_20x10", json);
        clinic.Render.PortableLighting.Enabled = true;
        paths.ValidateProfile(clinic);
        Check(clinic.Render.PortableLighting.Enabled,
            "explicit or metadata-discovered rooms can enable private lighting before audit resolves scope");
        clinic.Edgar.Enabled = true;
        clinic.Edgar.OccupiedCells.Clear();
        clinic.Edgar.Doors.Clear();
        bool missingDoors = false;
        try { ProfileSettings.ValidateEdgar(clinic, paths); } catch (InvalidOperationException) { missingDoors = true; }
        Check(missingDoors, "Edgar cannot be enabled without an explicit room contract");
        Check(ProfileSettings.CellSize(paths, "Assets/Resources/Level/GeneratorSettings.asset") == new Float3(2,2,2),
            "room grid reads actual generator cell size");
        var replay = JsonSerializer.Deserialize<PipelineJob>("{\"id\":\"0123456789abcdef0123456789abcdef\",\"state\":\"Completed\",\"logs\":[\"kept\"]}", json)!;
        Check(replay.Logs.SequenceEqual(new[] { "kept" }), "saved job restores execution record");
        // Exercise real save/revision/invalidation using only a disposable Profile.
        string settingsId = "settings_test_" + Guid.NewGuid().ToString("N");
        string fixturePath = Path.Combine(paths.ProfilesRoot, settingsId + ".json");
        string fixtureJobId = Guid.NewGuid().ToString("N");
        string fixtureDirectory = Path.Combine(paths.JobsRoot, fixtureJobId);
        string fixtureBackups = Path.Combine(paths.RuntimeRoot, "ProfileBackups", settingsId);
        try
        {
            File.Copy(paths.GetProfilePath("hospital_emergency_reception_clinic_20x10"), fixturePath);
            string before = PipelinePaths.Sha256File(fixturePath);
            var fixtureJob = new PipelineJob { Id = fixtureJobId, ProfileId = settingsId, State = JobState.AwaitingApproval, ProfileSha256 = before };
            Directory.CreateDirectory(fixtureDirectory);
            File.WriteAllText(Path.Combine(fixtureDirectory, "job-state.json"), JsonSerializer.Serialize(fixtureJob, json));
            var runner = new ProcessRunner();
            var service = new PipelineJobService(paths, new BlenderPipelineClient(paths, runner), new UnityPipelineClient(paths, runner), json);
            var reviewJob = service.Get(fixtureJobId);
            reviewJob.AuditPath = Path.Combine(fixtureDirectory, "audit.json");
            File.WriteAllText(reviewJob.AuditPath, "{}");
            var ownership = JsonNode.Parse("""
                {"conflicts":[{"id":"overlap","candidates":[{"assetId":"IndependentA"},{"assetId":"StaticB"}]}]}
                """)!;
            reviewJob.State = JobState.ProcessingBlender;
            service.RequestExportOwnershipReview(reviewJob, ownership, "需要确认");
            string firstReviewPath = reviewJob.AuditPath!;
            Check(reviewJob.State == JobState.AwaitingApproval && reviewJob.DecisionPath is null && reviewJob.Error is null,
                "ownership conflict pauses for decision without failing");
            var decision = new DecisionManifest { SourceSha256 = reviewJob.SourceSha256, ProfileSha256 = before };
            bool needsOwner = false;
            try { service.Approve(fixtureJobId, decision); } catch (InvalidOperationException) { needsOwner = true; }
            Check(needsOwner && reviewJob.State == JobState.AwaitingApproval, "blanket approval cannot bypass ownership decision");
            decision.ExportOwnershipChoices["overlap"] = "IndependentA";
            service.Approve(fixtureJobId, decision);
            Check(reviewJob.State == JobState.Approved, "explicit valid ownership choice can proceed without starting conversion");
            service.RequestExportOwnershipReview(reviewJob, ownership, "新冲突");
            Check(firstReviewPath != reviewJob.AuditPath && reviewJob.DecisionPath is null,
                "each fallback has a fresh audit revision and clears previous approval");
            bool staleConnectorSource = false;
            try { service.SaveProfileSettings(settingsId, new ProfileSettingsRequest { ProfileSha256 = before, EdgarSourceSha256 = "stale-source", Changes = new JsonObject() }); }
            catch (InvalidOperationException error) { staleConnectorSource = error.Message.Contains("识别后改变"); }
            Check(staleConnectorSource && PipelinePaths.Sha256File(fixturePath) == before,
                "connector draft from changed source never writes Profile");
            bool conflict = false;
            try { service.SaveProfileSettings(settingsId, new ProfileSettingsRequest { ProfileSha256 = "stale", Changes = new JsonObject() }); }
            catch (InvalidOperationException) { conflict = true; }
            Check(conflict && PipelinePaths.Sha256File(fixturePath) == before, "stale settings revision never writes");
            service.Get(fixtureJobId).State = JobState.ProcessingUnity;
            bool busyRejected = false;
            try { service.SaveProfileSettings(settingsId, new ProfileSettingsRequest { ProfileSha256 = before, Changes = new JsonObject() }); }
            catch (InvalidOperationException) { busyRejected = true; }
            Check(busyRejected, "settings locked while conversion is running");
            service.Get(fixtureJobId).State = JobState.AwaitingApproval;
            service.SaveProfileSettings(settingsId, new ProfileSettingsRequest { ProfileSha256 = before, Changes = new JsonObject { ["render.lightmapResolution"] = 31 } });
            Check(service.Get(fixtureJobId).State == JobState.Cancelled && paths.LoadProfile(settingsId, json).Render.LightmapResolution == 31,
                "save persists settings and invalidates old approval without starting work");
            Check(Directory.GetFiles(fixtureBackups).Any(f => PipelinePaths.Sha256File(f) == before), "settings save keeps exact pre-edit backup");
            var enabledNode = ProfileSettings.Patch(JsonNode.Parse(File.ReadAllText(fixturePath))!.AsObject(), new JsonObject { ["sourceWriteback.automatic"] = true });
            File.WriteAllText(fixturePath, enabledNode.ToJsonString());
            reviewJob.ProfileSha256 = PipelinePaths.Sha256File(fixturePath);
            reviewJob.State = JobState.AwaitingApproval;
            decision.ProfileSha256 = reviewJob.ProfileSha256;
            decision.WriteBackSource = false;
            service.Approve(fixtureJobId, decision);
            Check(reviewJob.WriteBackSource && decision.WriteBackSource && reviewJob.State == JobState.Approved,
                "automatic cleanup enters approved decision even when legacy client checkbox is false");
            enabledNode["sourceWriteback"]!["enabled"] = false;
            File.WriteAllText(fixturePath, enabledNode.ToJsonString());
            reviewJob.ProfileSha256 = PipelinePaths.Sha256File(fixturePath);
            decision.ProfileSha256 = reviewJob.ProfileSha256;
            reviewJob.State = JobState.AwaitingApproval;
            bool unauthorizedWrite = false;
            try { service.Approve(fixtureJobId, decision); } catch (InvalidOperationException) { unauthorizedWrite = true; }
            Check(unauthorizedWrite && reviewJob.State == JobState.AwaitingApproval,
                "automatic cleanup never bypasses profile writeback capability");

        }
        finally
        {
            if (File.Exists(fixturePath)) File.Delete(fixturePath);
            if (Directory.Exists(fixtureDirectory)) Directory.Delete(fixtureDirectory, true);
            if (Directory.Exists(fixtureBackups)) Directory.Delete(fixtureBackups, true);
        }
        AiRepairTests.Run(Check);
        Console.WriteLine($"ART_PIPELINE_SELF_TESTS_PASS={passed}");
    }
}
