using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SimDM.ArtPipelineLab;

public sealed partial class PipelineJobService
{
    public void Approve(string id, DecisionManifest decision)
    {
        PipelineJob job = Get(id);
        if (job.State != JobState.AwaitingApproval) throw new InvalidOperationException("任务当前不能确认。");
        if (!string.Equals(job.SourceSha256, decision.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(job.ProfileSha256, decision.ProfileSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("确认清单与本次审计指纹不一致。");
        if (string.IsNullOrWhiteSpace(job.AuditPath) || !File.Exists(job.AuditPath))
            throw new InvalidOperationException("审计报告不存在。");
        ArtPipelineProfile profile = _paths.LoadProfile(job.ProfileId, _json);
        decision.WriteBackSource |= profile.SourceWriteback.Automatic;
        if (decision.WriteBackSource && !profile.SourceWriteback.Enabled)
            throw new InvalidOperationException("当前 Profile 未授权源文件写回，请先保存自动清理设置并重新检查。");
        using (JsonDocument audit = JsonDocument.Parse(File.ReadAllText(job.AuditPath)))
        {
            if (audit.RootElement.TryGetProperty("fatalIssues", out JsonElement fatal) && fatal.GetArrayLength() > 0)
                throw new InvalidOperationException("审计存在不可覆盖的导出阻断项，请先修正 Profile 或源资产。");
            if (audit.RootElement.TryGetProperty("materialWarnings", out JsonElement warnings) &&
                warnings.GetArrayLength() > 0 && !decision.AcceptMaterialWarnings)
                throw new InvalidOperationException("请先检查并接受材质转换警告。");

            if (audit.RootElement.TryGetProperty("exportOwnership", out var ownership) &&
                ownership.TryGetProperty("conflicts", out var conflicts))
                foreach (var conflict in conflicts.EnumerateArray())
                {
                    string conflictId = conflict.GetProperty("id").GetString()!;
                    if (!decision.ExportOwnershipChoices.TryGetValue(conflictId, out string? owner) ||
                        !conflict.GetProperty("candidates").EnumerateArray().Any(c => c.GetProperty("assetId").GetString() == owner))
                        throw new InvalidOperationException("请先确认导出归属：" + conflictId);
                }

            // A single exact Asset Library candidate is deterministic, just
            // like file-local exact Mesh/material deduplication.  Make it an
            // execution invariant instead of trusting a transient checkbox.
            // Ambiguous groups remain an explicit human review gate.
            if (audit.RootElement.TryGetProperty("libraryDuplicateGroups", out JsonElement libraryGroups))
            {
                HashSet<string> approved = decision.ApprovedLibraryDuplicateGroups.ToHashSet(StringComparer.Ordinal);
                foreach (JsonElement group in libraryGroups.EnumerateArray())
                {
                    bool unique = group.TryGetProperty("uniqueCandidate", out JsonElement uniqueProperty)
                        ? uniqueProperty.GetBoolean()
                        : group.TryGetProperty("candidates", out JsonElement candidates) &&
                          candidates.GetArrayLength() == 1;
                    if (unique && group.TryGetProperty("id", out JsonElement groupId) &&
                        !string.IsNullOrWhiteSpace(groupId.GetString()))
                        approved.Add(groupId.GetString()!);
                }
                decision.ApprovedLibraryDuplicateGroups = approved.OrderBy(value => value).ToList();
            }
        }
        string path = Path.Combine(JobDirectory(job), "decision.json");
        WriteJsonAtomic(path, decision);
        job.DecisionPath = path;
        job.WriteBackSource = decision.WriteBackSource;
        Transition(job, JobState.Approved, "已确认，等待执行");
    }

    public PipelineJob SyncMeshCountContractsAndReaudit(string id, MeshCountContractSyncRequest request)
    {
        PipelineJob job = Get(id);
        if (job.State != JobState.AwaitingApproval)
            throw new InvalidOperationException("只能同步正在等待确认的审计任务。");
        if (request.AssetIds.Count == 0 && request.RemoveEmptyAssetIds.Count == 0)
            throw new InvalidOperationException("请至少选择一个结构合同差异。");
        if (!string.Equals(job.SourceSha256, request.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(job.ProfileSha256, request.ProfileSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("结构差异清单与当前审计指纹不一致，请重新审计。");
        if (string.IsNullOrWhiteSpace(job.AuditPath) || !File.Exists(job.AuditPath))
            throw new InvalidOperationException("审计报告不存在。");

        if (!_singleJob.Wait(0))
            throw new InvalidOperationException("其他 Blender/Unity 任务正在执行，请等待完成后再同步 Profile。");
        try
        {
            string profilePath = _paths.GetProfilePath(job.ProfileId);
            ArtPipelineProfile currentProfile = _paths.LoadProfile(job.ProfileId, _json);
            string sourcePath = _paths.ResolveRepositoryPath(currentProfile.SourceBlend, true);
            if (!string.Equals(PipelinePaths.Sha256File(sourcePath), job.SourceSha256,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(PipelinePaths.Sha256File(profilePath), job.ProfileSha256,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("源 Blender 或 Profile 已变化，旧差异不能写入，请重新审计。");

            using JsonDocument audit = JsonDocument.Parse(File.ReadAllText(job.AuditPath));
            if (!audit.RootElement.TryGetProperty("meshCountContractDrifts", out JsonElement driftArray))
                throw new InvalidOperationException("审计报告不包含可同步的 Mesh 数量差异。");
            Dictionary<string, int> available = driftArray.EnumerateArray().ToDictionary(
                item => item.GetProperty("assetId").GetString() ?? "",
                item => item.GetProperty("actual").GetInt32(),
                StringComparer.Ordinal);
            string[] selected = request.AssetIds.Distinct(StringComparer.Ordinal).ToArray();
            string[] unknown = selected.Where(assetId => !available.ContainsKey(assetId)).ToArray();
            if (unknown.Length > 0)
                throw new InvalidOperationException("差异已变化或不存在：" + string.Join("、", unknown));
            if (selected.Any(assetId => available[assetId] <= 0))
                throw new InvalidOperationException("不能把 expectedMeshCount 同步为 0；请修正或删除资产条目。");
            HashSet<string> removable = audit.RootElement.TryGetProperty("emptyAssetContracts", out JsonElement emptyArray)
                ? emptyArray.EnumerateArray()
                    .Select(item => item.GetProperty("assetId").GetString() ?? "")
                    .ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            string[] removeSelected = request.RemoveEmptyAssetIds.Distinct(StringComparer.Ordinal).ToArray();
            string[] nonEmpty = removeSelected.Where(assetId => !removable.Contains(assetId)).ToArray();
            if (nonEmpty.Length > 0)
                throw new InvalidOperationException("只能移除当次审计确认为空的资产合同：" + string.Join("、", nonEmpty));

            JsonNode profileNode = JsonNode.Parse(File.ReadAllText(profilePath))
                ?? throw new InvalidOperationException("无法解析 Profile JSON。");
            JsonArray assets = profileNode["assets"]?.AsArray()
                ?? throw new InvalidOperationException("Profile 缺少 assets 数组。");
            foreach (string assetId in selected)
            {
                JsonObject? asset = assets.OfType<JsonObject>().FirstOrDefault(item =>
                    string.Equals(item["assetId"]?.GetValue<string>(), assetId, StringComparison.Ordinal));
                if (asset is null) throw new InvalidOperationException($"Profile 中找不到资产 {assetId}。");
                asset["expectedMeshCount"] = available[assetId];
            }
            foreach (string assetId in removeSelected)
            {
                JsonObject? asset = assets.OfType<JsonObject>().FirstOrDefault(item =>
                    string.Equals(item["assetId"]?.GetValue<string>(), assetId, StringComparison.Ordinal));
                if (asset is null) throw new InvalidOperationException($"Profile 中找不到资产 {assetId}。");
                assets.Remove(asset);
            }

            string updatedJson = profileNode.ToJsonString(_json) + Environment.NewLine;
            ArtPipelineProfile updatedProfile = JsonSerializer.Deserialize<ArtPipelineProfile>(updatedJson, _json)
                ?? throw new InvalidOperationException("更新后的 Profile 无法反序列化。");
            _paths.ValidateProfile(updatedProfile);
            string temporary = profilePath + ".tmp";
            File.WriteAllText(temporary, updatedJson, Encoding.UTF8);
            File.Move(temporary, profilePath, overwrite: true);
            Transition(job, JobState.Cancelled,
                $"已同步 {selected.Length} 个 Mesh 数量合同、移除 {removeSelected.Length} 个空资产合同；旧审计已失效");
        }
        finally { _singleJob.Release(); }

        return StartAudit(job.ProfileId, job.CaptureReferenceRender);
    }

    public async Task<PipelineJob> StandardizeMeshGroupsAndReauditAsync(
        string id, MeshGroupStandardizationRequest request, CancellationToken token)
    {
        PipelineJob job = Get(id);
        if (job.State != JobState.AwaitingApproval)
            throw new InvalidOperationException("只能标准化正在等待确认的审计任务。");
        string[] selectedGroupIds = request.GroupIds
            .Where(groupId => !string.IsNullOrWhiteSpace(groupId))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (selectedGroupIds.Length == 0)
            throw new InvalidOperationException("请至少选择一个低置信 Mesh 候选组。");
        if (!string.Equals(job.SourceSha256, request.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(job.ProfileSha256, request.ProfileSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("候选清单与当前审计指纹不一致，请重新审计。");
        if (string.IsNullOrWhiteSpace(job.AuditPath) || !File.Exists(job.AuditPath))
            throw new InvalidOperationException("审计报告不存在。");

        if (!await _singleJob.WaitAsync(0, token))
            throw new InvalidOperationException("其他 Blender/Unity 任务正在执行，请等待完成后再标准化。");
        MeshStandardizationPaths? paths = null;
        try
        {
            ArtPipelineProfile profile = _paths.LoadProfile(job.ProfileId, _json);
            if (!profile.SourceWriteback.Enabled)
                throw new InvalidOperationException("此 Profile 未授权写回源 Blender，不能执行标准化。");
            string profilePath = _paths.GetProfilePath(job.ProfileId);
            string sourcePath = _paths.ResolveRepositoryPath(profile.SourceBlend, true);
            if (!string.Equals(PipelinePaths.Sha256File(sourcePath), job.SourceSha256,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(PipelinePaths.Sha256File(profilePath), job.ProfileSha256,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("源 Blender 或 Profile 已变化，旧候选不能执行，请重新审计。");

            using JsonDocument audit = JsonDocument.Parse(File.ReadAllText(job.AuditPath));
            if (!audit.RootElement.TryGetProperty("lowConfidenceGroups", out JsonElement lowGroups))
                throw new InvalidOperationException("审计报告不包含低置信 Mesh 候选组。");
            Dictionary<string, string[]> available = lowGroups.EnumerateArray().ToDictionary(
                group => group.GetProperty("id").GetString() ?? "",
                group => group.GetProperty("members").EnumerateArray()
                    .Select(member => member.GetString() ?? "")
                    .Where(member => !string.IsNullOrWhiteSpace(member))
                    .ToArray(),
                StringComparer.Ordinal);
            HashSet<string> geometryShareable = lowGroups.EnumerateArray()
                .Where(group => group.TryGetProperty("geometryShareable", out JsonElement shareable) &&
                                shareable.ValueKind == JsonValueKind.True)
                .Select(group => group.GetProperty("id").GetString() ?? "")
                .Where(groupId => !string.IsNullOrWhiteSpace(groupId))
                .ToHashSet(StringComparer.Ordinal);
            string[] unknown = selectedGroupIds.Where(groupId => !available.ContainsKey(groupId)).ToArray();
            if (unknown.Length > 0)
                throw new InvalidOperationException("候选已变化或不存在：" + string.Join("、", unknown));
            string[] notShareable = selectedGroupIds.Where(groupId => !geometryShareable.Contains(groupId)).ToArray();
            if (notShareable.Length > 0)
                throw new InvalidOperationException(
                    "以下候选只有尺寸/面数相似，但几何、UV 或颜色属性并不一致，不能执行共享 Mesh："
                    + string.Join("、", notShareable) + "。它们仅供人工/AI 判断，不会写回源文件。");
            string[] objectNames = selectedGroupIds.SelectMany(groupId => available[groupId])
                .Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            if (objectNames.Length < 2)
                throw new InvalidOperationException("标准化至少需要两个 Mesh 对象。");

            var selectedGroups = selectedGroupIds
                .OrderBy(groupId => groupId, StringComparer.Ordinal)
                .Select(groupId =>
                {
                    string fingerprint = Convert.ToHexString(SHA256.HashData(
                            Encoding.UTF8.GetBytes(groupId)))
                        .ToLowerInvariant()[..12];
                    return new
                    {
                        id = groupId,
                        meshName = "SIMDM_SHARED_" + fingerprint,
                        objects = available[groupId].Distinct(StringComparer.Ordinal)
                            .OrderBy(name => name, StringComparer.Ordinal).ToArray()
                    };
                }).ToArray();
            string[] overlaps = selectedGroups.SelectMany(group => group.objects)
                .GroupBy(name => name, StringComparer.Ordinal)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key)
                .OrderBy(name => name, StringComparer.Ordinal).ToArray();
            if (overlaps.Length > 0)
                throw new InvalidOperationException(
                    "同一对象出现在多个候选组中，不能安全地批量标准化：" + string.Join("、", overlaps));

            paths = _paths.GetMeshStandardizationPaths(profile, job.Id, DateTimeOffset.Now);
            string backupPath = _paths.ResolveRepositoryPath(paths.BackupRelativePath);
            string reportPath = _paths.ResolveRepositoryPath(paths.ReportRelativePath);
            string objectListPath = _paths.ResolveRepositoryPath(paths.ObjectListRelativePath);
            WriteJsonAtomic(objectListPath, selectedGroups);

            Transition(job, JobState.ProcessingBlender,
                $"逐组验证并原子标准化 {selectedGroups.Length} 组 Mesh 候选");
            int exit = await _blender.RunAsync(
                new[] { "-b", sourcePath, "--python-exit-code", "1", "--python", _paths.MeshStandardizationScript, "--",
                    "--groups-json", objectListPath,
                    "--expected-source-sha256", job.SourceSha256,
                    "--backup", backupPath, "--report", reportPath },
                line => Log(job, line), token);
            if (exit != 0 || !File.Exists(backupPath) || !File.Exists(reportPath))
            {
                string detail;
                lock (job.Logs)
                    detail = job.Logs.LastOrDefault(line =>
                        line.Contains("RuntimeError:", StringComparison.Ordinal) ||
                        line.Contains("JSONDecodeError:", StringComparison.Ordinal)) ?? "未收到 Blender 详细诊断";
                throw new InvalidOperationException(
                    $"Mesh 标准化失败，退出码 {exit}；只有通过全部精确校验时才会修改源文件。"
                    + $"若校验阶段已生成备份则会保留。详细原因：{detail}");
            }
            using JsonDocument report = JsonDocument.Parse(File.ReadAllText(reportPath));
            JsonElement root = report.RootElement;
            string before = root.GetProperty("sourceSha256Before").GetString() ?? "";
            string backupSha = root.GetProperty("backupSha256").GetString() ?? "";
            string after = root.GetProperty("sourceSha256After").GetString() ?? "";
            if (!string.Equals(before, job.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(backupSha, job.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(after) ||
                !string.Equals(PipelinePaths.Sha256File(backupPath), job.SourceSha256,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(PipelinePaths.Sha256File(sourcePath), after, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Mesh 标准化后的源文件、备份或报告校验失败。");
            job.SourceBackupPath = paths.BackupRelativePath;
            job.SourceWritebackReportPath = paths.ReportRelativePath;
            job.SourceSha256AfterWriteback = after;
            Transition(job, JobState.Cancelled,
                $"已逐组标准化 {selectedGroups.Length} 组、共 {objectNames.Length} 个 Mesh 对象；"
                + $"旧审计已失效，备份：{paths.BackupRelativePath}");
        }
        catch (Exception error)
        {
            if (job.State == JobState.ProcessingBlender)
            {
                job.Error = error.Message;
                Transition(job, JobState.AwaitingApproval, "Mesh 标准化验证未通过；源文件未被强制合并");
            }
            throw;
        }
        finally { _singleJob.Release(); }

        PipelineJob replacement = StartAudit(job.ProfileId, job.CaptureReferenceRender);
        if (paths is not null)
        {
            replacement.SourceBackupPath = paths.BackupRelativePath;
            replacement.SourceWritebackReportPath = paths.ReportRelativePath;
        }
        return replacement;
    }

}
