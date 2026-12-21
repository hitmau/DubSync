(() => {
  "use strict";
  const root = document.getElementById("dubStatusMap");
  if (!root) return;
  const $ = id => document.getElementById(id);
  const canvas = $("dubStatusCanvas");
  const tooltip = $("dubStatusPointTooltip");
  const seenKey = "dubsync.status.critical-seen.v1";
  let snapshot = null, timer = 0, busy = false;
  let mapColumns = 1, mapStep = 1, hoveredIndex = -1;
  let hoverClientX = 0, hoverClientY = 0;
  const seen = new Set(JSON.parse(localStorage.getItem(seenKey) || "[]"));
  const colors = {ready:"#17ba68",publishing:"#a15bff",publish_error:"#ffae42",queued:"#4e5864",generating:"#1887ff",error:"#ff4d59"};
  const format = n => Number(n || 0).toLocaleString("pt-BR");

  function draw() {
    if (!snapshot || root.getClientRects().length === 0) return;
    const width = canvas.clientWidth, height = canvas.clientHeight;
    if (!width || !height) return;
    const scale = Math.min(window.devicePixelRatio || 1, 2);
    canvas.width = Math.round(width * scale); canvas.height = Math.round(height * scale);
    const ctx = canvas.getContext("2d"); ctx.scale(scale, scale);
    const points = snapshot.points || [];
    const columns = Math.max(1, Math.ceil(points.length / Math.max(1, Math.floor(height / 8))));
    const step = width / columns, size = Math.max(2, Math.min(7, step - 2));
    mapColumns = columns; mapStep = step;
    points.forEach((point, index) => {
      const status = point[1], x = (index % columns) * step + 1, y = Math.floor(index / columns) * 8 + 1;
      ctx.fillStyle = colors[status] || colors.queued;
      if (status === "error") { ctx.beginPath(); ctx.moveTo(x + size/2,y); ctx.lineTo(x+size,y+size); ctx.lineTo(x,y+size); ctx.fill(); }
      else if (status === "queued") { ctx.beginPath(); ctx.arc(x+size/2,y+size/2,size/3,0,Math.PI*2); ctx.fill(); }
      else ctx.fillRect(x,y,size,size);
    });
    if (hoveredIndex >= 0 && hoveredIndex < points.length) {
      const x = (hoveredIndex % columns) * step + 1;
      const y = Math.floor(hoveredIndex / columns) * 8 + 1;
      ctx.save();
      ctx.strokeStyle = "#f5fbff";
      ctx.lineWidth = 1.5;
      ctx.shadowColor = "#69b9ff";
      ctx.shadowBlur = 5;
      ctx.strokeRect(x - .75, y - .75, size + 1.5, size + 1.5);
      ctx.restore();
    }
  }

  function timecode(seconds) {
    if (!Number.isFinite(Number(seconds))) return "";
    const value = Math.max(0, Number(seconds));
    const hours = Math.floor(value / 3600), minutes = Math.floor(value % 3600 / 60);
    const whole = Math.floor(value % 60), millis = Math.round((value % 1) * 1000);
    return `${String(hours).padStart(2,"0")}:${String(minutes).padStart(2,"0")}:${String(whole).padStart(2,"0")}.${String(millis).padStart(3,"0")}`;
  }

  function clearHover() {
    if (hoveredIndex < 0 && tooltip.hidden) return;
    hoveredIndex = -1;
    tooltip.hidden = true;
    draw();
  }

  function updateTooltip(point, index) {
    const [sequence, status, character, text, start, end, durationMs, reason, sourceText] = point;
    const labels = {ready:"No jogo",publishing:"Sincronizando",publish_error:"Erro de envio",queued:"Na fila",generating:"Em geração",error:"Erro de geração"};
    $("dubStatusPointHeading").textContent = `#${sequence ?? index + 1} · ${character || "Sem personagem"} · ${labels[status] || status}`;
    const capture = start != null ? `Vídeo: ${timecode(start)}${end != null ? ` – ${timecode(end)}` : ""}` : "Tempo de captura indisponível";
    const duration = durationMs != null ? ` · Áudio: ${(Number(durationMs)/1000).toLocaleString("pt-BR",{maximumFractionDigits:2})} s` : "";
    $("dubStatusPointTime").textContent = capture + duration;
    $("dubStatusPointText").textContent = sourceText && sourceText !== text
      ? `Legenda original: ${sourceText}\nDublagem: ${text || "indisponível"}`
      : `Legenda: ${text || sourceText || "indisponível"}`;
    $("dubStatusPointReason").textContent = reason ? `Motivo: ${reason}` : "";
    $("dubStatusPointReason").hidden = !reason;
    tooltip.hidden = false;
  }

  function placeTooltip(clientX, clientY) {
    const card = root.getBoundingClientRect();
    const gap = 24, margin = 8;
    const x = clientX - card.left, y = clientY - card.top;
    const width = tooltip.offsetWidth, height = tooltip.offsetHeight;
    const minX = Math.max(margin, margin - card.left);
    const maxX = Math.min(root.clientWidth - margin, window.innerWidth - card.left - margin) - width;
    const minY = Math.max(margin, margin - card.top);
    const maxY = Math.min(root.clientHeight - margin, window.innerHeight - card.top - margin) - height;
    const clamp = (value, low, high) => Math.min(Math.max(value, low), Math.max(low, high));
    const left = x - gap - width, right = x + gap;
    const above = y - gap - height, below = y + gap;
    const preferLeft = x >= root.clientWidth / 2;
    const preferAbove = y >= root.clientHeight / 2;
    const xPos = preferLeft && left >= minX ? left
      : !preferLeft && right <= maxX ? right
      : left >= minX ? left
      : right <= maxX ? right
      : clamp(x - width / 2, minX, maxX);
    const yPos = preferAbove && above >= minY ? above
      : !preferAbove && below <= maxY ? below
      : above >= minY ? above
      : below <= maxY ? below
      : clamp(y - height / 2, minY, maxY);
    tooltip.style.left = `${clamp(xPos, minX, maxX)}px`;
    tooltip.style.top = `${clamp(yPos, minY, maxY)}px`;
  }

  function pointAt(event) {
    const bounds = canvas.getBoundingClientRect();
    const column = Math.floor((event.clientX - bounds.left) / mapStep);
    const row = Math.floor((event.clientY - bounds.top) / 8);
    const index = row * mapColumns + column;
    const point = column >= 0 && column < mapColumns && row >= 0
      ? snapshot?.points?.[index] : null;
    return point ? { point, index } : null;
  }

  canvas.addEventListener("pointermove", event => {
    const hit = pointAt(event);
    if (!hit) { clearHover(); return; }
    const { point, index } = hit;
    if (index !== hoveredIndex) {
      hoveredIndex = index;
      tooltip.scrollTop = 0;
      updateTooltip(point, index);
      draw();
    }
    hoverClientX = event.clientX;
    hoverClientY = event.clientY;
    placeTooltip(hoverClientX, hoverClientY);
  });
  canvas.addEventListener("click", event => {
    const hit = pointAt(event);
    if (hit) void window.DubSyncDubbing?.selectMapPoint(hit.point, snapshot?.batch_id);
  });
  canvas.addEventListener("pointerleave", event => {
    if (event.relatedTarget === tooltip || tooltip.contains(event.relatedTarget)) return;
    clearHover();
  });
  tooltip.addEventListener("pointerleave", event => {
    if (event.relatedTarget === canvas) return;
    clearHover();
  });
  canvas.addEventListener("wheel", event => {
    if (tooltip.hidden || tooltip.scrollHeight <= tooltip.clientHeight) return;
    const previous = tooltip.scrollTop;
    tooltip.scrollTop += event.deltaY;
    if (tooltip.scrollTop !== previous) event.preventDefault();
  }, { passive: false });

  function showCritical(errors) {
    const critical = errors.find(item => item.status === "error" && item.attempt >= item.max_attempts && !seen.has(`${item.job_id}:${item.finished_at}`));
    if (!critical) return;
    seen.add(`${critical.job_id}:${critical.finished_at}`);
    localStorage.setItem(seenKey, JSON.stringify([...seen].slice(-100)));
    $("dubCriticalErrorText").textContent = `Fala #${critical.sequence}: ${critical.text || "(sem texto)"}`;
    $("dubCriticalErrorReason").textContent = `Após ${critical.attempt} tentativas: ${critical.reason || "motivo não informado"}`;
    if (!$("dubCriticalErrorDialog").open) $("dubCriticalErrorDialog").showModal();
  }

  function render(data) {
    snapshot = data;
    const counts = data.counts || {}, total = (data.points || []).length;
    const ready = Number(counts.ready || 0), publishing = Number(counts.publishing || 0);
    const generated = ready + publishing + Number(counts.publish_error || 0);
    const percent = total ? generated / total * 100 : 0;
    $("dubStatusTitle").textContent = `Dublagem · ${data.project_name || (window.DUBSYNC_PROJECT_ID || "projeto").toUpperCase()}`;
    $("dubStatusUpdated").textContent = `Atualizado às ${new Date().toLocaleTimeString("pt-BR", {hour:"2-digit",minute:"2-digit",second:"2-digit"})} · ${data.order_scope === "story" ? `ordem da história · ${data.mapped_blocks} blocos validados` : "ordem do catálogo"}`;
    $("dubStatusState").textContent = data.paused ? "Fila pausada" : "Fila ativa";
    $("dubStatusPercent").textContent = `${percent.toLocaleString("pt-BR",{maximumFractionDigits:1})}%`;
    $("dubStatusGenerated").textContent = `${format(generated)} de ${format(total)} falas geradas`;
    $("dubStatusFill").style.width = `${percent}%`;
    $("dubStatusActive").textContent = `Em geração: ${format(counts.generating)}`;
    $("dubStatusDisk").textContent = `C: ${Number(data.free_gib || 0).toLocaleString("pt-BR",{maximumFractionDigits:1})} GiB livres`;
    $("dubStatusCounts").textContent = `${data.order_scope === "story" ? `Pendentes: ${format(counts.pending)} · ` : ""}Na fila: ${format(counts.queued)} · erros: ${format(counts.error)}`;
    canvas.setAttribute("aria-label", `Mapa de ${total} falas: ${ready} prontas, ${counts.queued || 0} na fila, ${counts.generating || 0} gerando e ${counts.error || 0} com erro`);
    if (hoveredIndex >= total) clearHover();
    else if (hoveredIndex >= 0 && !tooltip.hidden) {
      updateTooltip(data.points[hoveredIndex], hoveredIndex);
      placeTooltip(hoverClientX, hoverClientY);
    }
    draw(); showCritical(data.errors || []);
  }

  async function poll() {
    if (busy) return;
    if (document.getElementById("dubbingView").classList.contains("hidden")) { timer = setTimeout(poll, 5000); return; }
    if (!document.getElementById("dubBootOverlay").hidden) { timer = setTimeout(poll, 1000); return; }
    busy = true;
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 5000);
    try {
      const response = await fetch(`/api/dubbing/status-map?project_id=${encodeURIComponent(window.DUBSYNC_PROJECT_ID || "")}`, {signal:controller.signal,cache:"no-store"});
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
      render(await response.json());
    } catch (error) { $("dubStatusUpdated").textContent = `Consulta indisponível: ${error.message}`; }
    finally { clearTimeout(timeout); busy = false; timer = setTimeout(poll, 5000); }
  }
  $("dubStatusErrorsButton").addEventListener("click", () => {
    const list = $("dubStatusErrorsList"); list.replaceChildren();
    for (const item of snapshot?.errors || []) {
      if (!(["error","publish_error"].includes(item.status))) continue;
      const p = document.createElement("p");
      p.textContent = `#${item.sequence} · ${item.text || "(sem texto)"} — ${item.reason || "Sem detalhe"} (${item.attempt}/${item.max_attempts} tentativas)`;
      list.append(p);
    }
    if (!list.childElementCount) list.textContent = "Nenhum erro no lote atual.";
    $("dubStatusErrorsDialog").showModal();
  });
  $("dubStatusErrorsClose").addEventListener("click", () => $("dubStatusErrorsDialog").close());
  $("dubCriticalErrorClose").addEventListener("click", () => $("dubCriticalErrorDialog").close());
  new ResizeObserver(draw).observe(canvas);
  timer = setTimeout(poll, 500);
})();
