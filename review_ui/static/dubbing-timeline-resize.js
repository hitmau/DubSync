(() => {
  const content = document.querySelector("#dubTimelinePanel .dub-timeline-content");
  const handle = document.getElementById("dubTimelineVideoResize");
  const tools = content?.querySelector(".dub-timeline-tools");
  if (!content || !handle || !tools) return;

  const key = `dubsync.dub.timelineVideoRatio.v1.${window.DUBSYNC_PROJECT_ID || "default"}`;
  const defaultRatio = .72;
  let ratio = defaultRatio;
  let drag = null;
  try {
    const saved = Number(localStorage.getItem(key));
    if (Number.isFinite(saved) && saved >= .1 && saved <= .95) ratio = saved;
  } catch { /* preferência local opcional */ }

  function dimensions() {
    const style = getComputedStyle(content);
    const padding = (parseFloat(style.paddingTop) || 0) + (parseFloat(style.paddingBottom) || 0);
    const gap = parseFloat(style.rowGap) || 0;
    const flexible = content.clientHeight - padding - handle.offsetHeight - tools.offsetHeight - gap * 3;
    const maximum = Math.max(36, flexible - 44);
    return { flexible, minimum: Math.min(60, maximum), maximum };
  }

  function apply() {
    const size = dimensions();
    if (size.flexible <= 0) return;
    const height = Math.max(size.minimum, Math.min(size.maximum, size.flexible * ratio));
    content.style.setProperty("--dub-video-height", `${height}px`);
    handle.setAttribute("aria-valuenow", String(Math.round(height / size.flexible * 100)));
    handle.setAttribute("aria-valuetext", `Vídeo: ${Math.round(height)} pixels de altura`);
  }

  function setHeight(height) {
    const size = dimensions();
    if (size.flexible <= 0) return;
    ratio = Math.max(size.minimum, Math.min(size.maximum, height)) / size.flexible;
    apply();
  }

  function save() {
    try { localStorage.setItem(key, String(ratio)); } catch { /* preferência local opcional */ }
  }

  handle.addEventListener("pointerdown", (event) => {
    if (event.button !== 0) return;
    event.preventDefault();
    drag = { y: event.clientY, height: content.querySelector(".dub-video-wrap").getBoundingClientRect().height };
    handle.setPointerCapture(event.pointerId);
    handle.classList.add("dragging");
  });

  handle.addEventListener("pointermove", (event) => {
    if (!drag) return;
    setHeight(drag.height + event.clientY - drag.y);
  });

  const finish = () => {
    if (!drag) return;
    drag = null;
    handle.classList.remove("dragging");
    save();
  };
  handle.addEventListener("pointerup", finish);
  handle.addEventListener("pointercancel", finish);
  handle.addEventListener("lostpointercapture", finish);

  handle.addEventListener("keydown", (event) => {
    if (!["ArrowUp", "ArrowDown", "Home", "End"].includes(event.key)) return;
    event.preventDefault();
    event.stopPropagation();
    const size = dimensions();
    const current = content.querySelector(".dub-video-wrap").getBoundingClientRect().height;
    const step = event.shiftKey ? 24 : 8;
    const next = event.key === "Home" ? size.minimum : event.key === "End" ? size.maximum
      : current + (event.key === "ArrowDown" ? step : -step);
    setHeight(next);
    save();
  });

  handle.addEventListener("dblclick", () => { ratio = defaultRatio; apply(); save(); });
  if (typeof ResizeObserver === "function") new ResizeObserver(apply).observe(content);
  window.addEventListener("resize", apply);
  apply();
})();
