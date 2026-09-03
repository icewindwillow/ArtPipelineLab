window.ArtPipelineModules.profiles = function (app) {
  "use strict";
  const { $, json, state, escapeHtml, terminal } = app;
  let pickerGeneration = 0;
  async function init() {
    const loaded = await Promise.all([
      json("/api/profiles"),
      json("/api/health"),
    ]);
    state.profiles = loaded[0];
    const health = loaded[1];
    $("#profile").innerHTML = state.profiles
      .map(
        (p) =>
          `<option value="${escapeHtml(p.id)}" ${p.valid ? "" : "disabled"}>${escapeHtml(p.sourceBlend?.split("/").pop() || p.displayName)}${p.valid ? "" : " — 配置错误"}</option>`,
      )
      .join("");
    $("#profile").onchange = () => {
      state.blenderSelectionRequired = false;
      state.discoveredSourceBlend = "";
      renderWritebackOption();
      renderProfilePlan();
      app.lighting.renderPortableProgress();
      app.ai.renderAiButton();
      app.dashboard.render();
    };
    $("#health").className =
      "health " + (health.blender && health.unity ? "good" : "bad");
    $("#health").innerHTML =
      `<span class="pulse"></span>${health.blender ? "Blender ✓" : "Blender 缺失"} · ${health.unity ? "Unity ✓" : "Unity 缺失"}${health.unityEditorConnected ? " · Editor 在线" : ""}`;
    renderWritebackOption();
    renderProfilePlan();
    app.lighting.renderPortableProgress();
    await app.jobs.restoreJob();
    app.dashboard.render();
  }
  async function refreshProfiles(selectId) {
    state.profiles = await json("/api/profiles");
    $("#profile").innerHTML = state.profiles
      .map(
        (p) =>
          `<option value="${escapeHtml(p.id)}" ${p.valid ? "" : "disabled"}>${escapeHtml(p.sourceBlend?.split("/").pop() || p.displayName)}${p.valid ? "" : " — 配置错误"}</option>`,
      )
      .join("");
    if (selectId && state.profiles.some((p) => p.id === selectId))
      $("#profile").value = selectId;
    renderWritebackOption();
    renderProfilePlan();
    app.lighting.renderPortableProgress();
  }
  function selectedProfile() {
    return state.profiles.find((p) => p.id === $("#profile").value);
  }
  function closeFilePicker() {
    pickerGeneration++;
    $("#filePicker").close();
  }
  function selectFile(profileId, sourceBlend) {
    if (state.settingsDirty || app.settings?.isBusy()) {
      app.dashboard.showError(new Error("请先保存或重新载入当前文件的设置。"));
      return;
    }
    const profile = state.profiles.find((p) => p.id === profileId);
    if (!profile?.valid) return;
    if (state.current) app.jobs.clearForSettings();
    $("#profile").value = profileId;
    state.discoveredSourceBlend = sourceBlend || profile.sourceBlend;
    state.blenderSelectionRequired = false;
    closeFilePicker();
    renderWritebackOption();
    renderProfilePlan();
    app.lighting.renderPortableProgress();
    app.ai.renderAiButton();
  }
  async function openFilePicker() {
    $("#fileProfile").innerHTML = $("#profile").innerHTML;
    $("#fileProfile").value = $("#profile").value;
    $("#filePicker").classList.remove("hidden");
    if (!$("#filePicker").open) $("#filePicker").showModal();
    await discoverBlenderSessions();
  }
  async function discoverBlenderSessions() {
    const version = ++pickerGeneration;
    const panel = $("#blenderSessions");
    panel.classList.remove("hidden");
    panel.innerHTML = "<p>正在查找已打开的 Blender 文件…</p>";
    try {
      const found = await json("/api/blender/sessions");
      if (version !== pickerGeneration) return;
      const sessions = found.sessions || [],
        fallback = found.repositoryCandidates || [];
      const warning = found.warning
        ? `<p class="risk">${escapeHtml(found.warning)}</p>`
        : "";
      const windowList = sessions.length
        ? `<div class="blender-session-list">${sessions.map((s) => sessionHtml(s)).join("")}</div>`
        : "<p>没有读取到 Blender 窗口。</p>";
      const fallbackList =
        !sessions.length && fallback.length
          ? `<p>可从仓库中已保存的源文件选择：</p><div class="blender-session-list">${fallback.map((s) => sessionHtml(s)).join("")}</div>`
          : "";
      panel.innerHTML = `${warning}${windowList}${fallbackList}`;
      panel
        .querySelectorAll("button[data-bootstrap]")
        .forEach(
          (button) =>
            (button.onclick = () => bootstrapProfile(button.dataset.bootstrap)),
        );
      panel
        .querySelectorAll("button[data-select-profile]")
        .forEach(
          (button) =>
            (button.onclick = () =>
              selectFile(button.dataset.selectProfile, button.dataset.source)),
        );
    } catch (e) {
      if (version !== pickerGeneration) return;
      panel.innerHTML = `<p class="risk">识别失败：${escapeHtml(e.message)}</p>`;
      app.dashboard.render();
    }
  }
  function sessionHtml(s) {
    const existing = s.existingProfileId;
    const action =
      existing && s.eligible
        ? `<button type="button" data-select-profile="${escapeHtml(existing)}" data-source="${escapeHtml(s.sourceBlend)}">使用这个文件</button>`
        : s.eligible
          ? `<button type="button" class="primary" data-bootstrap="${escapeHtml(s.sourceBlend)}">使用这个文件</button>`
          : '<button type="button" disabled>不可选</button>';
    return `<article class="blender-session"><div><strong>${escapeHtml(s.fileName)}</strong><code>${escapeHtml(s.sourceBlend || s.windowTitle)}</code><small>${escapeHtml(existing ? "已保存 · 可直接处理" : s.status)}</small></div>${action}</article>`;
  }
  async function bootstrapProfile(sourceBlend) {
    if (
      !confirm(
        `首次使用 ${sourceBlend.split("/").pop()}，将为它建立独立的转换配置和输出目录。源文件不会修改。继续吗？`,
      )
    )
      return;
    try {
      const result = await json("/api/profiles/bootstrap", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ sourceBlend }),
      });
      await refreshProfiles(result.profileId);
      state.discoveredSourceBlend = sourceBlend;
      state.blenderSelectionRequired = false;
      selectFile(result.profileId, sourceBlend);
    } catch (e) {
      alert(e.message);
    }
  }
  function renderWritebackOption() {
    const profile = selectedProfile();
    const automatic = !!profile?.sourceWritebackAutomatic;
    $("#writeSource").checked =
      state.current?.state === "AwaitingApproval"
        ? automatic
        : !!state.current?.writeBackSource;
    $("#writeSource").disabled = true;
    $("#sourcePolicy").textContent = automatic
      ? "自动清理源文件 · 保留备份"
      : "源文件只读";
  }
  function renderProfilePlan() {
    const p = selectedProfile();
    app.dashboard.render();
    if (!p) return;
    const enabled = p.portableLightingEnabled;
    $("#portablePlan").innerHTML = enabled
      ? `<div class="portable-plan-header"><strong>房间私有烘焙光照：随完整流水线自动执行</strong><span class="tag exact">PROFILE ENABLED</span></div><p>GPU Bake → 提取房间贴图与稳定 Renderer 绑定 → 写入 ${p.edgarEnabled ? "Edgar Room Template" : "独立 ArtShell Prefab"} → 运行时由 MaterialPropertyBlock 恢复。此阶段不依赖 Bakery，也不把光照写进共享 Mesh。</p><div class="portable-plan-grid"><div class="portable-chip"><strong>${escapeHtml(p.lightmapper || "GPU")}</strong>Unity Lightmapper</div><div class="portable-chip"><strong>${escapeHtml(p.portableLightingMode)}</strong>数据模式</div><div class="portable-chip"><strong>${escapeHtml(p.portableLightingRotationPolicy)}</strong>旋转策略</div><div class="portable-chip"><strong>${p.edgarEnabled ? "Edgar Prefab" : "ArtShell Prefab"}</strong>绑定目标</div><div class="portable-chip"><strong>${p.portableLightingIncludeDirectionalMap ? "包含" : "不包含"}</strong>Directional Map</div><div class="portable-chip"><strong>${p.portableLightingIncludeShadowMask ? "包含" : "不包含"}</strong>Shadowmask</div><div class="portable-chip"><strong>${p.portableLightingIncludeReflectionCubemap ? "包含" : "不包含"}</strong>Reflection Cubemap</div><div class="portable-chip"><strong>${escapeHtml(p.portableLightingTransparentPolicy)} / ${escapeHtml(p.portableLightingDynamicObjectPolicy)}</strong>透明 / 动态策略</div></div>`
      : `<div class="portable-plan-header"><strong>房间私有烘焙光照：此 Profile 未启用</strong><span class="tag low">SKIPPED</span></div><p>完整流水线仍会生成普通验收 Scene；需要房间随 Edgar 运行时携带烘焙间接光时，可在上方转换设置中启用“房间私有烘焙光照”。</p>`;
  }
  function mount() {
    $("#register").onclick = async () => {
      if (
        !confirm(
          "将仓库内 Blender/AssetLibrary/SimDM 注册到本机 Blender 偏好设置。继续吗？",
        )
      )
        return;
      try {
        await json("/api/asset-library/register", { method: "POST" });
        alert("已注册 SimDM Asset Library。");
      } catch (e) {
        alert(e.message);
      }
    };
    $("#discoverBlender").onclick = openFilePicker;
    $("#filePickerClose").onclick = closeFilePicker;
    $("#filePicker").oncancel = (event) => {
      event.preventDefault();
      closeFilePicker();
    };
    $("#useSavedFile").onclick = () => selectFile($("#fileProfile").value);
  }
  return {
    init,
    refreshProfiles,
    selectedProfile,
    discoverBlenderSessions,
    sessionHtml,
    bootstrapProfile,
    renderWritebackOption,
    renderProfilePlan,
    mount,
  };
};
