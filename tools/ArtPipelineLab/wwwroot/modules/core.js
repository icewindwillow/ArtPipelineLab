window.ArtPipelineModules = window.ArtPipelineModules || {};
window.ArtPipelineModules.createApp = function () {
  "use strict";
  const state = {
    current: null,
    audit: null,
    profiles: [],
    blenderSelectionRequired: false,
    discoveredSourceBlend: "",
    auditLoadingJob: null,
    auditLoadError: "",
  };
  const $ = (s) => document.querySelector(s);
  async function json(url, opts) {
    const r = await fetch(url, opts);
    const body = await r.json().catch(() => ({}));
    if (!r.ok) throw new Error(body.error || r.statusText);
    return body;
  }
  function escapeHtml(v) {
    return String(v ?? "").replace(
      /[&<>'"]/g,
      (c) =>
        ({
          "&": "&amp;",
          "<": "&lt;",
          ">": "&gt;",
          "'": "&#39;",
          '"': "&quot;",
        })[c],
    );
  }
  const app = {
    state,
    $,
    json,
    escapeHtml,
    terminal: new Set(["Completed", "Failed", "Cancelled"]),
  };
  for (const name of [
    "profiles",
    "jobs",
    "review",
    "auditDetails",
    "lighting",
    "results",
    "ai",
    "dashboard",
    "drawer",
    "settings",
    "ownership",
  ])
    app[name] = window.ArtPipelineModules[name](app);
  app.mount = () => {
    for (const name of [
      "profiles",
      "jobs",
      "review",
      "auditDetails",
      "lighting",
      "results",
      "ai",
      "dashboard",
      "drawer",
      "settings",
      "ownership",
    ])
      app[name].mount?.();
  };
  app.start = async () => {
    app.mount();
    await app.profiles.init();
  };
  return app;
};
