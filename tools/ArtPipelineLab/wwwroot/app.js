// Composition root only. Each feature owns its events and rendering.
(() => {
  const app = window.ArtPipelineModules.createApp();
  const restart = document.querySelector("#restartWorkbench");
  restart?.addEventListener("click", async () => {
    if (!confirm("确认重启工作台并清空当前进度？运行中的任务会取消；不会删除任何 Blender、Profile 或输出文件。")) return;
    restart.querySelector("span:last-child").textContent = "重启中…";
    // Clear the browser's resume state before contacting the server.  A
    // malformed/proxy response must never strand the UI on an old job URL.
    const url = new URL(window.location.href);
    url.searchParams.delete("job");
    url.searchParams.delete("aiReview");
    url.searchParams.set("restarted", "1");
    sessionStorage.setItem("artpipeline.restart.pending", "1");
    const request = app.json("/api/system/restart", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: "{}",
      }).catch((error) => {
        // The fresh page verifies health.  An empty or interrupted local
        // response must not keep the old job screen alive.
        console.warn("工作台重启请求未返回可读响应", error);
      });
    // Never let an unresponsive local request permanently disable the power
    // control.  Give the reset a brief chance to finish, then leave the stale
    // page unconditionally.
    await Promise.race([
      request,
      new Promise((resolve) => setTimeout(resolve, 1200)),
    ]);
    window.location.replace(url.toString());
  });
  // Lets the tiny markup-level fallback know that the normal handler above
  // was installed successfully.
  window.ArtPipelineRestartReady = true;
  app.start().catch((error) => {
    app.$("#health").className = "health bad";
    app.$("#health").textContent = error.message;
  });
})();
