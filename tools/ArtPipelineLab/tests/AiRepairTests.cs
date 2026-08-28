using System.Text.Json;
using System.Text.Json.Nodes;

namespace SimDM.ArtPipelineLab;

internal static class AiRepairTests
{
    private static JsonObject Parse(string value) => JsonNode.Parse(value)!.AsObject();

    internal static void Run(Action<bool, string> check)
    {
        var profile = Parse("""{"packId":"Fixture","materialClasses":{"Existing":{"metallic":0.2}},"unrelated":{"keep":true}}""");
        var audit = Parse("""{"materialClassifications":[{"materialClass":"Missing"},{"materialClass":"Existing"},{"materialClass":"Unclassified"}]}""");
        var reference = Parse("""{"materialClasses":{"Missing":{"metallic":0.0},"Existing":{"metallic":1.0},"Unused":{}}}""");
        var candidates = AiRepairService.BuildCandidates(profile, audit, [("fixture", reference)]);
        check(candidates.Count == 1 && candidates[0].ClassName == "Missing", "AI only proposes missing declared classes");
        var context = new AiRepairContext("job", "profile", "source", "profile-hash", "context", new(), candidates);
        var answer = new AiRepairAnswer("补齐现成分类", ["fixture:Missing"], []);
        var selected = AiRepairService.ValidateAnswer(answer, context);
        check(selected.Count == 1, "AI accepts server-issued candidate");
        bool rejected = false;
        try { AiRepairService.ValidateAnswer(answer with { CandidateIds = ["../../source.blend"] }, context); }
        catch (InvalidOperationException) { rejected = true; }
        check(rejected, "AI rejects invented candidate/path");
        rejected = false;
        try { AiRepairService.ValidateAnswer(answer with { Summary = null! }, context); }
        catch (InvalidOperationException) { rejected = true; }
        check(rejected, "AI rejects malformed output");
        var conflicting = new AiMaterialCandidate("other:Missing", "Missing", "other", new());
        rejected = false;
        try { AiRepairService.ValidateAnswer(answer with { CandidateIds = ["fixture:Missing", "other:Missing"] },
            context with { Candidates = [candidates[0], conflicting] }); }
        catch (InvalidOperationException) { rejected = true; }
        check(rejected, "AI rejects conflicting sources for same class");
        var patched = PipelineJobService.BuildAiPatchedProfile(profile, selected);
        check(patched["materialClasses"]?["Missing"]?["metallic"]?.GetValue<double>() == 0,
            "AI copies exact reference parameters");
        check(patched["unrelated"]?["keep"]?.GetValue<bool>() == true &&
            !profile["materialClasses"]!.AsObject().ContainsKey("Missing"), "AI patch preserves unrelated fields and input");
        rejected = false;
        try { PipelineJobService.BuildAiPatchedProfile(patched, selected); }
        catch (InvalidOperationException) { rejected = true; }
        check(rejected, "AI refuses overwriting existing rules");
        reference["materialClasses"]!["Missing"]!["metallic"] = 1;
        check(candidates[0].Settings["metallic"]!.GetValue<double>() == 0, "AI preview owns an immutable snapshot of parameters");
    }

    // Explicit opt-in network smoke test. Sends synthetic data only; no asset
    // names, audit logs, project files, credentials, or user data are included.
    internal static async Task RunLiveAsync()
    {
        var candidate = new AiMaterialCandidate("demo:DemoPaper", "DemoPaper", "demo",
            Parse("""{"metallic":0,"smoothness":0.1}"""));
        var payload = new JsonObject {
            ["profileId"] = "SyntheticTest", ["fatalIssues"] = new JsonArray("DemoPaper 未定义"),
            ["materialClasses"] = new JsonObject(),
            ["candidates"] = JsonSerializer.SerializeToNode(new[] { candidate }, AiRepairService.Json),
        };
        string output = await new CodexRepairClient().AnalyzeAsync(payload.ToJsonString(), CancellationToken.None);
        var answer = JsonSerializer.Deserialize<AiRepairAnswer>(output, AiRepairService.Json)!;
        var context = new AiRepairContext("test", "test", "", "", "", payload, [candidate]);
        if (AiRepairService.ValidateAnswer(answer, context).Count != 1)
            throw new InvalidOperationException("Synthetic AI test did not select the provided candidate.");
        Console.WriteLine("ART_PIPELINE_LIVE_AI_TEST_PASS");
    }
}
