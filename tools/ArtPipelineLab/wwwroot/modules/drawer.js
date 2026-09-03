// Two captive layers in the left housing. Neither navigation nor motion saves a draft.
window.ArtPipelineModules.drawer = function (app) {
  const { $ } = app;
  const pages = ["Output", "Lighting", "Materials", "Optimize", "Inspection"],
    allPages = [...pages, "AI"];
  let expanded = false,
    selected = "Output";
  function refreshPages() {
    for (const name of allPages) {
      const active = name === selected,
        page = $("#settingsPage" + name),
        tab = $("#settingsTab" + name);
      if (page) {
        page.hidden = !active;
        page.inert = !active;
        page.classList.toggle("sheet-active", active);
      }
      tab.setAttribute("aria-selected", String(active));
      tab.setAttribute("tabindex", active ? "0" : "-1");
    }
    $("#settingsForm").hidden = selected === "Inspection";
  }
  function selectPage(name, focus = false) {
    if (!allPages.includes(name)) return;
    selected = name;
    // Page navigation must stay inside the open technical-details drawer.
    // Closing it here made every tab click appear to jump back to the main panel.
    refreshPages();
    if (focus) $("#settingsTab" + name).focus({ preventScroll: true });
  }
  function setOpen(next, page) {
    if (page) selectPage(page);
    if (expanded === next) return;
    const panel = $("#technicalDetails"),
      standard = $("#standardPanel");
    expanded = next;
    if (next) {
      panel.inert = false;
      panel.setAttribute("aria-hidden", "false");
      $("#drawerClose").focus({ preventScroll: true });
    } else {
      standard.inert = false;
      standard.setAttribute("aria-hidden", "false");
      $("#advancedSettingsButton").focus({ preventScroll: true });
    }
    panel.inert = !next;
    panel.setAttribute("aria-hidden", String(!next));
    standard.inert = next;
    standard.setAttribute("aria-hidden", String(next));
    $("#advancedSettingsButton").setAttribute("aria-expanded", String(next));
    $("#deviceAssembly").classList.toggle("drawer-open", next);
    refreshPages();
    if (next) app.settings.sync();
  }
  function revealField(field) {
    const page = field.closest?.(".settings-sheet");
    if (page) setOpen(true, page.id.replace("settingsPage", ""));
    // Native validation can target a field within a collapsed fine-tuning drawer.
    for (
      let parent = field.parentElement;
      parent && parent !== $("#technicalDetails");
      parent = parent.parentElement
    )
      if (parent.tagName === "DETAILS") parent.open = true;
  }
  function mount() {
    $("#advancedSettingsButton").onclick = () => setOpen(!expanded);
    $("#drawerClose").onclick = () => setOpen(false);
    for (const [index, name] of pages.entries()) {
      const tab = $("#settingsTab" + name);
      if (!tab) continue;
      tab.onclick = () => selectPage(name);
      tab.onkeydown = (event) => {
        const next =
          event.key === "ArrowRight"
            ? (index + 1) % pages.length
            : event.key === "ArrowLeft"
              ? (index + pages.length - 1) % pages.length
              : event.key === "Home"
                ? 0
                : event.key === "End"
                  ? pages.length - 1
                  : null;
        if (next === null) return;
        event.preventDefault();
        selectPage(pages[next], true);
      };
    }
    const aiTab = $("#settingsTabAI");
    if (aiTab) aiTab.onclick = () => selectPage("AI");
    $("#technicalDetails").onkeydown = (event) => {
      if (event.key === "Escape" && event.target === $("#drawerClose")) {
        event.preventDefault();
        setOpen(false);
      }
    };
    refreshPages();
  }
  return {
    mount,
    refreshPages,
    selectPage,
    revealField,
    open: (page) => setOpen(true, page),
    close: () => setOpen(false),
    isOpen: () => expanded,
  };
};
