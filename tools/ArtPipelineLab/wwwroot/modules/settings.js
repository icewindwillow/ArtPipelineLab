// Per-file settings draft. Explicit save, optimistic revision check, no conversion.
window.ArtPipelineModules.settings = function (app) {
  "use strict";
  const { $, state, json, escapeHtml: esc } = app;
  let loaded = null,
    draft = null,
    profileId = null,
    generation = 0,
    busy = false,
    failed = false,
    connectorSourceSha = null;
  const running = new Set([
    "Queued",
    "Auditing",
    "ProcessingBlender",
    "WaitingForUnity",
    "ProcessingUnity",
  ]);
  const names = {
    WallArtwork: "墙上画作",
    GroundPaper: "地面纸张",
    GroundBloodDecal: "地面血迹",
    Wall: "墙面",
    Floor: "地板",
    Metal: "金属",
    Glass: "玻璃",
    Fabric: "织物",
    Wood: "木材",
    Plastic: "塑料",
    Unclassified: "未分类",
  };
  const copy = (value) => JSON.parse(JSON.stringify(value));
  const keyAttr = (key) => `data-setting="${esc(key)}"`;
  function toggle(key, title, help) {
    return `<label class="hardware-switch"><input type="checkbox" ${keyAttr(key)} ${draft[key] ? "checked" : ""}><span class="switch-track" aria-hidden="true"></span><span><strong>${title}</strong><small>${help}</small></span></label>`;
  }
  function number(key, title, help, min, max, step) {
    return `<label class="setting-number"><span><strong>${title}</strong><small>${help}</small></span><input type="number" ${keyAttr(key)} value="${esc(draft[key])}" min="${min}" max="${max}" step="${step}" required></label>`;
  }
  function select(key, title, options) {
    return `<label class="setting-number"><strong>${title}</strong><select ${keyAttr(key)}>${options.map(([value, label]) => `<option value="${value}" ${String(draft[key]) === String(value) ? "selected" : ""}>${label}</option>`).join("")}</select></label>`;
  }
  function changes() {
    const changed = {};
    if (!draft || !loaded) return changed;
    for (const key of Object.keys(draft))
      if (JSON.stringify(draft[key]) !== JSON.stringify(loaded.values[key]))
        changed[key] = copy(draft[key]);
    // Send only editable material fields; untouched Blender-specific data stays server-side.
    if (changed.materialClasses) {
      const classes = {};
      for (const [name, fields] of Object.entries(draft.materialClasses)) {
        const delta = {};
        for (const key of [
          "albedoMultiplier",
          "metallic",
          "smoothness",
          "emissionIntensity",
        ])
          if (fields[key] !== loaded.values.materialClasses[name]?.[key])
            delta[key] = fields[key] ?? null;
        if (Object.keys(delta).length) classes[name] = delta;
      }
      changed.materialClasses = classes;
    }
    return changed;
  }
  function message(text, error = false) {
    $("#settingsStatus").textContent = text;
    $("#settingsStatus").classList.toggle("risk", error);
  }
  function updateLocks() {
    const active = running.has(state.current?.state);
    if ($("#autoEdgar")) $("#autoEdgar").disabled = busy || active;
    $("#settingsFields").disabled = busy || active || !loaded;
    $("#saveSettings").disabled = busy || active || !state.settingsDirty;
    $("#resetSettings").disabled =
      busy || active || (!state.settingsDirty && !failed);
    $("#discoverBlender").disabled ||= busy || !!state.settingsDirty;
    if (active) message("处理中，设置暂时锁定。完成或取消后可修改。");
  }
  function sync() {
    const selected = app.profiles.selectedProfile()?.id;
    if (selected !== profileId) {
      generation++;
      profileId = selected;
      loaded = draft = null;
      connectorSourceSha = null;
      failed = false;
      state.settingsDirty = false;
      $("#settingsBody").innerHTML = "";
      message("展开后读取当前文件的转换设置。");
    }
    updateLocks();
    if (app.drawer.isOpen() && profileId && !loaded && !busy && !failed)
      void load();
  }
  async function request(url, options = {}, timeoutMs = 20000) {
    const controller = new AbortController(),
      timer = setTimeout(() => controller.abort(), timeoutMs);
    try {
      return await json(url, { ...options, signal: controller.signal });
    } finally {
      clearTimeout(timer);
    }
  }
  async function load() {
    if (!profileId || busy) return;
    const id = profileId,
      version = ++generation;
    busy = true;
    failed = false;
    message("正在读取设置…");
    updateLocks();
    try {
      const data = await request(
        `/api/profiles/${encodeURIComponent(id)}/settings`,
      );
      if (version !== generation || id !== app.profiles.selectedProfile()?.id)
        return;
      loaded = data;
      connectorSourceSha = null;
      draft = copy(data.values);
      state.settingsDirty = false;
      render();
      message("仅影响当前文件。保存后重新检查，再确认转换。");
    } catch (error) {
      if (version !== generation) return;
      failed = true;
      message(`读取失败：${error.message}。点击“重新载入”重试。`, true);
    } finally {
      busy = false;
      app.dashboard.render();
      updateLocks();
    }
  }
  function changed() {
    state.settingsDirty = Object.keys(changes()).length > 0;
    message(
      state.settingsDirty
        ? "有未保存的调整 · 保存后需重新检查，不会立即转换。"
        : "设置与已保存版本一致。",
    );
    updateOutputs();
    app.dashboard.render();
    updateLocks();
  }
  function updateOutputs() {
    if (!draft) return;
    $("#settingsOutput").textContent = draft["edgar.enabled"]
      ? `关卡模板 → ${loaded.edgarPrefab || "尚未配置输出路径"}`
      : `美术 Prefab → ${loaded.artShellPrefab} · 不生成 Edgar 关卡模板`;
    $("#edgarContract").classList.toggle("hidden", !draft["edgar.enabled"]);
    $("#edgarContractSummary").textContent =
      `Edgar 连接 · ${draft["edgar.doors"].length} 个连接点`;
    if (
      draft["edgar.enabled"] &&
      (!draft["edgar.occupiedCells"].length || !draft["edgar.doors"].length)
    )
      $("#edgarContract").open = true;
  }
  function render() {
    $("#settingsFile").textContent = loaded.sourceBlend.split("/").pop();
    $("#settingsBody").innerHTML = `
    <div id="settingsPageOutput" class="settings-sheet" role="tabpanel" aria-labelledby="settingsTabOutput">
      <section class="settings-module"><div class="module-heading"><span>01</span><h3>输出选择</h3></div>
        ${toggle("edgar.enabled", "生成 Edgar 关卡模板", "可选。不使用 Edgar 时关闭，仍生成完整美术 Prefab。")}
        ${toggle("render.portableLighting.enabled", "房间私有烘焙光照", "默认开启。让房间 Prefab 携带光照，供运行时拼装；连接门另行选择。")}
        ${toggle("sourceWriteback.automatic", "自动写回并清理源文件", "确认转换后，派生整理完成即自动清理源 .blend；先备份并校验，不再逐次询问。")}
        <p id="settingsOutput" class="settings-readout"></p>
      </section>
    <details id="edgarContract" class="settings-module setting-details"><summary id="edgarContractSummary">Edgar 连接</summary>
      <div class="connector-auto"><p id="edgarAutoStatus" class="setting-help" role="status">${draft["edgar.doors"].length ? "已有连接点，保留当前配置；占格由系统维护。" : "启用后自动读取房间尺寸与外部门口标记，无需填写格子或坐标。"}</p><button id="autoEdgar" type="button">${draft["edgar.doors"].length ? "重新识别连接点" : "自动识别连接点"}</button><button id="edgarAi" type="button" class="ghost hidden">让 AI 帮我检查</button></div>
      ${toggle("edgar.allowRotation", "允许房间旋转", "仍受烘焙光照的旋转策略约束。")}
      ${toggle("render.portableLighting.bakeEdgarConnectors", "一起烘焙连接门", "需要同时启用 Edgar 和随 Prefab 携带光照。")}
      ${toggle("render.portableLighting.doubleSidedConnectorBake", "连接门双面参与烘焙", "需要先启用连接门烘焙。")}
      <details class="setting-details" id="edgarManual"><summary>连接点高级修正</summary><p class="setting-help">通常不需要修改。自动识别负责占格、方向与坐标；这里只用于保留特殊连接点的人工修正。</p><div id="edgarDoors"></div><button id="addEdgarDoor" type="button">添加连接点</button></details>
      <details class="setting-details"><summary>Edgar 资源路径</summary>${[
        ["edgar.generatorSettings", "生成器设置"],
        ["edgar.doorPrefab", "连接门 Prefab"],
      ]
        .map(
          ([key, title]) =>
            `<label class="path-setting">${title}<input type="text" ${keyAttr(key)} value="${esc(draft[key])}"></label>`,
        )
        .join(
          "",
        )}<p class="setting-help">修改生成器后请重新识别连接点，使占格与新网格匹配。</p></details>
    </details>
</div>
<div id="settingsPageLighting" class="settings-sheet" role="tabpanel" aria-labelledby="settingsTabLighting" hidden inert>      <section class="settings-module"><div class="module-heading"><span>02</span><h3>光照</h3></div>
        ${number("render.blenderLightIntensityMultiplier", "Blender 灯光强度", "导入灯光的倍率；0 关闭，1 保持原强度。", 0, 10, 0.01)}
        ${number("render.lightmapResolution", "烘焙精度", "每米像素；越高越细，耗时和内存越多。", 1, 100, 1)}
        ${select("render.lightmapMaxSize", "光照贴图上限", [
          [512, "512"],
          [1024, "1024"],
          [2048, "2048"],
          [4096, "4096"],
        ])}
        ${select("render.lightmapper", "烘焙设备", [
          ["GPU", "GPU · 显卡"],
          ["CPU", "CPU · 处理器"],
        ])}
        ${toggle("render.reflectionProbe.enabled", "环境反射", "帮助金属和光滑表面呈现周围环境。")}
      </section>
</div>
<div id="settingsPageMaterials" class="settings-sheet" role="tabpanel" aria-labelledby="settingsTabMaterials" hidden inert>    <section class="settings-module"><div class="module-heading"><span>03</span><h3>材质明暗</h3><span class="module-note">按类别调整 · 不改源材质</span></div>
      <p class="setting-help">1× 保持原色，低于 1 变暗，高于 1 变亮（亮色会封顶）。这不是增加灯光。玻璃、金属单独控制；按源标签或明确着色参数区分，纹理透明贴花不会仅因透明就归为玻璃。</p>
      <div class="material-controls">${
        Object.entries(draft.materialClasses)
          .map(
            ([name, fields], i) =>
              `<article class="material-control"><div class="material-heading"><strong>${esc(names[name] || name)}</strong><code>${esc(name)}</code></div><div class="brightness-control"><input type="range" min="0" max="4" step="0.01" value="${fields.albedoMultiplier ?? 1}" data-material="${esc(name)}" data-field="albedoMultiplier" aria-label="${esc(names[name] || name)}明暗滑杆"><label><input type="number" min="0" max="4" step="0.01" value="${fields.albedoMultiplier ?? 1}" data-material="${esc(name)}" data-field="albedoMultiplier" aria-label="${esc(names[name] || name)}明暗倍率">×</label></div><details class="setting-details"><summary>表面细调 <span class="material-mode-badge">转换覆盖值</span></summary><p class="setting-help">填写后只替换导入结果的这个属性，不修改 Blender 源材质；留空则沿用源材质。</p>${[
                ["metallic", "金属感", 1],
                ["smoothness", "光滑度", 1],
                ["emissionIntensity", "自发光强度", 10000],
              ]
                .map(
                  ([key, title, max]) =>
                    `<label class="setting-number"><span>${title}</span><input type="number" min="0" max="${max}" step="0.01" placeholder="留空：沿用源材质" value="${fields[key] ?? ""}" data-material="${esc(name)}" data-field="${key}" aria-label="${esc(names[name] || name)}${title}"></label>`,
                )
                .join("")}</details></article>`,
          )
          .join("") ||
        '<p class="setting-help">没有已定义的材质类别，沿用 Blender 材质。</p>'
      }</div>
    </section>
</div>
<div id="settingsPageOptimize" class="settings-sheet" role="tabpanel" aria-labelledby="settingsTabOptimize" hidden inert>    <details class="settings-module setting-details" open><summary>处理优化与自动校准</summary><div class="settings-grid">
      <div>${toggle("render.sceneMeshBatching.enabled", "合并静态模型", "仅合并安全候选；门、抽屉、动画件保持独立。")}${toggle("render.decalBatching.enabled", "合并可安全处理的贴花", "保留现有透明排序与材质类别保护规则。")}</div>
      <div>${select("lookdev.calibrationMaxIterations", "自动视觉校准", [
        [0, "关闭 · 保留手动调整"],
        [1, "最多 1 轮"],
        [2, "最多 2 轮"],
        [3, "最多 3 轮"],
        [4, "最多 4 轮"],
        [5, "最多 5 轮"],
        [6, "最多 6 轮"],
      ])}<p class="setting-help">与 Blender 参考图比较并调整 Unity 参数。会增加耗时，可能改变你手调的视觉效果；需要生成参考图。</p></div>
    </div></details></div>`;
    if (!document.createElement) { renderDoors(); updateOutputs(); return; }
    const aiPage = document.createElement("div");
    aiPage.id = "settingsPageAI";
    aiPage.className = "settings-sheet";
    aiPage.hidden = true;
    aiPage.inert = true;
    aiPage.setAttribute("role", "tabpanel");
    aiPage.setAttribute("aria-labelledby", "settingsTabAI");
    aiPage.innerHTML = `<section class="settings-module ai-config-module"><div class="module-heading"><span>06</span><h3>AI 连接</h3><span class="module-note">仅保存在本机</span></div><p class="setting-help">标准模式使用已登录的 Codex。分享给其他人时，可切换为兼容 OpenAI API 的服务；密钥只保存在当前浏览器，不写入 Profile 或项目文件。</p><label class="setting-number"><span><strong>AI 服务</strong><small>选择本机 Codex 或自定义 API</small></span><select id="aiProvider"><option value="codex">Codex · 本机登录</option><option value="openai">自定义 OpenAI 兼容 API</option></select></label><div id="aiApiFields" class="ai-api-fields" hidden><label class="setting-number"><span><strong>API 地址</strong><small>例如 https://api.openai.com/v1</small></span><input id="aiApiBase" type="url" placeholder="https://api.openai.com/v1"></label><label class="setting-number"><span><strong>模型</strong><small>服务商提供的模型 ID</small></span><input id="aiModel" type="text" placeholder="gpt-4o-mini"></label><label class="setting-number"><span><strong>API Key</strong><small>仅保存在当前浏览器</small></span><input id="aiApiKey" type="password" autocomplete="off" placeholder="sk-…"></label></div><button id="saveAiConfig" type="button" class="primary">保存 AI 连接</button><p id="aiConfigStatus" class="setting-help" role="status"></p></section>`;
    $("#settingsBody").appendChild(aiPage);
    const storage = globalThis.localStorage;
    const aiConfig = JSON.parse(storage?.getItem("simdm.aiConfig") || "null") || { provider: "codex", base: "", model: "", key: "" };
    $("#aiProvider").value = aiConfig.provider; $("#aiApiBase").value = aiConfig.base; $("#aiModel").value = aiConfig.model; $("#aiApiKey").value = aiConfig.key;
    const syncAi = () => { $("#aiApiFields").hidden = $("#aiProvider").value !== "openai"; }; $("#aiProvider").onchange = syncAi; syncAi();
    $("#saveAiConfig").onclick = () => { storage?.setItem("simdm.aiConfig", JSON.stringify({ provider: $("#aiProvider").value, base: $("#aiApiBase").value.trim(), model: $("#aiModel").value.trim(), key: $("#aiApiKey").value })); $("#aiConfigStatus").textContent = "已保存到本机浏览器；不会写入项目文件。"; };
    app.drawer.refreshPages();
    renderDoors();
    updateOutputs();
    app.drawer.refreshPages();
    $("#autoEdgar").onclick = () => void generateEdgar(true);
    $("#edgarAi").onclick = () => {
      if (
        state.current?.profileId === profileId &&
        state.current?.state === "AwaitingApproval"
      )
        $("#aiReview").onclick();
      else
        message("请先完成只读检查，再使用主面板的 AI 处理分析连接标记。", true);
    };
    $("#addEdgarDoor").onclick = () => {
      draft["edgar.doors"].push({
        name: `Door_${Date.now()}`,
        position: { x: 0, y: 0, z: 0 },
        direction: { x: 1, y: 0, z: 0 },
        width: 1,
        height: 1,
        repeat: 0,
      });
      renderDoors();
      changed();
    };
  }
  function renderDoors() {
    $("#edgarDoors").innerHTML =
      draft["edgar.doors"]
        .map(
          (door, i) =>
            `<div class="door-control"><label>名称<input data-door="${i}" data-door-field="name" value="${esc(door.name)}" required></label><div class="door-coordinates">${["x", "y", "z"].map((axis) => `<label>${axis.toUpperCase()}（米）<input type="number" step="any" data-door="${i}" data-door-field="position.${axis}" value="${door.position[axis]}" required></label>`).join("")}</div><label>方向<select data-door="${i}" data-door-field="direction">${[
              ["1,0,0", "+X"],
              ["-1,0,0", "−X"],
              ["0,0,1", "+Z"],
              ["0,0,-1", "−Z"],
            ]
              .map(
                ([v, t]) =>
                  `<option value="${v}" ${v === `${door.direction.x},${door.direction.y},${door.direction.z}` ? "selected" : ""}>${t}</option>`,
              )
              .join("")}</select></label><div class="door-coordinates">${[
              ["width", "宽（格）"],
              ["height", "高（格）"],
              ["repeat", "重复数"],
            ]
              .map(
                ([key, title]) =>
                  `<label>${title}<input type="number" min="${key === "repeat" ? 0 : 1}" max="64" step="1" data-door="${i}" data-door-field="${key}" value="${door[key] ?? 0}" required></label>`,
              )
              .join(
                "",
              )}</div><button type="button" data-remove-door="${i}">移除连接点</button></div>`,
        )
        .join("") || '<p class="setting-help">尚无连接点；请使用自动识别。</p>';
    $("#edgarDoors")
      .querySelectorAll("[data-remove-door]")
      .forEach(
        (button) =>
          (button.onclick = () => {
            draft["edgar.doors"].splice(Number(button.dataset.removeDoor), 1);
            renderDoors();
            changed();
          }),
      );
  }
  function onInput(event) {
    const input = event.target;
    if (!draft || busy) return;
    if (input.dataset.setting) {
      const key = input.dataset.setting;
      draft[key] =
        input.type === "checkbox"
          ? input.checked
          : typeof loaded.values[key] === "number"
            ? Number(input.value)
            : input.value;
      if (
        (key === "edgar.enabled" ||
          key === "render.portableLighting.enabled") &&
        !draft[key]
      ) {
        draft["render.portableLighting.bakeEdgarConnectors"] = false;
        draft["render.portableLighting.doubleSidedConnectorBake"] = false;
        $("#settingsBody")
          .querySelectorAll(
            '[data-setting="render.portableLighting.bakeEdgarConnectors"], [data-setting="render.portableLighting.doubleSidedConnectorBake"]',
          )
          .forEach((el) => (el.checked = false));
      }
      if (
        key === "render.portableLighting.bakeEdgarConnectors" &&
        !draft[key]
      ) {
        draft["render.portableLighting.doubleSidedConnectorBake"] = false;
        $("#settingsBody")
          .querySelectorAll(
            '[data-setting="render.portableLighting.doubleSidedConnectorBake"]',
          )
          .forEach((el) => (el.checked = false));
      }
    } else if (input.dataset.material) {
      const { material, field } = input.dataset;
      draft.materialClasses[material][field] =
        input.value === "" ? null : Number(input.value);
      $("#settingsBody")
        .querySelectorAll("[data-material]")
        .forEach((other) => {
          if (
            other !== input &&
            other.dataset.material === material &&
            other.dataset.field === field
          )
            other.value = input.value;
        });
    } else if (input.dataset.door !== undefined) {
      const door = draft["edgar.doors"][Number(input.dataset.door)],
        key = input.dataset.doorField;
      if (key === "direction") {
        const [x, y, z] = input.value.split(",").map(Number);
        door.direction = { x, y, z };
      } else if (key.startsWith("position."))
        door.position[key.split(".")[1]] = Number(input.value);
      else door[key] = key === "name" ? input.value : Number(input.value);
    } else return;
    changed();
    if (
      input.dataset.setting === "edgar.enabled" &&
      input.checked &&
      (!draft["edgar.occupiedCells"].length || !draft["edgar.doors"].length)
    )
      void generateEdgar(false);
  }
  async function generateEdgar(replaceExisting = false) {
    if (!loaded || busy || running.has(state.current?.state)) return false;
    if (
      replaceExisting &&
      draft["edgar.doors"].length &&
      !confirm(
        "重新识别会替换草稿中的连接点，尚未保存的连接点修正会被覆盖。继续吗？",
      )
    )
      return false;
    const id = profileId,
      version = generation;
    busy = true;
    updateLocks();
    app.dashboard.render();
    $("#edgarAutoStatus").textContent =
      "正在读取已保存的 Blender：自动计算占格与连接点…";
    $("#edgarAi").classList.add("hidden");
    try {
      const result = await request(
        `/api/profiles/${encodeURIComponent(id)}/edgar-plan`,
        {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            profileSha256: loaded.profileSha256,
            generatorSettings: draft["edgar.generatorSettings"],
          }),
        },
        65000,
      );
      if (version !== generation || id !== app.profiles.selectedProfile()?.id)
        return false;
      if (result.status !== "Ready") {
        $("#edgarAutoStatus").textContent = (
          result.issues || ["标记不完整，请检查"]
        ).join("；");
        $("#edgarAi").classList.remove("hidden");
        message("自动识别需要确认，未替换现有配置。可让 AI 帮你检查。", true);
        return false;
      }
      // Do not apply a partial plan: cells and sockets are one checked contract.
      draft["edgar.occupiedCells"] = copy(result.occupiedCells);
      draft["edgar.doors"] = copy(result.doors);
      connectorSourceSha = result.sourceSha256;
      loaded.cellSize = result.cellSize;
      renderDoors();
      changed();
      $("#edgarAutoStatus").textContent =
        `已自动识别 ${result.doors.length} 个连接点；房间占格已生成。保存设置即可。`;
      $("#autoEdgar").textContent = "重新识别连接点";
      return true;
    } catch (error) {
      if (version === generation) {
        $("#edgarAutoStatus").textContent = error.message;
        message("自动识别未完成，可以重试；未修改源文件。", true);
      }
      return false;
    } finally {
      busy = false;
      updateLocks();
      app.dashboard.render();
    }
  }
  async function save() {
    if (
      busy ||
      !loaded ||
      !state.settingsDirty ||
      running.has(state.current?.state)
    )
      return;
    if (
      draft["edgar.enabled"] &&
      (!draft["edgar.occupiedCells"].length || !draft["edgar.doors"].length)
    )
      if (!(await generateEdgar(false))) return;
    if (!$("#settingsForm").reportValidity()) return;
    const id = profileId,
      version = generation,
      payload = {
        profileSha256: loaded.profileSha256,
        changes: changes(),
        ...(connectorSourceSha
          ? { edgarSourceSha256: connectorSourceSha }
          : {}),
      };
    busy = true;
    updateLocks();
    message("正在保存…");
    app.dashboard.render();
    try {
      const data = await request(
        `/api/profiles/${encodeURIComponent(id)}/settings`,
        {
          method: "PUT",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify(payload),
        },
      );
      if (version !== generation) return;
      loaded = data;
      connectorSourceSha = null;
      draft = copy(data.values);
      state.settingsDirty = false;
      app.jobs.clearForSettings();
      await app.profiles.refreshProfiles(id);
      render();
      message("设置已保存 · 点击“开始处理”重新检查，然后确认转换。");
    } catch (error) {
      message(
        `保存或刷新未完成：${error.message}。服务器可能已经保存；请重新载入核对。`,
        true,
      );
      failed = true;
    } finally {
      busy = false;
      app.dashboard.render();
      updateLocks();
    }
  }
  function mount() {
    $("#settingsBody").oninput = onInput;
    $("#settingsForm").addEventListener?.(
      "invalid",
      (event) => {
        const first = $("#settingsForm").querySelector(
          "input:invalid, select:invalid, textarea:invalid",
        );
        if (event.target === first) app.drawer.revealField(event.target);
      },
      true,
    );
    $("#settingsForm").onsubmit = (event) => {
      event.preventDefault();
      void save();
    };
    $("#resetSettings").onclick = () => {
      if (state.settingsDirty && !confirm("放弃未保存的调整并重新读取？"))
        return;
      void load();
    };
  }
  return {
    mount,
    sync,
    save,
    load,
    changes,
    generateEdgar,
    isBusy: () => busy,
  };
};
