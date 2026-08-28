// Presentation of pipeline stages; percentages are stage counts, not fabricated ETA.
window.ArtPipelineModules.dashboard = function (app) {
  "use strict";
  const { $, state } = app;
  let actionBusy = false,
    lastAttentionJob = null;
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
    const fatal = same ? state.audit?.fatalIssues?.length || 0 : 0;
    const warnings = same ? state.audit?.materialWarnings?.length || 0 : 0;
    const needsChoice =
      same &&
      ((state.audit?.joinGroups || []).some((g) => !g.alreadyJoined) ||
        (state.audit?.libraryDuplicateGroups || []).some(
          (g) => g.uniqueCandidate === false,
        ));
    if (
      same &&
      state.audit &&
      (fatal || warnings || needsChoice) &&
      lastAttentionJob !== job.id
    ) {
      app.drawer.open("Inspection");
      $("#inspectionDetails").open = true;
      lastAttentionJob = job.id;
    }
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
      label = fatal ? "需要处理问题" : "确认并开始转换";
      disabled ||= $("#approve").disabled;
    } else if (same && job.state === "Approved") label = "开始转换";
    else if (active) label = "处理中…";
    else if (same && ["Completed", "Cancelled", "Failed"].includes(job.state))
      label = "重新处理";
    $("#primaryAction").textContent = label;
    $("#primaryAction").disabled = !!disabled;
    if (!same) {
      $("#state").textContent = "准备就绪";
      $("#stage").textContent = "先检查文件，再确认开始转换";
      $("#reviewStatus").classList.add("hidden");
    } else if (
      job.state === "AwaitingApproval" &&
      state.audit &&
      !state.auditLoadError
    ) {
      $("#state").textContent = fatal ? `有 ${fatal} 项需要处理` : "检查完成";
      $("#stage").textContent = fatal
        ? "可尝试 AI 处理，或展开检查详情"
        : displayed?.sourceWritebackAutomatic
          ? "确认后自动整理、备份并清理源文件，再导入 Unity"
          : "确认后自动整理、拼装并导入 Unity";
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
    if (same && job.state === "AwaitingApproval" && app.ownership?.pending()) {
      $("#state").textContent = "需要确认导出归属";
      $("#stage").textContent = "已有冲突报告，请在需求面板选择或让 AI 分析";
      $("#primaryAction").textContent = "查看需要确认的归属";
      $("#primaryAction").disabled = actionBusy || !!state.settingsDirty;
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
    if (app.ownership?.pending()) {
      app.ownership.open();
      return;
    }
    if (app.settings?.isBusy()) return;
    actionBusy = true;
    $("#actionError").classList.add("hidden");
    render();
    try {
      const job = state.current,
        p = app.profiles.selectedProfile();
      if (job?.profileId === p?.id && job.state === "AwaitingApproval") {
        // This click is the user's explicit approval of the completed audit.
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
    }
  }
  function mount() {
    $("#primaryAction").onclick = performAction;
  }
  return { render, mount, showError };
};
