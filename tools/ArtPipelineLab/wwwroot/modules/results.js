window.ArtPipelineModules.results = function (app) {
  "use strict";
  const { $, json, state, escapeHtml, terminal } = app;
  async function renderResults() {
    const job = state.current;
    if (!job) return;
    try {
      const result = await json(`/api/jobs/${job.id}/result`);
      if (state.current?.id !== job.id) return;
      state.result = result;
      state.resultJobId = job.id;
      $("#edgarResult").textContent = result.edgarPrefab
        ? `已生成 Edgar 关卡模板：${result.edgarPrefab}`
        : "本次未生成 Edgar 关卡模板；可在转换设置中启用。";
      app.dashboard.render();
      const p = state.profiles.find((x) => x.id === job.profileId);
      const outputs = [...(result.outputs || [])];
      if (state.current.sourceBackupPath)
        outputs.unshift(state.current.sourceBackupPath);
      if (state.current.sourceWritebackReportPath)
        outputs.unshift(state.current.sourceWritebackReportPath);
      $("#results").classList.remove("hidden");
      renderSceneResult(result);
      $("#decalBatchingResult").innerHTML =
        `<div class="notice"><strong>Decal 自动合批</strong><div class="portable-checklist"><div class="portable-step done"><strong>✓ 合并网格</strong>${result.decalBatchCount || 0} 批，替代 ${result.decalBatchedRendererCount || 0} 个 Renderer</div><div class="portable-step done"><strong>✓ 实例化候选</strong>${result.decalInstancedRendererCount || 0} 个 Decal Renderer 已启用 GPU/SRP Instancing</div><div class="portable-step done"><strong>✓ 透明保护</strong>普通透明 Decal 不合并，保留正确排序</div></div></div>`;
      $("#portableLightingResult").innerHTML = result.portableLightingData
        ? `<div class="notice"><strong>两套便携光照域已提取并保存重载验证</strong><div class="portable-checklist"><div class="portable-step done"><strong>✓ 内墙 Renderer 绑定</strong>${result.portableLightingRendererCount || 0} 个稳定 bindingId</div><div class="portable-step done"><strong>✓ 内墙私有资源</strong>${result.portableLightingTextureCount || 0} 个光照 / 反射资源</div><div class="portable-step done"><strong>✓ 内墙缓存</strong>${result.portableLightingCacheHit ? "命中有效 Bake" : "本次重新烘焙并提取"}</div>${result.exteriorPortableLightingData ? `<div class="portable-step done"><strong>✓ 外墙独立资源</strong>${result.exteriorPortableLightingRendererCount || 0} 个 Renderer · ${result.exteriorPortableLightingTextureCount || 0} 个资源</div><div class="portable-step done"><strong>✓ 外墙缓存</strong>${result.exteriorPortableLightingCacheHit ? "命中有效 Bake" : "独立 Bake Scene 重新烘焙并提取"}</div>` : ""}<div class="portable-step done"><strong>✓ Prefab 目标</strong>${p?.edgarEnabled ? "Edgar Room Template" : "独立 ArtShell"}</div></div><p><strong>Interior</strong> <code>${escapeHtml(result.portableLightingData)}</code></p>${result.exteriorPortableLightingData ? `<p><strong>Exterior</strong> <code>${escapeHtml(result.exteriorPortableLightingData)}</code></p>` : ""}</div>`
        : `<div class="notice">${p?.portableLightingEnabled ? "Profile 要求私有光照，但本次没有生成数据；请查看上方错误与日志。" : "此 Profile 未启用房间私有烘焙光照，本阶段按配置跳过。"}</div>`;
      $("#resultLinks").innerHTML =
        outputs
          .map(
            (path) =>
              `<a href="/api/jobs/${state.current.id}/output/${path.split("/").map(encodeURIComponent).join("/")}" target="_blank">${escapeHtml(path)}</a>`,
          )
          .join("") || "没有可下载输出";
    } catch (e) {
      console.warn(e);
    }
  }
  function renderSceneResult(result) {
    $("#sceneMeshBatchingResult").innerHTML =
      `<div class="notice"><strong>场景模型自动合批</strong><div class="portable-checklist"><div class="portable-step done"><strong>✓ 合并网格</strong>${result.sceneMeshBatchCount || 0} 批，替代 ${result.sceneMeshBatchedRendererCount || 0} 个 Renderer</div><div class="portable-step done"><strong>✓ 风险保护</strong>${result.sceneMeshProtectedRendererCount || 0} 个 Renderer 未参与合并</div><div class="portable-step done"><strong>✓ 规则</strong>抽屉、门、转轴、软体床品、动画件、透明件与 Decal 保持独立</div></div></div>`;
  }

  return { renderResults, renderSceneResult };
};
