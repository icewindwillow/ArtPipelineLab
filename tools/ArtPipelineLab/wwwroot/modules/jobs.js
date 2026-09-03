window.ArtPipelineModules.jobs = function (app) {
  "use strict";
  const { $, json, state, escapeHtml, terminal } = app;
  let events = null,
    lastNotifiedJob = null;
  async function restoreJob() {
    const url = new URL(location.href);
    const restarted = url.searchParams.get("restarted") === "1";
    const restartPending = sessionStorage.getItem("artpipeline.restart.pending") === "1";
    if (restartPending) sessionStorage.removeItem("artpipeline.restart.pending");
    if (restarted || restartPending) {
      url.searchParams.delete("restarted");
      history.replaceState(null, "", url);
      $("#reviewStatus").className = "notice";
      $("#reviewStatus").textContent =
        "工作台已重启：任务进度和 AI 请求均已清空。请选择文件后重新检查。";
      $("#reviewStatus").classList.remove("hidden");
      $("#logs").textContent = [
        "工作台重启完成",
        "任务进度已清空",
        "AI 请求已清空",
        "El Psy Kongroo",
      ].join("\n");
    }
    const requested = (restartPending || restarted)
      ? null
      : new URLSearchParams(location.search).get("job");
    try {
      // A plain page refresh starts from a clean dashboard. Resume is explicit
      // only when the URL carries a job id, so stale approval/AI states cannot
      // unexpectedly reappear after reopening the workbench.
      const job = requested
        ? await json(`/api/jobs/${encodeURIComponent(requested)}`)
        : null;
      if (!job) return;
      state.current = job;
      state.audit = null;
      $("#profile").value = job.profileId;
      $("#captureReference").checked = !!job.captureReferenceRender;
      bindEvents();
      renderJob();
      if (job.auditPath) await app.review.loadAudit(job.id);
      if (job.state === "Completed") await app.results.renderResults();
    } catch (e) {
      // A workbench restart intentionally drops in-memory jobs.  A browser
      // tab may still carry its old opaque job id, which must not turn the
      // clean restart into a persistent error screen.
      if (/任务不存在|not found|404/i.test(e.message || "")) {
        clearForSettings();
        $("#logs").textContent =
          "工作台已重启，之前的处理进度已清空。请选择文件后重新检查。";
        return;
      }
      $("#reviewStatus").className = "notice blocked";
      $("#reviewStatus").textContent =
        `无法恢复任务：${e.message}。请刷新重试；不会自动创建或批准任务。`;
    }
  }
  function bindEvents() {
    events?.close();
    state.auditLoadError = "";
    const id = state.current.id,
      url = new URL(location.href);
      // Keep the opaque AI review id while moving to the replacement audit
      // created by Apply. resetAiForJob only restores it when the review API
      // confirms that it belongs to this job, so stale ids remain harmless.
    url.searchParams.set("job", id);
    history.replaceState(null, "", url);
    const stream = new EventSource(`/api/jobs/${id}/events`);
    events = stream;
    stream.addEventListener("job", async (e) => {
      if (events !== stream) return;
      await app.dashboard.maybeAutoContinue();
      if (events !== stream) return;
      const next = JSON.parse(e.data);
      if (next.auditPath !== state.current?.auditPath) state.audit = null;
      state.current = next;
      renderJob();
      if (state.current.auditPath && !state.audit)
        await app.review.loadAudit(id);
      if (events !== stream) return;
      if (state.current.state === "Completed")
        await app.results.renderResults();
      if (terminal.has(state.current.state)) {
        notifyTerminal();
        stream.close();
      }
    });
  }
  function notifyTerminal() {
    if (!state.current || lastNotifiedJob === state.current.id) return;
    lastNotifiedJob = state.current.id;
    const ok = state.current.state === "Completed",
      message = ok
        ? "本次配置的转换已完成，输出清单见检查详情。"
        : `流水线${state.current.state === "Cancelled" ? "已取消" : "失败"}：${state.current.error || state.current.stage}`;
    document.title = `${ok ? "✓" : "!"} ${message} · ArtPipelineLab`;
  }
  function renderJob() {
    if (!state.current) return;
    $("#state").textContent = state.current.state;
    $("#stage").textContent = state.current.stage;
    $("#logs").textContent =
      (state.current.logs || []).join("\n") || "等待日志…";
    $("#logs").scrollTop = $("#logs").scrollHeight;
    $("#cancel").disabled = terminal.has(state.current.state);
    $("#approve").disabled =
      state.current.state !== "AwaitingApproval" ||
      !state.audit ||
      state.auditLoadingJob === state.current.id ||
      !!state.auditLoadError ||
      (state.audit?.fatalIssues?.length || 0) > 0 ||
      app.ownership?.pending() ||
      !app.dashboard.reviewGate().canProceed;
    $("#run").disabled = state.current.state !== "Approved";
    if (state.current.state !== "AwaitingApproval")
      $("#writeSource").checked = !!state.current.writeBackSource;
    app.profiles.renderWritebackOption();
    app.auditDetails.renderObjectDetails();
    app.profiles.renderProfilePlan();
    app.lighting.renderPortableProgress();
    const map = {
      Auditing: "audit",
      AwaitingApproval: "review",
      Approved: "review",
      ProcessingBlender: "blender",
      WaitingForUnity: "unity",
      ProcessingUnity: "unity",
      Completed: "done",
    };
    let visualStage = map[state.current.state];
    if (
      state.current.state === "ProcessingUnity" &&
      /光照烘焙|Reflection Probe|私有光照/.test(state.current.stage || "")
    )
      visualStage = "lighting";
    if (
      state.current.state === "ProcessingUnity" &&
      /Edgar Room Template/.test(state.current.stage || "")
    )
      visualStage = "edgar";
    const order = [
      "audit",
      "review",
      "blender",
      "unity",
      "lighting",
      "edgar",
      "done",
    ];
    const now = order.indexOf(visualStage);
    document.querySelectorAll(".stage-strip div").forEach((el, i) => {
      el.classList.toggle("active", i === now);
      el.classList.toggle(
        "complete",
        now > i || state.current.state === "Completed",
      );
    });
    if (state.current.error)
      ($("#blocking").classList.remove("hidden"),
        ($("#blocking").textContent = state.current.error));
    app.review.renderReviewStatus();
    app.ai.renderAiButton();
    app.dashboard.render();
  }
  function clearForSettings() {
    events?.close();
    events = null;
    state.current = null;
    state.audit = null;
    state.result = null;
    state.resultJobId = null;
    state.auditLoadError = "";
    state.auditLoadingJob = null;
    for (const id of ["results", "blocking", "reviewStatus", "actionError"])
      $("#" + id).classList.add("hidden");
    $("#groups").innerHTML = "设置已更新，重新检查后显示处理清单。";
    for (const id of [
      "assetRows",
      "objectRows",
      "materialRows",
      "lookdevDetails",
      "sceneBatchingAudit",
    ])
      $("#" + id).innerHTML = "";
    for (const id of [
      "meshCount",
      "duplicateCount",
      "assetCount",
      "modifierCount",
    ])
      $("#" + id).textContent = "—";
    $("#logs").textContent = "设置已保存，等待重新检查。";
    const url = new URL(location.href);
    url.searchParams.delete("job");
    url.searchParams.delete("aiReview");
    history.replaceState(null, "", url);
    app.ai.renderAiButton();
    app.dashboard.render();
  }
  function mount() {
    $("#audit").onclick = async () => {
      try {
        if (state.settingsDirty || app.settings?.isBusy())
          throw new Error("请先保存或重新载入转换设置。");
        const profile = app.profiles.selectedProfile();
        if (state.blenderSelectionRequired)
          throw new Error(
            "你刚刚识别了已打开的 Blender。请先在下方点击“选择现有 Profile”或“创建草稿 Profile”，确认本次源文件和输出目录。",
          );
        if (
          state.discoveredSourceBlend &&
          profile?.sourceBlend !== state.discoveredSourceBlend
        )
          throw new Error(
            `当前 Profile 的源文件是\n${profile?.sourceBlend || "未选择"}\n\n但你确认的 Blender 场景是\n${state.discoveredSourceBlend}\n\n两者不一致，已阻止审计。请重新选择正确的 Profile。`,
          );
        $("#writeSource").checked = !!profile?.sourceWritebackAutomatic;
        state.current = await json("/api/jobs/audit", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            profileId: $("#profile").value,
            captureReferenceRender: $("#captureReference").checked,
          }),
        });
        state.audit = null;
        app.dashboard.armAutomatic(state.current.id);
        bindEvents();
        renderJob();
      } catch (e) {
        app.dashboard.showError(e);
      }
    };
    $("#cancel").onclick = async () => {
      if (state.current)
        state.current = await json(`/api/jobs/${state.current.id}`, {
          method: "DELETE",
        });
      renderJob();
    };
    $("#run").onclick = async () => {
      const profile = app.profiles.selectedProfile();
      if (
        state.current?.writeBackSource &&
        !profile?.sourceWritebackAutomatic &&
        !confirm(
          `将直接清理 ${profile?.sourceBlend || "源 .blend"}。工具会先生成完整备份并校验 SHA-256；是否继续？`,
        )
      )
        return;
      try {
        const id = state.current?.id;
        if (state.current?.state !== "Approved" || state.settingsDirty || app.ai?.isBusy?.()) return;
        const updated = await json(`/api/jobs/${id}/run`, {
          method: "POST",
        });
        if (state.current?.id !== id) return;
        state.current = updated;
        bindEvents();
        renderJob();
      } catch (e) {
        app.dashboard.showError(e);
      }
    };
  }
  return {
    restoreJob,
    bindEvents,
    notifyTerminal,
    renderJob,
    clearForSettings,
    mount,
  };
};
