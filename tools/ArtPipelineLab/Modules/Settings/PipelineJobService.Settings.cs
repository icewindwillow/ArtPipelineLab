using System.Text.Json;
using System.Text.Json.Nodes;

namespace SimDM.ArtPipelineLab;

public sealed partial class PipelineJobService
{
    public object GetProfileSettings(string id)
    {
        string path = _paths.GetProfilePath(id);
        // Hash exactly the bytes that were read, avoiding mismatched revision/data.
        byte[] bytes = File.ReadAllBytes(path);
        var node = JsonNode.Parse(bytes)!.AsObject();
        var profile = node.Deserialize<ArtPipelineProfile>(_json)!;
        return new {
            profileId = id, profileSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(),
            sourceBlend = profile.SourceBlend, values = ProfileSettings.Values(node),
            roomSize = profile.Room.SizeMeters,
            cellSize = ProfileSettings.CellSize(_paths, profile.Edgar.GeneratorSettings),
            artShellPrefab = profile.Unity.ArtShellPrefab, edgarPrefab = profile.Unity.EdgarPrefab,
        };
    }

    public object SaveProfileSettings(string id, ProfileSettingsRequest request)
    {
        if (!_singleJob.Wait(0)) throw new InvalidOperationException("流水线正在处理，请完成或取消后再保存设置。");
        try
        {
            if (_jobs.Values.Any(j => j.State is JobState.Queued or JobState.Auditing or JobState.ProcessingBlender or JobState.WaitingForUnity or JobState.ProcessingUnity))
                throw new InvalidOperationException("有任务正在处理或排队，请完成或取消后再保存设置。");
            string path = _paths.GetProfilePath(id);
            if (PipelinePaths.Sha256File(path) != request.ProfileSha256)
                throw new InvalidOperationException("配置已被其他操作修改。请重新载入设置后再保存。");
            var original = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            var patched = ProfileSettings.Patch(original, request.Changes);
            var profile = patched.Deserialize<ArtPipelineProfile>(_json)!;
            if (!string.IsNullOrEmpty(request.EdgarSourceSha256) &&
                PipelinePaths.Sha256File(_paths.ResolveRepositoryPath(profile.SourceBlend, true)) != request.EdgarSourceSha256)
                throw new InvalidOperationException("源文件已在连接点识别后改变，请重新识别再保存。");
            _paths.ValidateProfile(profile);
            ProfileSettings.ValidateEdgar(profile, _paths);
            if (!JsonNode.DeepEquals(original, patched))
            {
                string backup = Path.Combine(_paths.RuntimeRoot, "ProfileBackups", id, $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.json");
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(path, backup);
                WriteJsonAtomic(path, patched);
                foreach (var job in _jobs.Values.Where(j => j.ProfileId == id && j.State is JobState.AwaitingApproval or JobState.Approved))
                    Transition(job, JobState.Cancelled, "转换设置已修改，请重新检查并确认。");
            }
            return GetProfileSettings(id);
        }
        finally { _singleJob.Release(); }
    }
}
