// Only ambiguous export ownership opens a decision dialog; automatic removals stay quiet.
window.ArtPipelineModules.ownership = function (app) {
  const { $, state, escapeHtml: esc } = app;
  let jobId = null,
    shown = null;
  function conflicts() {
    return state.audit?.exportOwnership?.conflicts || [];
  }
  function pending() {
    return conflicts().some(
      (c) =>
        !c.candidates?.some(
          (x) => x.assetId === state.exportOwnershipChoices?.[c.id],
        ),
    );
  }
  function render() {
    if (jobId !== state.current?.id) {
      jobId = state.current?.id;
      state.exportOwnershipChoices = {};
      $("#ownershipDialog").close();
    }
    const issues = conflicts();
    $("#ownershipReview").classList.toggle("hidden", !issues.length);
    if (!issues.length) return;
    $("#ownershipSummary").textContent =
      `${issues.length} 组导出归属需要确认，自动规则无法安全选择。`;
    const revision = jobId + ":" + state.current?.auditPath;
    if (shown !== revision && state.current?.state === "AwaitingApproval") {
      shown = revision;
      open();
    }
  }
  function open() {
    $("#ownershipChoices").innerHTML = conflicts()
      .map(
        (c) =>
          `<section class="settings-module"><h3>${esc(c.reason)}</h3><p>${c.objects.map(esc).join(" · ")}</p>${c.candidates?.length ? `<label>只保留在哪个资产中？<select data-owner-choice="${esc(c.id)}"><option value="">请选择，不会自动猜测</option>${c.candidates.map((x) => `<option value="${esc(x.assetId)}" ${state.exportOwnershipChoices?.[c.id] === x.assetId ? "selected" : ""}>${esc(x.assetId)} · ${esc(x.role)}</option>`).join("")}</select></label>` : "<p>没有安全候选，请修正导出职责元数据后重新检查；也可以让 AI 分析这份报告。</p>"}</section>`,
      )
      .join("");
    $("#ownershipChoices")
      .querySelectorAll("[data-owner-choice]")
      .forEach(
        (el) =>
          (el.onchange = () => {
            state.exportOwnershipChoices[el.dataset.ownerChoice] = el.value;
            $("#ownershipConfirm").disabled = pending();
            app.jobs.renderJob();
          }),
      );
    $("#ownershipConfirm").disabled = pending();
    if (!$("#ownershipDialog").open) $("#ownershipDialog").showModal();
  }
  function mount() {
    $("#ownershipOpen").onclick = open;
    $("#ownershipClose").onclick = () => $("#ownershipDialog").close();
    $("#ownershipConfirm").onclick = () => {
      $("#ownershipDialog").close();
      app.jobs.renderJob();
    };
    $("#ownershipAi").onclick = () => {
      $("#ownershipDialog").close();
      $("#aiReview").onclick();
    };
  }
  return { mount, render, pending, open };
};
