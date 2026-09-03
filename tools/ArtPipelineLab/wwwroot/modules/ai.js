// AI preview, consent, polling and apply are owned here, never by the job log renderer.
window.ArtPipelineModules.ai = function (app) {
  "use strict";
  const { $, json, state, escapeHtml } = app;
  let jobId = null,
    context = null,
    review = null,
    phase = "idle";
  let timer = null,
    retry = null,
    generation = 0;
  const busy = () =>
    [
      "restoring",
      "previewLoading",
      "submitting",
      "analyzing",
      "applying",
    ].includes(phase);
  const eligible = () =>
    state.current?.state === "AwaitingApproval" &&
    state.current.profileId === app.profiles.selectedProfile()?.id &&
    state.audit &&
    !state.auditLoadError;
  const currentRequest = (id, version) =>
    state.current?.id === id && generation === version;
  const canContinue = () => !!review && review.jobId === state.current?.id &&
    !(review.manualSteps || []).length &&
    (phase === "applied" || (phase === "ready" &&
      !(review.fixes || []).length && !(review.profileFixes || []).length));

  function closePanel() {
    const panel = $("#aiPanel");
    panel.classList.add("ai-screen-retracting");
    const nativeDialog = typeof HTMLDialogElement !== "undefined" && panel instanceof HTMLDialogElement;
    if (nativeDialog) setTimeout(() => { panel.close(); panel.classList.remove("ai-screen-retracting"); }, 220);
    else { panel.close(); panel.classList.remove("ai-screen-retracting"); }
  }
  function syncPanelGeometry() {
    const panel = $("#aiPanel");
    const target = document.querySelector(".panel-bay");
    if (!panel || !target) return;
    const rect = target.getBoundingClientRect();
    if (!rect.width || !rect.height) return;
    panel.style.left = `${Math.round(rect.left)}px`;
    panel.style.top = `${Math.round(rect.top)}px`;
    panel.style.width = `${Math.round(rect.width)}px`;
    panel.style.height = `${Math.round(rect.height)}px`;
    panel.style.right = "auto";
  }
  function openPanel() {
    const panel = $("#aiPanel");
    syncPanelGeometry();
    panel.classList.remove("hidden", "ai-screen-retracting");
    if (!panel.open) panel.showModal();
    syncPanelGeometry();
  }
  function resetAiForJob() {
    if (jobId === state.current?.id) return;
    generation++;
    clearTimeout(timer);
    jobId = state.current?.id;
    context = review = retry = null;
    phase = "idle";
    closePanel();
    $("#aiPanel").classList.add("hidden");
    $("#aiActivity").classList.add("hidden");
    for (const id of ["aiSend", "aiApply", "aiRetry"])
      $("#" + id).classList.add("hidden");
    const url = new URL(location.href),
      saved = url.searchParams.get("aiReview");
    if (url.searchParams.get("job") === jobId && saved) {
      review = { id: saved, jobId };
      phase = "restoring";
      const id = jobId,
        version = generation;
      timer = setTimeout(() => {
        if (currentRequest(id, version)) return poll(true);
      }, 0);
    }
  }
  window.addEventListener("resize", () => {
    const panel = $("#aiPanel");
    if (panel?.open) syncPanelGeometry();
  });
  function renderAiButton() {
    resetAiForJob();
    // Reading the current AI state stays possible while analysis is running.
    $("#aiReview").disabled = !eligible() && phase === "idle";
    $("#aiReview").textContent =
      phase === "idle"
        ? "AI 处理"
        : busy()
          ? "查看 AI 进度"
          : phase === "ready"
            ? "查看分析结果"
            : "查看 AI 处理";
    $("#aiSend").disabled = phase !== "awaitingConsent" || !eligible();
    $("#aiApply").disabled = phase !== "ready" || !eligible();
    renderIndicator();
  }
  function renderIndicator() {
    const states = {
      idle: ["AI 待机", "可选，不影响正常转换"],
      restoring: ["正在读取 AI 结果", "接回上次分析，不会重新调用模型"],
      previewLoading: ["准备分析", "正在读取摘要，尚未发送"],
      awaitingConsent: ["等待发送确认", "AI 尚未开始，点击右侧按钮确认"],
      submitting: ["提交分析请求", "正在连接 ChatGPT / Codex"],
      analyzing: ["AI 分析中", "结果会自动更新，无需保持弹窗打开"],
      ready: [
        "✓ AI 分析完成",
        review?.fixes?.length
          ? `${review.fixes.length} 项修复待确认 · 尚未修改文件`
          : review?.manualSteps?.length
            ? "有处理建议 · 没有直接修改文件"
          : state.audit?.reusableMetadataCleanupCandidates?.length
            ? `没有需要 AI 决策的修复 · ${state.audit.reusableMetadataCleanupCandidates.length} 项结构清理将在确认转换时自动完成`
            : "没有可直接应用的修复 · 未修改文件",
      ],
      failed: ["AI 处理失败", "未完成处理，点击右侧查看原因"],
      unavailable: ["AI 进度暂不可用", "后台可能仍在分析，点击右侧重试查询"],
      applying: ["正在应用修复", "只应用你已确认的修改"],
      applied: ["✓ AI 修复已应用", "已创建新的检查任务 · 源文件未修改"],
    };
    let [label, detail] = states[phase] || states.idle;
    if (phase === "idle" && app.dashboard?.reviewGate().required) {
      label = "等待 AI 处理";
      detail = "发现待处理项，请点击右侧按钮；主按钮暂不可用";
    }
    const indicator = $("#aiIndicator");
    indicator.setAttribute("data-state", phase);
    indicator.setAttribute("aria-busy", String(busy()));
    $("#aiIndicatorLabel").textContent = label;
    $("#aiIndicatorDetail").textContent = detail;
  }
  function status(next, message) {
    phase = next;
    $("#aiStatus").textContent = message;
    $("#aiActivity").textContent = "AI · " + message;
    $("#aiActivity").classList.remove("hidden");
    renderAiButton();
    app.dashboard?.syncAiBusy?.();
  }
  function showAiError(error, retryAction, unavailable = false) {
    clearTimeout(timer);
    const staleContext = /源文件或 Profile 已改变|源资产、Profile 或参考规则已变化/.test(error.message);
    retry = staleContext
      ? async () => {
          // The old review is permanently tied to its audit fingerprints.
          // Re-querying it can never succeed after an artist edit; start a
          // fresh audit so the next AI request receives a new context hash.
          closePanel();
          if (typeof $("#audit").onclick === "function") await $("#audit").onclick();
        }
      : retryAction;
    $("#aiBody").textContent = error.message;
    $("#aiSend").classList.add("hidden");
    $("#aiApply").classList.add("hidden");
    $("#aiRetry").classList.toggle("hidden", !retry);
    status(
      unavailable ? "unavailable" : "failed",
      unavailable
        ? "暂时无法查询 AI 进度，后台可能仍在分析；请重试查询。"
        : "AI 处理未完成，请查看错误后重试。",
    );
  }
  // Bound every local HTTP wait, including response-body reads. The server's model
  // process has a separate five-minute timeout. Never automatically repeat a POST.
  async function request(url, options) {
    const controller = new AbortController();
    let timeout;
    try {
      return await Promise.race([
        json(url, { ...options, signal: controller.signal }),
        new Promise((_, reject) => {
          timeout = setTimeout(() => {
            reject(
              new Error(
                "本地服务请求超时。若已确认发送，分析可能仍在后台执行；重试会接回同一未结束分析，不会自动应用修改。",
              ),
            );
            controller.abort();
          }, 20000);
        }),
      ]);
    } finally {
      clearTimeout(timeout);
    }
  }
  async function preview() {
    resetAiForJob();
    if (!eligible()) return;
    const id = jobId,
      version = ++generation;
    clearTimeout(timer);
    context = review = retry = null;
    openPanel();
    for (const button of ["aiSend", "aiApply", "aiRetry"])
      $("#" + button).classList.add("hidden");
    $("#aiBody").textContent = "正在读取本次审计摘要，尚未发送到 AI…";
    status("previewLoading", "正在准备发送预览…");
    try {
      const value = await request(`/api/jobs/${id}/ai-context`);
      if (!currentRequest(id, version)) return;
      if (!value.available)
        throw new Error(
          "未找到 Codex CLI。请安装 Codex CLI 并使用 ChatGPT 登录。",
        );
      context = value;
      $("#aiBody").innerHTML =
        "<p>确认后只发送审计摘要，不发送 .blend、贴图、完整日志或凭据。</p><details class=\"ai-payload\"><summary>查看将发送的摘要</summary><pre></pre></details>";
      $("#aiBody").querySelector("pre").textContent = JSON.stringify(
        value.payload,
        null,
        2,
      );
      $("#aiSend").classList.remove("hidden");
      status(
        "awaitingConsent",
        "等待你确认发送：AI 尚未开始分析。请点击“确认发送到 ChatGPT / Codex”。",
      );
    } catch (error) {
      if (currentRequest(id, version)) showAiError(error, preview);
    }
  }
  async function poll(restoring = false) {
    const id = jobId,
      version = generation,
      reviewId = review.id;
    status(
      restoring ? "restoring" : "analyzing",
      restoring
        ? "正在读取上次 AI 分析状态，不会重新调用模型…"
        : `ChatGPT/Codex 正在分析，最长约 5 分钟。请求 ${reviewId}；关闭面板后仍可查看进度。`,
    );
    try {
      const value = await request(
        `/api/ai-reviews/${encodeURIComponent(reviewId)}`,
      );
      if (!currentRequest(id, version)) return;
      if (
        value.jobId !== id &&
        !(value.state === "Applied" && value.replacementJobId === id)
      ) {
        throw new Error("该 AI 结果不属于当前任务，未应用任何修改。");
      }
      if (value.state === "Applied" && value.replacementJobId === id)
        value.jobId = id;
      review = value;
      renderAiReview();
    } catch (error) {
      // AI reviews live only for the lifetime of the workbench process.  If
      // the power button reset that process, discard just the stale review id
      // and leave the user at a clean, re-runnable AI state.
      if (
        currentRequest(id, version) &&
        /AI 请求不存在|not found|404/i.test(error.message || "")
      ) {
        generation++;
        clearTimeout(timer);
        review = context = retry = null;
        phase = "idle";
        const url = new URL(location.href);
        url.searchParams.delete("aiReview");
        history.replaceState(null, "", url);
        closePanel();
        $("#aiPanel").classList.add("hidden");
        $("#aiActivity").classList.add("hidden");
        renderAiButton();
        return;
      }
      if (currentRequest(id, version)) showAiError(error, poll, true);
    }
  }
  function renderAiReview() {
    if (!review || review.jobId !== state.current?.id) return;
    // Preserve only the opaque review ID in the URL; reloads perform GET, never POST.
    const url = new URL(location.href);
    url.searchParams.set("job", state.current.id);
    if (url.searchParams.get("aiReview") !== review.id) {
      url.searchParams.set("aiReview", review.id);
      history.replaceState(null, "", url);
    }
    clearTimeout(timer);
    $("#aiRetry").classList.add("hidden");
    if (review.state === "Analyzing") {
      status(
        "analyzing",
        `ChatGPT/Codex 正在分析，最长约 5 分钟。请求 ${review.id}；关闭面板后仍可查看进度。`,
      );
      timer = setTimeout(poll, 1500);
      return;
    }
    if (review.state === "Failed") {
      showAiError(
        new Error(review.error || "AI 分析失败，未修改文件。"),
        preview,
      );
      return;
    }
    if (review.state !== "Ready" && review.state !== "Applied") {
      showAiError(new Error("无法识别 AI 返回状态，未应用任何修改。"), poll);
      return;
    }
    const fixes = review.fixes || [],
      profileFixes = review.profileFixes || [],
     steps = review.manualSteps || [];
    status(
      review.state === "Applied" ? "applied" : "ready",
      review.state === "Applied"
        ? "修复已应用，已创建新的检查任务；源文件未修改。"
        : fixes.length + profileFixes.length
          ? `分析完成：${fixes.length + profileFixes.length} 项修复等待你确认，尚未修改文件。`
          : state.audit?.reusableMetadataCleanupCandidates?.length
            ? `分析完成：没有需要 AI 决策的修复；${state.audit.reusableMetadataCleanupCandidates.length} 项结构清理将在确认转换时自动完成。`
            : "分析完成：没有可直接应用的修复，未修改任何文件。",
    );
    $("#aiBody").innerHTML =
      `<div class="ai-decision"><span class="ai-decision-lamp" aria-hidden="true"></span><div><strong>${review.state === "Applied" ? "已确认并应用" : fixes.length + profileFixes.length ? "等待你的确认" : "本次无需应用 AI 修改"}</strong><small>${review.state === "Applied" ? "已创建新的检查任务，源文件未修改。" : fixes.length + profileFixes.length ? "请检查下面的建议，再选择确认应用或保持不变。" : "确定性结构清理仍会在确认转换时自动执行。"}</small></div></div><p>${escapeHtml(review.summary)}</p>${profileFixes.map((f) => `<div class="notice"><strong>补入 Profile：${escapeHtml(f.asset.displayName || f.asset.assetId)}</strong><pre>${escapeHtml(JSON.stringify(f.asset, null, 2))}</pre></div>`).join("")}${fixes.map((f) => `<div class="notice"><strong>${escapeHtml(f.className)}</strong> ← ${escapeHtml(f.sourceProfileId)}<pre>${escapeHtml(JSON.stringify(f.settings, null, 2))}</pre></div>`).join("")}${steps.length ? `<strong>仍需处理：</strong><ul>${steps.map((s) => `<li>${escapeHtml(s)}</li>`).join("")}</ul>` : ""}`;
    $("#aiApply").textContent = fixes.length + profileFixes.length ? "确认应用建议并重新审计" : "保持不变，返回转换";
    $("#aiApply").classList.toggle(
      "hidden",
      !(fixes.length + profileFixes.length) || review.state !== "Ready",
    );
  }
  async function send() {
    if (!context || phase !== "awaitingConsent" || !eligible()) return;
    const id = jobId,
      version = generation;
    $("#aiSend").classList.add("hidden");
    status("submitting", "已确认发送，正在提交 AI 分析请求…");
    try {
      const value = await request(`/api/jobs/${id}/ai-review`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          contextHash: context.contextHash,
          consentToSend: true,
        }),
      });
      if (!currentRequest(id, version)) return;
      review = value;
      renderAiReview();
    } catch (error) {
      if (currentRequest(id, version)) showAiError(error, preview);
    }
  }
  async function apply() {
    if (!review || phase !== "ready" || !eligible()) return;
    if (
      !confirm(
        "确认将预览中的缺失材质分类写入当前 Profile？系统会先备份 Profile，再重新审计；不会写回源 Blender，也不会自动执行完整流水线。",
      )
    )
      return;
    const id = jobId,
      version = generation;
    const appliedReview = review;
    status("applying", "正在应用已确认的 Profile 修复并重新审计…");
    try {
      const job = await request(`/api/ai-reviews/${review.id}/apply`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ confirmed: true }),
      });
      if (!currentRequest(id, version)) return;
      state.current = job;
      state.audit = null;
      app.jobs.bindEvents();
      app.jobs.renderJob();
      // Keep the confirmed outcome visible while the replacement audit runs.
      review = {
        ...appliedReview,
        state: "Applied",
        jobId: job.id,
        replacementJobId: job.id,
      };
      renderAiReview();
    } catch (error) {
      if (currentRequest(id, version)) showAiError(error, poll);
    }
  }
  function mount() {
    $("#aiReview").onclick = () => {
      resetAiForJob();
      return phase === "idle" ? preview() : openPanel();
    };
    $("#aiClose").onclick = closePanel;
    $("#aiSend").onclick = send;
    $("#aiApply").onclick = apply;
    $("#aiRetry").onclick = () => retry?.();
  }
  return { mount, resetAiForJob, renderAiButton, isBusy: busy,
    phase: () => jobId === state.current?.id ? phase : "idle", canContinue };
};
