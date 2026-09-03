// Presentation of pipeline stages; percentages are stage counts, not fabricated ETA.
window.ArtPipelineModules.dashboard = function (app) {
  "use strict";
  const { $, state } = app;
  let actionBusy = false;
  const reviewedJobs = new Set();
  // Only an explicit start in this page arms automatic continuation. Restoring
  // an old URL is read-only, and a failed request is never retried by an event.
  let automaticJobId = null;
  const attemptedJobs = new Set();
  function reviewGate() {
    const job = state.current, audit = state.audit;
    const phase = app.ai?.phase?.() || "idle";
    const fatal = audit?.fatalIssues?.length || 0;
    const coverage = !!audit?.profileCoverage?.requiresAiReview;
    const ownership = app.ownership?.pending() || false;
    const choices = (audit?.joinGroups || []).some(g => !g.alreadyJoined) ||
      (audit?.libraryDuplicateGroups || []).some(g =>
        !(g.uniqueCandidate ?? (g.candidates || []).length === 1));
    const hasIssues = !!(fatal || coverage || ownership || choices || audit?.materialWarnings?.length);
    if (job && (hasIssues || phase !== "idle")) reviewedJobs.add(job.id);
    const required = !!job && reviewedJobs.has(job.id);
    const aiDone = app.ai?.canContinue?.() || false;
    const loaded = !!audit && !state.auditLoadError && state.auditLoadingJob !== job?.id;
    return { required, fatal, coverage, ownership, aiDone,
      canProceed: loaded && !fatal && !coverage && !ownership && (!required || aiDone) };
  }
  function armAutomatic(id) { automaticJobId = id; }
  async function maybeAutoContinue() {
    const job = state.current;
    if (!job || job.id !== automaticJobId || job.state !== "AwaitingApproval" ||
        job.profileId !== app.profiles.selectedProfile()?.id || actionBusy ||
        state.settingsDirty || app.settings?.isBusy() || state.blenderSelectionRequired) return;
    const gate = reviewGate();
    if (gate.required) { automaticJobId = null; return; }
    if (!gate.canProceed || app.ai?.isBusy?.()) return;
    automaticJobId = null;
    attemptedJobs.add(job.id);
    await performAction();
  }
  const running = new Set([
    "Queued",
    "Auditing",
    "ProcessingBlender",
    "WaitingForUnity",
    "ProcessingUnity",
  ]);
  const indices = {
    Queued: 0,
    Auditing: 0,
    AwaitingApproval: 1,
    Approved: 2,
    ProcessingBlender: 2,
    WaitingForUnity: 3,
    ProcessingUnity: 3,
    Completed: 5,
  };
  function showError(error) {
    $("#actionError").textContent = error.message;
    $("#actionError").classList.remove("hidden");
  }
  function syncAiBusy() {
    if (state.current) app.jobs.renderJob();
    else render();
  }
  function render() {
    const p = app.profiles.selectedProfile(),
      job = state.current;
    const active = job && running.has(job.state);
    const same = job && job.profileId === p?.id;
    const displayed = active
      ? state.profiles.find((p) => p.id === job.profileId)
      : p;
    $("#sourceFile").textContent =
      displayed?.sourceBlend?.split("/").pop() || "选择 Blender 文件";
    $("#sourceHint").textContent = (
      active ? job.writeBackSource : displayed?.sourceWritebackAutomatic
    )
      ? "自动清理源文件 · 写回前保留完整备份"
      : active
        ? "正在处理此文件 · 源文件保持不变"
        : "读取已保存的文件 · 源文件保持不变";
    $("#profile").disabled =
      !!active || actionBusy || !!state.settingsDirty || app.settings?.isBusy();
    $("#discoverBlender").disabled =
      !!active || actionBusy || !!state.settingsDirty || app.settings?.isBusy();
    $("#cancel").classList.toggle("hidden", !active);
    const count = same
      ? (indices[job.state] ?? (job.handoffPath ? 3 : job.auditPath ? 1 : 0))
      : 0;
    $("#pipelineProgress").value = count;
    $("#progressCount").textContent = `${count} / 5`;
    $("#progressCaption").textContent =
      count === 5 ? "全部阶段已完成" : "按阶段显示进度";
    const failed = same && job.state === "Failed",
      cancelled = same && job.state === "Cancelled";
    document.querySelectorAll(".stage-strip > div").forEach((el, i) => {
      const done = i < count,
        current = same && i === count && !failed && !cancelled;
      el.classList.toggle("complete", done);
      el.classList.toggle("active", current);
      el.classList.toggle("failed", failed && i === count);
      const status = done
        ? "完成"
        : failed && i === count
          ? "出错"
          : current
            ? job.state === "AwaitingApproval"
              ? "待确认"
              : "进行中"
            : "未开始";
      el.setAttribute(
        "aria-label",
        `${el.querySelector("strong").textContent}：${status}`,
      );
    });
    const gate = reviewGate();
    const aiPhase = app.ai?.phase?.() || "idle";
    const aiBusy = app.ai?.isBusy?.() || false;
    let label = "开始处理",
      disabled =
        !p ||
        !p.valid ||
        !!active ||
        actionBusy ||
        state.blenderSelectionRequired ||
        !!state.settingsDirty ||
        app.settings?.isBusy();
    if (same && job.state === "AwaitingApproval") {
      label = gate.required ? "确认并开始转换"
        : automaticJobId === job.id || actionBusy ? "正在开始转换…"
        : attemptedJobs.has(job.id) ? "重试转换" : "继续处理";
      disabled ||= !gate.canProceed;
    } else if (same && job.state === "Approved") label = "继续转换";
    else if (active) label = "处理中…";
    else if (same && ["Completed", "Cancelled", "Failed"].includes(job.state))
      label = "重新处理";
    $("#primaryAction").textContent = label;
    $("#primaryAction").disabled = !!disabled || aiBusy;
    document.querySelector(".status-readout")?.classList.remove("warning");
    if (!same) {
      $("#state").textContent = "准备就绪";
      $("#stage").textContent = "检查通过后自动转换；发现问题时暂停并提示 AI 处理";
      $("#reviewStatus").classList.add("hidden");
    } else if (
      job.state === "AwaitingApproval" &&
      state.audit &&
      !state.auditLoadError
    ) {
      const warningState = gate.required && !gate.canProceed;
      document.querySelector(".status-readout")?.classList.toggle("warning", warningState);
      $("#state").textContent = aiBusy ? "AI 处理中"
        : warningState ? (gate.fatal ? `有 ${gate.fatal} 项需要处理` : "需要 AI 处理")
        : gate.required ? "AI 处理完成" : "检查通过";
      $("#stage").textContent = aiBusy
        ? "请等待 AI 处理完成，主按钮暂不可用"
        : warningState
          ? gate.aiDone
            ? "仍有阻断项未解决，请查看 AI 结果和检查详情，修复后重新检查"
            : aiPhase === "ready"
              ? "请点击“查看分析结果”，完成建议应用或待办处理后再继续"
              : "请点击下方“AI 处理”；处理完成前不能开始转换"
          : gate.required
            ? "请确认 AI 处理结果，再点击“确认并开始转换”"
            : automaticJobId === job.id || actionBusy
              ? "未发现需要处理的问题，正在自动开始转换"
              : "已恢复上次检查结果，点击“继续处理”接着转换";
      $("#reviewStatus").classList.add("hidden");
    } else if (job.state === "Approved") {
      $("#state").textContent = "准备转换";
      $("#stage").textContent = "方案已确认，点击开始转换";
      $("#reviewStatus").classList.add("hidden");
    } else if (cancelled) {
      $("#state").textContent = "已取消";
      $("#stage").textContent = "可重新选择文件并开始";
    } else if (job.state === "Completed") {
      $("#state").textContent = "处理完成";
      $("#stage").textContent =
        state.resultJobId === job.id
          ? state.result?.edgarPrefab
            ? "美术资产与 Edgar 关卡模板已生成"
            : "美术资产已生成 · 未生成 Edgar 关卡模板"
          : "资产处理完成，正在读取输出清单";
    } else if (active) {
      $("#state").textContent =
        count === 0 ? "检查文件中" : count === 2 ? "整理资产中" : "构建场景中";
    }
    if (state.settingsDirty) {
      $("#stage").textContent = "有未保存的设置，请先保存或重新载入";
    }
    app.settings?.sync();
    if (failed) {
      $("#state").textContent = "处理暂停";
      $("#stage").textContent = job.error || "请查看右侧执行记录";
    }
  }
  async function performAction() {
    if (actionBusy || $("#primaryAction").disabled || state.settingsDirty)
      return;
    if (app.settings?.isBusy()) return;
    actionBusy = true;
    $("#actionError").classList.add("hidden");
    render();
    try {
      const job = state.current,
        p = app.profiles.selectedProfile();
      if (job?.profileId === p?.id && job.state === "AwaitingApproval") {
        if (!reviewGate().canProceed) return;
        // Either the user confirmed an AI-reviewed issue, or their explicit
        // start authorized continuation of this clean audit.
        await $("#approve").onclick();
        if (state.current?.id === job.id && state.current.state === "Approved")
          await $("#run").onclick();
      } else if (job?.profileId === p?.id && job.state === "Approved")
        await $("#run").onclick();
      else await $("#audit").onclick();
    } catch (error) {
      showError(error);
    } finally {
      actionBusy = false;
      render();
      await maybeAutoContinue();
    }
  }
  function mount() {
    $("#primaryAction").onclick = performAction;
  }
  return { render, mount, showError, syncAiBusy, reviewGate, armAutomatic, maybeAutoContinue };
};
