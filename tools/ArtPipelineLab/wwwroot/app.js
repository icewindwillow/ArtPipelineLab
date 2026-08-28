// Composition root only. Each feature owns its events and rendering.
(() => {
  const app = window.ArtPipelineModules.createApp();
  app.start().catch((error) => {
    app.$("#health").className = "health bad";
    app.$("#health").textContent = error.message;
  });
})();
