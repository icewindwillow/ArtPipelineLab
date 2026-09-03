window.ArtPipelineModules.review = function (app) {
  "use strict";
  const { $, json, state, escapeHtml, terminal } = app;
  async function loadAudit(id) {
    if (state.auditLoadingJob === id) return;
    state.auditLoadingJob = id;
    state.auditLoadError = "";
    app.jobs.renderJob();
    try {
      const report = await json(`/api/jobs/${id}/audit`);
      if (state.current?.id !== id) return;
      state.audit = report;
      renderAudit();
      app.ownership.render();
      app.auditDetails.renderAuditDetails();
    } catch (e) {
      if (state.current?.id !== id) return;
      state.audit = null;
      state.auditLoadError = e.message;
    } finally {
      if (state.auditLoadingJob === id) state.auditLoadingJob = null;
      if (state.current?.id === id) app.jobs.renderJob();
    }
    if (state.current?.id === id) await app.dashboard.maybeAutoContinue();
  }
  function renderReviewStatus() {
    const panel = $("#reviewStatus"),
      waiting = state.current?.state === "AwaitingApproval";
    panel.className = "notice hidden";
    if (
      !state.current ||
      (!waiting && !state.auditLoadError && state.current.state !== "Approved")
    )
      return;
    panel.className = "notice";
    if (state.auditLoadError) {
      panel.classList.add("blocked");
      panel.innerHTML = `<strong>审计清单加载失败，暂不能确认</strong><p>${escapeHtml(state.auditLoadError)}</p><button id="retryAudit" type="button">重新加载审计清单</button>`;
      $("#retryAudit").onclick = () => loadAudit(state.current.id);
      return;
    }
    if (state.current.state === "Approved") {
      panel.innerHTML =
        "<strong>清单已确认，尚未执行</strong><p>点击“执行完整流水线”开始转换。</p>";
      return;
    }
    if (!state.audit || state.auditLoadingJob === state.current.id) {
      $("#state").textContent = "正在加载审计清单";
      panel.textContent = "审计已结束，正在加载人工处理清单…";
      return;
    }
    const fatal = state.audit.fatalIssues || [],
      warnings = state.audit.materialWarnings || [];
    if (fatal.length) {
      panel.classList.add("blocked");
      $("#state").textContent = `审计阻断（${fatal.length} 项）`;
      $("#stage").textContent =
        "需要修复源资产或 Profile，再重新审计；不能直接确认";
      const missingIds = fatal.some((issue) =>
        issue.includes("缺少稳定 ASCII"),
      );
      panel.innerHTML = `<strong>审计完成，但有 ${fatal.length} 个导出阻断项</strong><p>当前任务没有继续运行；“确认清单”和“执行完整流水线”已禁用。${missingIds ? "请为下列可复用根补齐稳定的 ASCII SIMDM_AssetId / 技术名称，保存 Blender 后重新审计。" : "请按下方清单修复源资产或 Profile；结构合同差异可使用清单中的同步操作重新审计。"}</p><a href="#blocking">查看 ${fatal.length} 个阻断项及处理说明 ↓</a>`;
    } else {
      const gate = app.dashboard.reviewGate();
      panel.innerHTML = gate.required
        ? "<strong>检查发现待处理项</strong><p>请先点击“AI 处理”，完成处理后回到主面板确认并开始转换。</p>"
        : "<strong>检查通过</strong><p>本次新建的处理任务会自动开始转换，无需再次确认；恢复的历史任务需点击“继续处理”。</p>";
    }
  }
  function renderAudit() {
    if (!state.audit) return;
    const exact = state.audit.exactDuplicateGroups || [],
      assetExact = state.audit.exactAssetDuplicateGroups || [],
      library = state.audit.libraryDuplicateGroups || [],
      materialExact = state.audit.exactMaterialDuplicateGroups || [],
      libraryMaterials = state.audit.libraryMaterialDuplicateGroups || [],
      joins = (state.audit.joinGroups || []).filter((g) => !g.alreadyJoined);
    $("#meshCount").textContent =
      `${state.audit.meshCount} / ${state.audit.objectCount}`;
    const uniqueLibrary = library.filter(
      (g) => g.uniqueCandidate ?? (g.candidates || []).length === 1,
    ).length;
    $("#duplicateCount").textContent =
      `${exact.length} 自动 Mesh / ${assetExact.length} 自动 Prefab / ${materialExact.length + libraryMaterials.length} 自动材质 / ${uniqueLibrary} 资产库默认选中`;
    $("#modifierCount").textContent = state.audit.modifierCount;
    const items = [];
    for (const g of library) {
      const unique = g.uniqueCandidate ?? (g.candidates || []).length === 1;
      if (!unique) items.push(groupHtml(g, "library", false));
    }
    for (const g of state.audit.lowConfidenceGroups || [])
      items.push(groupHtml(g, "standardize", g.geometryShareable === true));
    for (const g of joins) items.push(groupHtml(g, "join", true));
    const automatic =
      exact.length +
      assetExact.length +
      materialExact.length +
      libraryMaterials.length;
    const autoInfo =
      automatic + uniqueLibrary
        ? `<div class="notice">${exact.length} 组精确 Mesh 将自动共享 datablock；${assetExact.length} 组完全相同资产将自动复用一个 Unity Prefab；${materialExact.length} 组文件内等价材质将自动归一；${libraryMaterials.length} 组库内完全等价材质将自动替换为共享材质；${uniqueLibrary} 组唯一资产库精确命中由服务端强制自动处理。这些确定性操作不再显示可取消勾选框；若链接失败，任务会明确报错而不会静默跳过。</div>`
        : "";
    $("#groups").className = "groups";
    const canStandardize =
      app.profiles.selectedProfile()?.sourceWritebackEnabled &&
      (state.audit.lowConfidenceGroups || []).length > 0;
    const standardizeInfo = canStandardize
      ? `<div class="notice standardize-actions"><strong>AI 辅助标准化</strong><p>可同时选择多组候选。工具会逐组独立验证几何、拓扑、UV、颜色属性和修改器；材质不同时保留对象级材质。所有组选中项都通过后才会统一备份、原子写回源 Blender，然后自动重审。</p><button id="standardizeMeshGroups" type="button" disabled>验证并标准化选中 Mesh</button></div>`
      : "";
    const coverage = state.audit.profileCoverage || {};
    const coverageInfo = coverage.requiresAiReview
      ? `<div class="notice blocked"><strong>Profile 覆盖存在待校验内容</strong><p>程序扫描发现 ${coverage.uncoveredMeshCount || 0} 个 Mesh 尚未归属 Profile（${(coverage.uncoveredCollections || []).length} 个集合）。请点击上方“AI 处理”进行校验；AI 只会提出可应用的 Profile 补丁，未完成校验前不要继续导出。</p><details><summary>查看未覆盖集合</summary>${(coverage.uncoveredCollections || []).map((item) => `<div><code>${escapeHtml(item.sourceCollection)}</code> · ${escapeHtml(item.category)} · ${item.uncoveredMeshCount} Mesh</div>`).join("")}</details></div>`
      : `<div class="notice"><strong>Profile 覆盖完整</strong><p>程序扫描确认当前场景中的 Mesh 已归属 Profile 资产或已明确排除。</p></div>`;
    const automaticIds = state.audit.automaticAssetIds || [];
    const namingInfo = automaticIds.length
      ? `<div class="notice"><strong>${automaticIds.length} 个资产将自动补齐技术 ID，无需人工取名</strong><p>已有 ID 保持不变，重名自动区分；转换时写入派生资产；启用自动写回时也同步到源文件。</p><details><summary>查看自动命名映射</summary>${automaticIds.map((item) => `${escapeHtml(item.object)} → <code>${escapeHtml(item.assetId)}</code>`).join("<br>")}</details></div>`
      : "";
    $("#groups").innerHTML =
      coverageInfo +
      namingInfo +
      autoInfo +
      standardizeInfo +
      (items.join("") ||
        '<div class="empty">没有需要人工确认的去重或合并项。</div>');
    const standardizeButton = $("#standardizeMeshGroups");
    if (standardizeButton) {
      const refresh = () =>
        (standardizeButton.disabled = !document.querySelector(
          "input[data-kind=standardize]:checked",
        ));
      document
        .querySelectorAll("input[data-kind=standardize]")
        .forEach((x) => (x.onchange = refresh));
      standardizeButton.onclick = standardizeSelectedMeshGroups;
      refresh();
    }

    const fatal = state.audit.fatalIssues || [],
      warnings = state.audit.materialWarnings || [],
      structuralWarnings = state.audit.structuralWarnings || [],
      deletions = state.audit.deletedReferenceImpacts || [],
      drifts = state.audit.meshCountContractDrifts || [],
      emptyAssets = state.audit.emptyAssetContracts || [],
      reusableCleanup = state.audit.reusableMetadataCleanupCandidates || [];
    if (
      fatal.length ||
      warnings.length ||
      structuralWarnings.length ||
      deletions.length ||
      drifts.length ||
      emptyAssets.length
    ) {
      $("#blocking").classList.remove("hidden");
      const deletionHtml = deletions.length
        ? `<strong>删除影响与资产库引用：</strong><br>${deletions
            .map((d) => {
              const owners = (d.libraryOwners || [])
                  .map((x) => x.reference)
                  .join(" · "),
                deps = (d.canonicalDependants || []).join(" · ");
              return `${escapeHtml(d.object)}：${d.referenced ? `已登记于 ${escapeHtml(owners || "未知资产")}${deps ? `；链接依赖 ${escapeHtml(deps)}` : ""}` : "资产库未发现引用"}`;
            })
            .join("<br>")}<br>`
        : "";
      const driftHtml =
        drifts.length || emptyAssets.length
          ? `<div class="contract-drift"><strong>Profile 结构合同已过期：</strong><p>新增 Mesh 默认勾选；Mesh 减少或空资产涉及删除，必须手动勾选确认。同步后旧审计会立即失效并自动重审。</p>${drifts.map((d) => `<label class="contract-drift-item"><input type="checkbox" data-kind="meshCountDrift" value="${escapeHtml(d.assetId)}" ${d.changeKind === "Added" ? "checked" : ""}><span><b>${escapeHtml(d.assetId)}</b><small>${escapeHtml(d.source)} · 预期 ${d.expected} → 实际 ${d.actual} · ${d.changeKind === "Added" ? "新增" : "减少"}</small><small>${(d.exportedMeshes || []).map(escapeHtml).join(" · ")}</small></span></label>`).join("")}${emptyAssets.map((d) => `<label class="contract-drift-item danger"><input type="checkbox" data-kind="emptyAssetRemoval" value="${escapeHtml(d.assetId)}"><span><b>${escapeHtml(d.assetId)}</b><small>${escapeHtml(d.source)} · 0 个可导出 Mesh</small><small>勾选后从 Profile 移除；下次流水线重建 ArtShell 和 pack Asset Library。</small></span></label>`).join("")}<button id="syncMeshCounts" type="button">同步选中结构变更并重新审计</button></div>`
          : "";
      const driftIds = new Set(drifts.map((d) => d.assetId)),
        emptyIds = new Set(emptyAssets.map((d) => d.assetId));
      const otherFatal = fatal.filter(
        (issue) =>
          ![...driftIds].some((id) =>
            issue.startsWith(`资产 ${id} 导出 Mesh 数量 `),
          ) &&
          ![...emptyIds].some(
            (id) => issue === `资产 ${id} 的源根节点存在，但没有可导出 Mesh`,
          ),
      );
      $("#blocking").innerHTML =
        deletionHtml +
        driftHtml +
        `${otherFatal.length ? `<strong>${otherFatal.length} 个不可覆盖的导出阻断项：</strong><br>${otherFatal.map(escapeHtml).join("<br>")}<br>` : ""}${reusableCleanup.length ? `<div class="notice"><strong>已安排 ${reusableCleanup.length} 项自动清理：</strong><br>这些对象没有 Mesh，只会在确认转换时移除残留的可复用标记；不会删除对象、材质或贴图。复核时若结构变化，将保留标记并生成冲突报告。</div>` : ""}${structuralWarnings.length ? `<details><summary>${structuralWarnings.length} 个非阻断结构警告（不影响确认）</summary>${structuralWarnings.map(escapeHtml).join("<br>")}</details>` : ""}${warnings.length ? `<strong>${warnings.length} 个材质警告：</strong><br>${warnings.map(escapeHtml).join("<br>")}<p>请通过主面板的“AI 处理”检查这些问题；完成后再确认转换。</p>` : ""}`;
      const syncButton = $("#syncMeshCounts");
      if (syncButton) {
        const refresh = () =>
          (syncButton.disabled = !document.querySelector(
            "input[data-kind=meshCountDrift]:checked,input[data-kind=emptyAssetRemoval]:checked",
          ));
        document
          .querySelectorAll(
            "input[data-kind=meshCountDrift],input[data-kind=emptyAssetRemoval]",
          )
          .forEach((x) => (x.onchange = refresh));
        syncButton.onclick = syncMeshCountContracts;
        refresh();
      }
      if (fatal.length) $("#approve").disabled = true;
    } else $("#blocking").classList.add("hidden");
  }
  async function syncMeshCountContracts() {
    const selected = [
        ...document.querySelectorAll("input[data-kind=meshCountDrift]:checked"),
      ].map((x) => x.value),
      removeEmpty = [
        ...document.querySelectorAll(
          "input[data-kind=emptyAssetRemoval]:checked",
        ),
      ].map((x) => x.value),
      drifts = state.audit?.meshCountContractDrifts || [];
    const reductions = drifts.filter(
      (d) => selected.includes(d.assetId) && d.changeKind !== "Added",
    );
    const warning =
      reductions.length || removeEmpty.length
        ? `\n\n其中 ${reductions.length} 项是 Mesh 减少，${removeEmpty.length} 项会从 Profile 移除空资产合同；请确认这些删除是有意的。`
        : "";
    if (
      !confirm(
        `同步 ${selected.length} 个 Mesh 计数，移除 ${removeEmpty.length} 个空资产合同。${warning}\n\n更新 Profile 后将作废旧确认清单并自动重新审计。继续吗？`,
      )
    )
      return;
    try {
      state.current = await json(
        `/api/jobs/${state.current.id}/sync-mesh-count-contracts`,
        {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            sourceSha256: state.current.sourceSha256,
            profileSha256: state.current.profileSha256,
            assetIds: selected,
            removeEmptyAssetIds: removeEmpty,
          }),
        },
      );
      state.audit = null;
      app.jobs.bindEvents();
      app.jobs.renderJob();
    } catch (e) {
      app.dashboard.showError(e);
    }
  }
  async function standardizeSelectedMeshGroups() {
    const groupIds = [
        ...document.querySelectorAll("input[data-kind=standardize]:checked"),
      ].map((x) => x.value),
      profile = app.profiles.selectedProfile();
    if (!groupIds.length) return;
    if (
      !confirm(
        `将逐组验证 ${groupIds.length} 组低置信候选。每组几何、拓扑、UV、颜色属性和修改器必须一致；不同组不会混合，材质差异会按对象保留。所有组通过后才会先备份并原子写回 ${profile?.sourceBlend || "源 Blender"}。\n\n如果 Blender 正打开此文件，完成后必须重新载入，不能用旧会话覆盖磁盘。继续吗？`,
      )
    )
      return;
    try {
      state.current = await json(
        `/api/jobs/${state.current.id}/standardize-mesh-groups`,
        {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            sourceSha256: state.current.sourceSha256,
            profileSha256: state.current.profileSha256,
            groupIds,
          }),
        },
      );
      state.audit = null;
      app.jobs.bindEvents();
      app.jobs.renderJob();
    } catch (e) {
      app.dashboard.showError(e);
      state.current = await json(`/api/jobs/${state.current.id}`).catch(
        () => state.current,
      );
      app.jobs.renderJob();
    }
  }
  function groupHtml(g, kind, checked) {
    const members = (g.members || g.objects || []).map(escapeHtml).join(" · ");
    const image = g.thumbnail
      ? `<img src="/api/jobs/${state.current.id}/artifact/${encodeURIComponent(g.thumbnail)}" alt="${escapeHtml(g.id)} 预览">`
      : "";
    const standardLabel =
      g.standardizationMode === "SharedGeometryPreserveMaterials"
        ? "共享几何并保留材质"
        : g.standardizationMode === "ExactSharedMesh"
          ? "可验证精确共享"
          : "仅供人工检查";
    const label =
      kind === "exact"
        ? "Mesh 精确重复"
        : kind === "assetExact"
          ? "复合资产精确重复"
          : kind === "library"
            ? "统一资产库精确命中"
            : kind === "join"
              ? "显式 Join"
              : kind === "standardize"
                ? standardLabel
                : "低置信候选";
    const disabled =
      (kind === "standardize" &&
        (!app.profiles.selectedProfile()?.sourceWritebackEnabled ||
          g.geometryShareable !== true)) ||
      (kind === "library" &&
        (g.uniqueCandidate ?? (g.candidates || []).length === 1) === false);
    const tagKind = kind === "standardize" ? "low" : kind;
    return `<div class="group"><input type="checkbox" data-kind="${kind}" value="${escapeHtml(g.id)}" ${checked ? "checked" : ""} ${disabled ? "disabled" : ""}><div><h3>${escapeHtml(g.id)}</h3><p><span class="tag ${tagKind}">${label}</span>${members}</p><p>${escapeHtml(g.reason || "")}</p></div>${image}</div>`;
  }
  function mount() {
    $("#approve").onclick = async () => {
      if (state.current?.state !== "AwaitingApproval" || !app.dashboard.reviewGate().canProceed ||
          state.settingsDirty || app.settings?.isBusy() || app.ai?.isBusy?.()) return;
      const exact = [
        ...document.querySelectorAll("input[data-kind=exact]:checked"),
      ].map((x) => x.value);
      const assetExact = [
        ...document.querySelectorAll("input[data-kind=assetExact]:checked"),
      ].map((x) => x.value);
      const library = [
        ...document.querySelectorAll("input[data-kind=library]:checked"),
      ].map((x) => x.value);
      const joins = [
        ...document.querySelectorAll("input[data-kind=join]:checked"),
      ].map((x) => x.value);
      try {
        const id = state.current.id;
        const updated = await json(`/api/jobs/${id}/approve`, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            schemaVersion: 1,
            sourceSha256: state.current.sourceSha256,
            profileSha256: state.current.profileSha256,
            approvedExactDuplicateGroups: exact,
            approvedAssetDuplicateGroups: assetExact,
            approvedLibraryDuplicateGroups: library,
            approvedJoinGroups: joins,
            exportOwnershipChoices: state.exportOwnershipChoices || {},
            // Only the user's post-AI confirmation may accept material warnings;
            // a legacy checkbox cannot bypass the AI gate.
            acceptMaterialWarnings:
              app.ai?.canContinue?.() || false,
            writeBackSource: $("#writeSource").checked,
          }),
        });
        if (state.current?.id !== id) return;
        state.current = updated;
        app.jobs.renderJob();
      } catch (e) {
        app.dashboard.showError(e);
      }
    };
  }
  return {
    loadAudit,
    renderReviewStatus,
    renderAudit,
    syncMeshCountContracts,
    standardizeSelectedMeshGroups,
    groupHtml,
    mount,
  };
};
