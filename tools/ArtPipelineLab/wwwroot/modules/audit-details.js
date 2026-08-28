window.ArtPipelineModules.auditDetails = function (app) {
  "use strict";
  const { $, json, state, escapeHtml, terminal } = app;
  function renderAuditDetails() {
    renderAssetDetails();
    renderObjectDetails();
    renderMaterialDetails();
    renderSceneBatching();
    app.lighting.renderLookdevDetails();
  }
  function renderObjectDetails() {
    const visible =
      !!state.audit &&
      (state.current?.state === "Failed" || !!state.audit.fatalIssues?.length);
    $("#objectDiagnostics").hidden = !visible;
    $("#modifierMetric").hidden = !visible;
    if (!visible) {
      $("#objectRows").innerHTML = "";
      return;
    }
    const byName = new Map((state.audit.objects || []).map((o) => [o.name, o]));
    const depth = (o) => {
      let d = 0,
        p = o.parent,
        seen = new Set();
      while (p && byName.has(p) && !seen.has(p)) {
        seen.add(p);
        d++;
        p = byName.get(p).parent;
      }
      return d;
    };
    $("#objectSummary").textContent =
      `${state.audit.objectCount} 个对象 · ${state.audit.modifierCount} 个修改器`;
    $("#objectRows").innerHTML = (state.audit.objects || [])
      .map((o) => {
        const mesh = o.mesh ? `${o.mesh.vertices}v / ${o.mesh.polygons}f` : "—";
        const mats = o.mesh?.materials?.filter(Boolean).join(" · ") || "—";
        const modifiers = (o.modifiers || [])
          .map((m) => m.name || m.type)
          .join(" · ");
        const previewHidden =
          o.renderHidden || o.viewportHidden ? "预览隐藏（仍会导出）" : "";
        const exportDisabled =
          o.explicitExportEnabled === false ? "显式禁止导出" : "";
        const surfaceClass = o.surfaceClass ? `表面分类 ${o.surfaceClass}` : "";
        const templateDecal = o.templateDecal
          ? "Decal 样板（仅资产库，不进入场景）"
          : "";
        const risks = [
          ...(o.joinBlockedReasons || []),
          previewHidden,
          exportDisabled,
          surfaceClass,
          templateDecal,
        ]
          .filter(Boolean)
          .join("；");
        return `<tr><td><code>${"↳ ".repeat(depth(o))}${escapeHtml(o.technicalName || o.name)}</code><br><small>${escapeHtml(o.name)}</small></td><td>${escapeHtml(o.type)}</td><td>${mesh}</td><td>${escapeHtml(mats)}</td><td class="${exportDisabled ? "risk" : ""}">${escapeHtml([modifiers, risks].filter(Boolean).join(" / ") || "—")}</td></tr>`;
      })
      .join("");
  }
  function renderMaterialDetails() {
    const unsupported = state.audit.materials.filter(
        (m) => !m.supported,
      ).length,
      classifications = new Map(
        (state.audit.materialClassifications || []).map((x) => [
          x.sourceMaterial,
          x,
        ]),
      ),
      classified = [...(state.audit.materialClassifications || [])].filter(
        (x) => x.materialClass !== "Unclassified",
      ).length;
    $("#materialSummary").textContent =
      `${state.audit.materialCount} 个材质 · ${classified} 个已分类 · ${(state.audit.materialClassifications || []).length - classified} 个沿用源材质 · ${(state.audit.exactMaterialDuplicateGroups || []).length + (state.audit.libraryMaterialDuplicateGroups || []).length} 组可复用${unsupported ? ` · ${unsupported} 个警告` : ""}`;
    $("#materialRows").innerHTML = state.audit.materials
      .map((m) => {
        const c = classifications.get(m.name) || {},
          source =
            c.provenance === "BlenderMaterial"
              ? "Material 属性"
              : c.provenance === "BlenderObject"
                ? "Mesh 对象属性"
                : c.provenance === "ProfileOverride"
                  ? "Profile 显式覆盖"
                  : c.provenance === "ShaderProperties"
                    ? "自动识别（着色器）"
                    : "未分类";
        return `<tr><td><code>${escapeHtml(m.name)}</code></td><td><span class="tag ${c.materialClass && c.materialClass !== "Unclassified" ? "exact" : "low"}">${escapeHtml(c.materialClass || "Unclassified")}</span></td><td>${escapeHtml(source)}</td><td class="${m.supported ? "ok" : "risk"}">${m.supported ? "可转换" : "需人工处理"}</td><td>${escapeHtml((m.nodeTypes || []).join(" · ") || "—")}</td><td>${escapeHtml(m.reason || "—")}</td></tr>`;
      })
      .join("");
  }
  function renderAssetDetails() {
    const assets = state.audit?.assetRecords || [],
      raster = state.audit?.rasterizeGroups || [];
    $("#assetCount").textContent = assets.length;
    $("#assetSummary").textContent =
      `${assets.length} 个资产 · ${(state.audit?.discoveredAssets || []).length} 个自动发现 · ${assets.filter((a) => a.templateDecal).length} 个仅资产库 Decal 样板 · ${raster.length} 个贴图化组`;
    $("#assetRows").innerHTML = [
      ...assets.map(
        (a) =>
          `<tr><td><code>${escapeHtml(a.assetId)}</code></td><td>${escapeHtml(a.provenance || "Profile")}</td><td>${escapeHtml(a.source)}</td><td>${a.exportedMeshCount} Mesh${a.templateDecal ? " · 仅资产库，不进入场景" : ""}</td></tr>`,
      ),
      ...raster.map(
        (g) =>
          `<tr><td><code>${escapeHtml(g.id)}</code></td><td>贴图化</td><td>${escapeHtml((g.contentObjects || []).join(" · "))}</td><td>${g.alreadyRasterized ? "已完成" : g.willRasterize ? `${g.sourceVertexCount} 顶点 → 贴图` : "配置阻断"}</td></tr>`,
      ),
    ].join("");
  }
  function renderSceneBatching() {
    const batching = state.audit?.sceneBatching || {},
      eligible = batching.eligible || [],
      protectedItems = batching.protected || [];
    $("#sceneBatchingSummary").textContent =
      `${eligible.length} 个可合并 · ${protectedItems.length} 个保护`;
    $("#sceneBatchingAudit").innerHTML =
      `<p>程序已为 Unity 场景合批打上可解释 Tag；带可动、软体、转轴、动画、透明或 Decal 风险的对象不会参与合并。AI 复核时只需检查下列候选与保护理由。</p><p><strong>可合并：</strong>${eligible.map((x) => escapeHtml(`${x.assetId}/${x.object}`)).join(" · ") || "无"}</p><p><strong>已保护：</strong>${protectedItems.map((x) => `${escapeHtml(`${x.assetId}/${x.object}`)}（${escapeHtml((x.reasons || []).join("、"))}）`).join("<br>") || "无"}</p>`;
  }

  return {
    renderAuditDetails,
    renderObjectDetails,
    renderMaterialDetails,
    renderAssetDetails,
    renderSceneBatching,
  };
};
