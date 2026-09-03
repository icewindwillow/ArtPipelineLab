window.ArtPipelineModules.lighting = function (app) {
  "use strict";
  const { $, json, state, escapeHtml, terminal } = app;
  function renderPortableProgress() {
    const p =
      (state.current &&
        state.profiles.find((x) => x.id === state.current.profileId)) ||
      app.profiles.selectedProfile();
    if (!p) return;
    if (!p.portableLightingEnabled) {
      $("#portableProgressSummary").textContent = "Profile 未启用，本阶段跳过";
      $("#portableProgressDetails").innerHTML =
        "<p>没有生成房间私有贴图或运行时绑定。</p>";
      return;
    }
    const logs = (state.current?.logs || []).join("\n"),
      stage = state.current?.stage || "等待审计";
    const completed = state.current?.state === "Completed",
      baked = completed || /提取房间私有烘焙光照|提取外墙独立烘焙光照|光照缓存命中/.test(logs),
      extracted = completed || /提取房间私有烘焙光照|提取外墙独立烘焙光照/.test(logs),
      attached =
        completed || /将私有光照绑定|生成并校验 Edgar Room Template/.test(logs);
    const activeBake = /光照烘焙中/.test(stage),
      activeExtract = /提取房间私有烘焙光照|提取外墙独立烘焙光照/.test(stage),
      activeAttach = /将私有光照绑定|Edgar Room Template/.test(stage);
    const item = (title, detail, done, active) =>
      `<div class="portable-step ${done ? "done" : active ? "active" : ""}"><strong>${done ? "✓ " : active ? "… " : ""}${title}</strong>${detail}</div>`;
    $("#portableProgressSummary").textContent = completed
      ? "已提取并写入 Prefab"
      : stage;
    $("#portableProgressDetails").innerHTML =
      `<p>网页会直接显示 Unity Editor 状态；透明玻璃、纸张、血迹和动态交互件保持实时路径，不参与私有 Lightmap。</p><div class="portable-checklist">${item("GPU 光照烘焙", p.lightmapper || "GPU", baked, activeBake)}${item("房间内墙贴图提取", "Interior · Color / Directional / Shadowmask / Reflection", extracted, activeExtract)}${item("外墙独立贴图提取", "Exterior · 独立 Bake Scene / 独立资源", extracted, activeExtract)}${item("稳定 Renderer 绑定", "bindingId + UV2 scale-offset", extracted, activeExtract)}${item("透明与 Decal 排除", p.portableLightingTransparentPolicy, extracted, activeExtract)}${item("Prefab 写入", p.edgarEnabled ? "Edgar Room Template" : "独立 ArtShell", attached, activeAttach)}${item("运行时恢复", p.portableLightingRotationPolicy, completed, false)}</div>`;
  }
  function renderLookdevDetails() {
    const l = state.audit.lookdev?.effective,
      c = l?.camera;
    $("#lookdevSummary").textContent = l
      ? `${l.render?.engine || "—"} · ${l.lights?.length || 0} 盏灯 · ${c?.projection || "无相机"}`
      : "未提取";
    $("#lookdevDetails").innerHTML = l
      ? `<p>有效值来自 Blender，Profile lookdevOverrides 只覆盖显式字段；审计报告保留逐字段 provenance。</p><p>分辨率 ${l.render.width}×${l.render.height} · ${escapeHtml(l.colorManagement?.viewTransform || "—")} · 曝光 ${l.colorManagement?.exposure ?? 0}</p>${state.audit.lookdev.referenceRender ? `<img src="/api/jobs/${state.current.id}/artifact/lookdev_reference.png" alt="Blender LookDev reference" style="max-width:100%;border-radius:10px">` : '<p class="risk">未生成 reference render。</p>'}`
      : "<p>未提取 LookDev。</p>";
  }

  return { renderPortableProgress, renderLookdevDetails };
};
