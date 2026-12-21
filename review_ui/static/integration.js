(() => {
  const $ = (selector, root = document) => root.querySelector(selector);
  const $$ = (selector, root = document) => [...root.querySelectorAll(selector)];
  const state = { profile: null, plugins: [], mapping: [], offset: 0, total: 0, eligible: 0,
    autoEligible: 0, autoAmbiguous: 0, approved: 0, mapped: 0, testRuns: [], loading: false };
  let toastTimer;

  function escapeHtml(value) {
    return String(value ?? "").replace(/[&<>"']/g, (char) => ({
      "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;",
    })[char]);
  }

  async function request(url, options = {}) {
    const response = await fetch(url, { ...options, headers: {
      ...(options.body ? { "Content-Type": "application/json" } : {}), ...(options.headers || {}),
    } });
    const contentType = response.headers.get("content-type") || "";
    const data = contentType.includes("application/json") ? await response.json() : await response.text();
    if (!response.ok) {
      const detail = data?.detail;
      throw new Error(typeof detail === "string" ? detail : detail?.message || `Falha HTTP ${response.status}`);
    }
    return data;
  }

  function toast(message, error = false) {
    const box = $("#integrationToast");
    box.textContent = message;
    box.classList.toggle("error", error);
    box.classList.add("visible");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => box.classList.remove("visible"), 3800);
  }

  function setStatus(id, good, text) {
    const element = $(id);
    if (!element) return;
    element.classList.toggle("good", Boolean(good));
    element.classList.toggle("pending", !good);
    if (text !== undefined) element.textContent = text;
  }

  function setActivePluginSelect() {
    const select = $("#activePluginSelect");
    const selectedId = state.profile?.plugin?.plugin_record_id || "";
    const plugins = state.plugins.filter((plugin) => isPluginCompatible(plugin) || plugin.plugin_record_id === selectedId);
    select.innerHTML = `<option value="">Nenhum plugin vinculado</option>` + plugins.map((plugin) =>
      `<option value="${escapeHtml(plugin.plugin_record_id)}" ${plugin.plugin_record_id === selectedId ? "selected" : ""}>${escapeHtml(plugin.name)} · v${escapeHtml(plugin.version)}</option>`
    ).join("");
    select.disabled = state.plugins.length === 0 || !state.profile;
    select.title = !state.profile ? "Salve a configuração do jogo antes de escolher um plugin" : "Escolha um adaptador ou remova o vínculo selecionando Nenhum";
  }

  function isPluginCompatible(plugin) {
    const project = window.DUBSYNC_PROJECT || {};
    const gameNames = [project.game_title, project.name, project.slug].filter(Boolean).map((value) => String(value).toLocaleLowerCase());
    const games = plugin.games_json || [];
    const gameMatch = !games.length || games.some((game) => {
      const key = String(game).toLocaleLowerCase();
      return key === "any" || gameNames.some((name) => name.includes(key) || key.includes(name));
    });
    const configuredEngine = String(state.profile?.engine || "");
    const engine = String(!configuredEngine || configuredEngine.toLocaleLowerCase() === "unknown"
      ? (/replaced/i.test(gameNames.join(" ")) ? "Unity IL2CPP" : "")
      : configuredEngine).toLocaleLowerCase();
    const engines = plugin.engines_json || [];
    const engineMatch = !engines.length || engines.some((item) => {
      const key = String(item).toLocaleLowerCase();
      return key === "any" || !engine || engine.includes(key) || key.includes(engine);
    });
    return gameMatch && engineMatch;
  }

  function fillProfile() {
    const form = $("#profileForm");
    const profile = state.profile;
    const project = window.DUBSYNC_PROJECT || {};
    form.elements.engine.value = profile?.engine || (/replaced/i.test(project.game_title || project.name || "") ? "Unity IL2CPP" : "unknown");
    form.elements.build_version.value = profile?.build?.version || project.game_version || "";
    form.elements.platform.value = profile?.build?.platform || project.platform || "";
    form.elements.language.value = profile?.language || project.dub_language || "pt-BR";
    form.elements.executable_path.value = profile?.executable_path || "";
    form.elements.install_root.value = profile?.install_root || "";
    form.elements.audio_format.value = profile?.audio_profile_json?.format || "ogg";
    form.elements.bitrate_kbps.value = profile?.audio_profile_json?.bitrate_kbps || 64;
    form.elements.volume_percent.value = profile?.audio_profile_json?.volume_percent ?? 100;
    $("#dubSyncVolumeValue").value = `${form.elements.volume_percent.value}%`;
    form.elements.mix_balance.value = profile?.audio_profile_json?.mix_balance ?? 100;
    $("#mixAuto").checked = profile?.audio_profile_json?.mix_mode === "auto";
    updateMixLabel();
    $("#heroBuildLabel").textContent = profile?.build?.version ? `Build ${profile.build.version}` : "Build não configurada";
    $("#summaryExecutable").textContent = profile?.executable_path || "Não configurado";
    $("#summaryEngine").textContent = profile?.engine || "—";
    $("#summaryPlugin").textContent = profile?.plugin?.name || "Nenhum";
    $("#publicationAdapter").textContent = profile?.plugin?.name || "Pendente";
    const audio = profile?.audio_profile_json || {};
    $("#compatAudio").textContent = `${String(audio.format || "ogg").toUpperCase()}${audio.format === "wav" ? "" : " Vorbis"} · mono · ${(audio.sample_rate || 24000) / 1000} kHz`;
    const configured = Boolean(profile?.executable_exists && profile?.game_build_id);
    const callbackObserved = Boolean(profile?.last_runtime_event);
    const resolvedObserved = Boolean(profile?.last_resolved_event);
    const matchedObserved = Boolean(profile?.last_matched_event);
    setStatus("#statusGame", configured, configured ? "✓" : "·");
    $("#statusGameText").textContent = configured ? "Executável encontrado · build cadastrada" : "Caminho ou build pendentes";
    setStatus("#statusBridge", callbackObserved, callbackObserved ? "✓" : "·");
    $("#statusBridgeText").textContent = matchedObserved ? "Áudio automático reproduzido dentro do jogo" : resolvedObserved ? "Fala reconhecida; confira o estado do áudio" : callbackObserved ? "Callback recebido; procurando take aprovado pelo texto" : "Aguardando uma fala real";
    $("#summaryIntegration").textContent = matchedObserved ? "Áudio no jogo confirmado" : resolvedObserved ? "Correspondência de texto confirmada" : configured ? "Perfil configurado" : "Configuração pendente";
    $("#summaryIntegrationIcon").classList.toggle("green", matchedObserved || configured);
    $("#summaryIntegrationIcon").classList.toggle("amber", !matchedObserved && !configured);
    $("#summaryIntegrationIcon").textContent = matchedObserved || configured ? "✓" : "·";
    $("#heroStatusDot").classList.toggle("configured", configured);
    $("#runtimeHeaderState").textContent = matchedObserved ? "Áudio no jogo confirmado" : resolvedObserved ? "Fala reconhecida" : profile?.runtime_ready ? "Runtime conectado" : "Runtime pendente";
    const runtimeConfirmed = Boolean(profile?.runtime_ready || matchedObserved);
    $("#runtimeHeaderState").previousElementSibling?.classList.toggle("green", runtimeConfirmed);
    $("#runtimeHeaderState").previousElementSibling?.classList.toggle("amber", !runtimeConfirmed);
    $("#testPluginState").classList.toggle("good", Boolean(profile?.binding));
    $("#testPluginState").textContent = profile?.binding ? "✓" : "○";
    $("#testBridgeState").classList.toggle("good", matchedObserved);
    $("#testBridgeState").textContent = matchedObserved ? "✓" : "○";
    $("#testBridgeText").textContent = matchedObserved ? "O plugin localizou e reproduziu um take aprovado no FMOD do jogo." : resolvedObserved ? "O plugin localizou o take; a reprodução ainda não foi confirmada." : "Aguardando o primeiro diálogo real no jogo.";
  }

  function renderCatalog() {
    const catalog = $("#pluginCatalog");
    const active = state.profile?.plugin?.plugin_record_id;
    const plugins = $("#showAllPlugins")?.checked ? state.plugins : state.plugins.filter((plugin) =>
      isPluginCompatible(plugin) || plugin.plugin_record_id === active);
    if (!plugins.length) {
      catalog.innerHTML = `<p class="empty-row">Nenhum plugin compatível. Marque “Mostrar todos” para inspecionar o catálogo completo.</p>`;
      return;
    }
    catalog.innerHTML = plugins.map((plugin) => {
      const hookObserved = plugin.plugin_record_id === active && Boolean(state.profile?.last_matched_event);
      const runtimeInstalled = plugin.plugin_record_id === active && Boolean(state.profile?.runtime_installed);
      const status = runtimeInstalled ? "Instalado no jogo" : plugin.status === "installed" ? "Instalado" : hookObserved ? "Hook observado" : plugin.status === "adapter_pending" ? "Adaptador pendente" : plugin.status === "metadata_only" ? "Manifesto · não verificado" : "Planejado";
      const compatible = isPluginCompatible(plugin);
      const bindDisabled = !state.profile || plugin.plugin_record_id === active || !compatible;
      const bindTitle = plugin.plugin_record_id === active ? "Este plugin já está vinculado" : !state.profile
        ? "Salve a configuração do jogo primeiro" : !compatible ? "Este plugin não declara compatibilidade com o jogo ou a engine" : "Vincular este adaptador ao jogo atual";
      return `<article class="plugin-card ${plugin.plugin_record_id === active ? "plugin-active" : ""}">
        <div class="plugin-emblem">✣</div><div class="plugin-card-copy"><div class="plugin-card-title"><h2>${escapeHtml(plugin.name)}</h2><span>v${escapeHtml(plugin.version)}</span></div>
        <p>${escapeHtml(plugin.description)}</p><div class="plugin-tags">${(plugin.engines_json || []).map((engine) => `<span>${escapeHtml(engine)}</span>`).join("")}${(plugin.capabilities_json || []).slice(0, 4).map((cap) => `<span>${escapeHtml(cap.replaceAll("_", " "))}</span>`).join("")}</div></div>
        <div class="plugin-card-action"><span class="plugin-state ${runtimeInstalled || plugin.status === "installed" || hookObserved ? "installed" : "pending"}">${status}</span>
        <button class="button ${plugin.plugin_record_id === active ? "quiet" : "outline"}" type="button" data-bind-plugin="${escapeHtml(plugin.plugin_record_id)}" title="${escapeHtml(bindTitle)}" ${bindDisabled ? "disabled" : ""}>${plugin.plugin_record_id === active ? "Ativo neste jogo" : "Vincular ao jogo"}</button></div></article>`;
    }).join("");
  }

  function renderMapping() {
    const search = $("#mappingSearch").value.trim().toLocaleLowerCase();
    const approvedOnly = $("#onlyApproved").checked;
    const items = state.mapping.filter((item) => {
      if (approvedOnly && !item.approved_take_id) return false;
      return !search || [item.source_text, item.dub_text, item.runtime_trigger_id, item.speaker]
        .some((value) => String(value || "").toLocaleLowerCase().includes(search));
    });
    const body = $("#mappingBody");
    if (!items.length) {
      body.innerHTML = `<tr><td colspan="4" class="empty-row">Nenhuma fala corresponde ao filtro.</td></tr>`;
      return;
    }
    body.innerHTML = items.map((item) => `<tr data-occurrence="${escapeHtml(item.occurrence_id)}">
      <td><b>${escapeHtml(item.source_text || item.dub_text || "(fala sem texto)")}</b><small>${escapeHtml(item.speaker || "Personagem não vinculado")} · ${escapeHtml(item.occurrence_id)}</small></td>
      <td>${item.approved_take_id ? `<span class="take-good">✓ ${escapeHtml(item.approved_take_id)}</span>` : `<span class="take-missing">Sem take aprovado</span>`}</td>
      <td class="trigger-cell"><select class="trigger-type" aria-label="Tipo de trigger" title="Origem do identificador emitido pelo jogo"><option value="articy_external_id" ${item.runtime_trigger_type === "articy_external_id" || !item.runtime_trigger_type ? "selected" : ""}>Articy ExternalId</option><option value="articy_object_id" ${item.runtime_trigger_type === "articy_object_id" ? "selected" : ""}>Articy Object ID</option><option value="custom_event_id" ${item.runtime_trigger_type === "custom_event_id" ? "selected" : ""}>ID customizado</option></select><input class="trigger-id" value="${escapeHtml(item.runtime_trigger_id || "")}" maxlength="160" placeholder="Cole o ID observado" title="Cole o ID real observado no evento runtime; para Object ID, use o número completo"><small>${item.runtime_trigger_id ? "Gatilho salvo" : "Aguardando ID real do jogo"}</small></td>
      <td><button class="button quiet save-mapping" type="button" title="Salvar o gatilho real desta fala">Salvar</button>${item.runtime_trigger_id ? `<button class="button quiet clear-mapping" type="button" title="Remover o gatilho desta fala e desatualizar o pacote atual">Remover</button>` : ""}</td></tr>`).join("");
  }

  function updateCounts() {
    $("#mappingTotals").textContent = `${state.mapped}/${state.total} gatilhos · ${state.eligible} prontos`;
    $("#mappingPageInfo").textContent = `${state.mapping.length} de ${state.total} ocorrências`;
    $("#loadMoreMappings").hidden = state.mapping.length >= state.total;
    $("#summaryMapping").textContent = `${state.autoEligible} prontas por texto · ${state.mapped} correlações guardadas`;
    $("#summaryTakes").textContent = `${state.approved} aprovados`;
    $("#publicationEligible").textContent = String(state.eligible);
    $("#statusManifestText").textContent = state.autoEligible
      ? `${state.autoEligible} falas com texto único e take aprovado · ${state.autoAmbiguous} ambíguas serão ignoradas · ${state.mapped} correlações manuais preservadas`
      : state.mapped ? `Sem correspondências automáticas únicas · ${state.mapped} correlações manuais preservadas` : "Aprove takes com texto para preparar a correspondência automática";
    setStatus("#statusManifest", state.eligible > 0, state.eligible ? "✓" : "·");
    const packageReady = state.profile?.latest_package?.status === "ready";
    $("#testPackageState").classList.toggle("good", packageReady);
    $("#testPackageState").textContent = packageReady ? "✓" : "○";
  }

  async function loadMapping(reset = true) {
    if (state.loading) return;
    state.loading = true;
    if (reset) { state.offset = 0; state.mapping = []; }
    try {
      const page = await request(`/api/integration/mapping?limit=500&offset=${state.offset}`);
      state.total = page.total;
      state.mapped = page.mapped_count;
      state.approved = page.approved_count;
      state.autoEligible = page.auto_eligible_count || 0;
      state.autoAmbiguous = page.auto_ambiguous_count || 0;
      state.eligible = page.package_eligible_count ?? page.eligible_count;
      state.mapping.push(...page.items);
      state.offset += page.items.length;
      updateCounts();
      renderMapping();
    } finally { state.loading = false; }
  }

  function renderTestRuns() {
    const list = $("#testRunsList");
    const correctStarts = Math.max(0, ...state.testRuns.map((run) => Number(run.summary_json?.acceptance_gate?.correct_starts || 0)));
    $("#gateSummary").textContent = correctStarts
      ? `${correctStarts}/10 falas corretas no checklist. O smoke externo passou; falta integrar a mixagem e validar outras falas.`
      : "Configure a build, aprove takes com texto reconhecível e gere o pacote para ativação automática na pasta do jogo.";
    const latestPackage = state.profile?.latest_package;
    const runningThisPackage = state.testRuns.some((run) => run.status === "running" && run.package_id === latestPackage?.package_id);
    const launch = latestPackage?.status === "ready" && !runningThisPackage
      ? `<button class="button outline" type="button" data-start-test="${escapeHtml(latestPackage.package_id)}" title="Criar um checklist para registrar a prova real do pacote no jogo">Abrir checklist deste pacote</button>`
      : "";
    if (!state.testRuns.length) {
      list.innerHTML = `${launch}<p class="empty-row">Nenhum teste registrado. O gate de 10 falas só passa com eventos reais e resultados corretos.</p>`;
      return;
    }
    list.innerHTML = `${launch}${state.testRuns.map((run) => {
      const gate = run.summary_json?.acceptance_gate;
      const statusLabel = { running: "Em andamento", passed: "Aprovado", incomplete: "Incompleto" }[run.status] || run.status;
      return `<article class="test-run"><span class="run-icon">▷</span><div><b>${escapeHtml(run.test_run_id)}</b><small>${new Date(run.started_at).toLocaleString()} · ${run.result_count}/${run.expected_count} registros</small>${gate ? `<small>Gate 10: ${gate.correct_starts}/10 corretas</small>` : ""}</div><span class="run-status ${escapeHtml(run.status)}" title="Estado calculado a partir dos eventos registrados">${escapeHtml(statusLabel)}</span>${run.status === "running" ? `<button class="button quiet" type="button" data-finish-test="${escapeHtml(run.test_run_id)}" title="Encerrar o checklist e calcular o resultado dos registros já coletados">Encerrar</button>` : ""}</article>`;
    }).join("")}`;
  }

  let detectTried = false;
  async function reload() {
    try {
      const [profileData, pluginsData, mapData, testsData] = await Promise.all([
        request("/api/integration/profile"), request("/api/integration/plugins"),
        request("/api/integration/mapping?limit=500&offset=0"), request("/api/integration/test-runs"),
      ]);
      state.profile = profileData.profile;
      state.plugins = pluginsData.plugins || [];
      state.mapping = mapData.items || [];
      state.offset = state.mapping.length;
      state.total = mapData.total || 0;
      state.mapped = mapData.mapped_count || 0;
      state.approved = mapData.approved_count || 0;
      state.autoEligible = mapData.auto_eligible_count || 0;
      state.autoAmbiguous = mapData.auto_ambiguous_count || 0;
      state.eligible = mapData.package_eligible_count ?? mapData.eligible_count ?? 0;
      state.testRuns = testsData.test_runs || [];
      setActivePluginSelect();
      fillProfile();
      if (!state.profile && !detectTried) { detectTried = true; void detectProfile(false); }
      void loadVoicePack();
      renderCatalog();
      renderMapping();
      renderTestRuns();
      updateCounts();
      renderPackage();
    } catch (error) { toast(error.message, true); }
  }

  function renderPackage(result = null) {
    const latest = result || state.profile?.latest_package;
    const box = $("#packageResult");
    if (!latest) {
      box.hidden = true;
      $("#packageHistory").innerHTML = "";
      return;
    }
    box.hidden = false;
    const ready = latest.status === "ready" || !latest.status;
    const url = new URL(latest.download_url || `/api/integration/packages/${encodeURIComponent(latest.package_id)}/download`, location.origin);
    url.searchParams.set("project_id", window.DUBSYNC_PROJECT?.project_id || "");
    box.innerHTML = `<div><b>Pacote ${escapeHtml(latest.version || latest.package_version || "")}</b><small>${escapeHtml(latest.entry_count ?? latest.mapped_count ?? 0)} falas · SHA-256 ${escapeHtml((latest.manifest_sha256 || "").slice(0, 16))}… ${ready ? "" : "· DESATUALIZADO"}</small></div>${ready ? `<a class="button outline" href="${escapeHtml(url.toString())}" download title="Baixar o ZIP do pacote runtime gerado">Baixar ZIP</a>` : ""}`;
    $("#packageHistory").innerHTML = `<span>Último pacote:</span> ${escapeHtml(latest.package_id)} · ${escapeHtml(latest.status || "gerado")}`;
    const deploymentLabels = { deployed: "copiado e ativado no jogo", plugin_not_installed: "plugin do jogo não instalado",
      game_folder_not_configured: "configure a pasta do jogo para instalação automática", deployment_failed: "falha ao copiar para o jogo",
      not_active: "pacote copiado, mas ainda não está ativo", not_deployed: "ainda não foi copiado para o jogo" };
    if (latest.deployment?.status) $("#packageHistory").textContent += ` · ${deploymentLabels[latest.deployment.status] || latest.deployment.status}`;
  }

  function setSubnav(name) {
    sessionStorage.setItem("dubsync.integration.subnav", name);
    const games = name === "games";
    $$(".switch-tab").forEach((tab) => {
      const active = tab.dataset.subnav === name;
      tab.classList.toggle("active", active);
      tab.setAttribute("aria-selected", String(active));
    });
    $("#gamesPanel").hidden = !games;
    $("#pluginsPanel").hidden = games;
    if (!games) renderCatalog();
  }

  function setGameTab(name) {
    sessionStorage.setItem("dubsync.integration.gameTab", name);
    $$(".game-tab").forEach((tab) => tab.classList.toggle("active", tab.dataset.gameTab === name));
    $$(".game-page").forEach((page) => {
      const active = page.dataset.gamePage === name;
      page.classList.toggle("active", active);
      page.hidden = !active;
    });
  }

  $$(".switch-tab").forEach((tab) => tab.addEventListener("click", () => setSubnav(tab.dataset.subnav)));
  $$(".game-tab").forEach((tab) => tab.addEventListener("click", () => setGameTab(tab.dataset.gameTab)));
  $$('[data-open-tab]').forEach((button) => button.addEventListener("click", () => setGameTab(button.dataset.openTab)));
  $("#managePluginsButton").addEventListener("click", () => setSubnav("plugins"));
  $("#backToGames").addEventListener("click", () => setSubnav("games"));
  $("#showAllPlugins").addEventListener("change", renderCatalog);
  $("#refreshWorkspace").addEventListener("click", reload);
  $("#gameSearch").addEventListener("input", (event) => {
    const query = event.target.value.trim().toLocaleLowerCase();
    $$(".game-entry").forEach((entry) => { entry.hidden = !entry.dataset.search.includes(query); });
    $("#gameSearchEmpty").hidden = !$$(".game-entry").length || $$(".game-entry").some((entry) => !entry.hidden);
  });
  $("#mappingSearch").addEventListener("input", renderMapping);
  $("#onlyApproved").addEventListener("change", renderMapping);
  $("#loadMoreMappings").addEventListener("click", () => loadMapping(false).catch((error) => toast(error.message, true)));

  $("#profileForm").addEventListener("submit", async (event) => {
    event.preventDefault();
    const form = new FormData(event.currentTarget);
    const body = Object.fromEntries(form.entries());
    body.bitrate_kbps = Number(body.bitrate_kbps);
    body.volume_percent = Number(body.volume_percent);
    body.mix_balance = Number($("#mixBalance").value);
    const message = $("#profileSaveMessage");
    message.textContent = "Salvando...";
    try {
      const result = await request("/api/integration/profile", { method: "PUT", body: JSON.stringify(body) });
      state.profile = result.profile;
      fillProfile(); setActivePluginSelect(); renderCatalog(); renderPackage(); renderTestRuns(); updateCounts();
      const volumeStatus = result.volume_runtime_status;
      message.textContent = volumeStatus === "applied"
        ? "Volume salvo no pacote ativo; vale para as próximas falas com a versão atualizada do plugin carregada."
        : "Volume salvo; será usado quando um pacote estiver ativo e a versão atualizada do plugin carregar.";
      toast("Perfil do jogo atualizado.");
    } catch (error) { message.textContent = error.message; toast(error.message, true); }
  });

  async function detectProfile(userRequested = true) {
    const button = $("#detectProfileButton"), form = $("#profileForm");
    button.disabled = true; button.textContent = "Detectando…";
    try {
      const result = await request("/api/integration/profile/detect");
      const fields = result.fields || {}, confidence = result.confidence || {};
      form.querySelectorAll(".needs-review").forEach((element) => element.classList.remove("needs-review"));
      let review = 0;
      for (const key of ["install_root", "executable_path", "engine", "platform", "build_version", "language", "audio_format"]) {
        const input = form.elements[key];
        if (!input) continue;
        if (fields[key]) input.value = fields[key];
        if (["review", "missing"].includes(confidence[key])) {
          input.classList.add("needs-review"); review++;
          input.dataset.reviewTitle = input.title;
          input.title = confidence[key] === "missing" ? "Não encontrei este valor automaticamente. Preencha ou use o botão ao lado." : "Valor sugerido automaticamente. Confira antes de salvar.";
        }
      }
      const banner = $("#detectBanner");
      banner.hidden = false;
      banner.classList.toggle("ok", Boolean(result.found) && !review);
      $("#detectTitle").textContent = !result.found ? "Não encontrei o jogo automaticamente."
        : review ? `Detectado. ${review} campo(s) em amarelo precisam da sua revisão.` : "Tudo detectado. Confira e clique em Salvar configuração.";
      $("#detectNotes").textContent = (result.notes || []).join("\n");
      $("#profileSaveMessage").textContent = "Os valores detectados ainda não foram salvos.";
      if (!userRequested && result.found && fields.install_root) {
        // First visit without a profile: register what was found right away.
        const body = Object.fromEntries(new FormData(form).entries());
        body.bitrate_kbps = Number(body.bitrate_kbps); body.volume_percent = Number(body.volume_percent);
        body.mix_balance = Number($("#mixBalance").value);
        const saved = await request("/api/integration/profile", { method: "PUT", body: JSON.stringify(body) });
        state.profile = saved.profile;
        fillProfile(); setActivePluginSelect(); renderCatalog(); renderPackage(); renderTestRuns(); updateCounts();
        $("#detectTitle").textContent = review ? `Dados detectados e salvos. Confira ${review} campo(s) em amarelo.` : "Dados detectados e salvos.";
        $("#profileSaveMessage").textContent = "Configuração salva automaticamente.";
      }
    } catch (error) { if (userRequested) toast(error.message, true); }
    finally { button.disabled = false; button.textContent = "✨ Detectar automaticamente"; }
  }
  $("#detectProfileButton").addEventListener("click", () => void detectProfile(true));
  $("#profileForm").addEventListener("input", (event) => {
    if (event.target.classList?.contains("needs-review")) {
      event.target.classList.remove("needs-review");
      if (event.target.dataset.reviewTitle !== undefined) event.target.title = event.target.dataset.reviewTitle;
    }
  });
  $("#profileForm").addEventListener("submit", () => { $("#detectBanner").hidden = true; }, true);

  const packButtons = ["#voicePackRestore", "#voicePackDownload", "#voicePackInstall", "#voicePackBuild"].map((id) => $(id));
  const packLabels = new Map(packButtons.map((button) => [button, button.textContent]));
  let packBusy = false;
  let packResult = null; // last finished action: { button, state: "done" | "failed", text }
  function setPackButton(button, state = "", text = packLabels.get(button)) {
    button.classList.remove("is-busy", "is-done", "is-failed");
    if (state) button.classList.add(`is-${state}`);
    button.setAttribute("aria-busy", String(state === "busy"));
    button.textContent = text;
  }
  async function loadVoicePack() {
    try { renderVoicePack(await request("/api/integration/voice-pack")); }
    catch (error) { $("#voicePackNote").textContent = error.message; }
  }
  function renderVoicePack(data) {
    const latest = data?.latest, installed = data?.installed;
    $("#voicePackLines").textContent = String(data?.approved_linked_lines ?? 0);
    $("#voicePackLatest").textContent = latest ? `${latest.lines} fala(s) · ${latest.files} arquivo(s) · ${new Date(latest.created_at).toLocaleString("pt-BR")}` : "Nenhum";
    $("#voicePackInstalled").textContent = installed ? `Dublagem instalada (${installed.files} arquivo(s))` : "Original";
    if (!packBusy) {
      packButtons.forEach((button) => setPackButton(button));
      // Installing is a lasting state: stay green while the game holds the newest pack.
      if (latest && installed && installed.pack_id === latest.pack_id && installed.files >= latest.files)
        setPackButton($("#voicePackInstall"), "done", "✓ Instalado no jogo");
      if (packResult) setPackButton(packResult.button, packResult.state, packResult.text);
      $("#voicePackBuild").disabled = false;
      $("#voicePackInstall").disabled = !latest;
      $("#voicePackDownload").disabled = !latest;
      $("#voicePackRestore").disabled = !installed;
    }
    $("#voicePackNote").textContent = !data?.approved_linked_lines
      ? "Aprove takes na Dublagem para gerar o pacote."
      : latest && installed && installed.pack_id !== latest.pack_id
        ? "Há um pacote mais novo que o instalado no jogo. Instale de novo para atualizar."
        : "";
  }
  async function voicePackAction(button, busy, finished, run) {
    if (packBusy) return;
    packBusy = true; packResult = null;
    packButtons.forEach((item) => { setPackButton(item); item.disabled = true; });
    setPackButton(button, "busy", busy);
    $("#voicePackMessage").textContent = busy;
    try {
      const { message, complete = true } = await run();
      packResult = complete ? { button, state: "done", text: finished } : { button, state: "failed", text: "! Incompleto" };
      $("#voicePackMessage").textContent = message; toast(message, !complete);
    } catch (error) {
      packResult = { button, state: "failed", text: "✕ Falhou, tentar de novo" };
      $("#voicePackMessage").textContent = error.message; toast(error.message, true);
    } finally {
      packBusy = false;
      setPackButton(button, packResult.state, packResult.text);
      packButtons.forEach((item) => { item.disabled = false; });
      await loadVoicePack();
    }
  }
  async function saveDownload(address, fallback) {
    const response = await fetch(address);
    if (!response.ok) throw new Error((await response.json().catch(() => null))?.detail?.message || `Falha HTTP ${response.status}`);
    const name = /filename="?([^";]+)"?/.exec(response.headers.get("content-disposition") || "")?.[1] || fallback;
    const url = URL.createObjectURL(await response.blob());
    const link = document.createElement("a");
    link.href = url; link.download = name; document.body.append(link); link.click(); link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 60000);
    return name;
  }
  packLabels.set($("#pluginManagerDownload"), $("#pluginManagerDownload").textContent);
  $("#pluginManagerDownload").addEventListener("click", async (event) => {
    const button = event.currentTarget;
    button.disabled = true;
    setPackButton(button, "busy", "Baixando…");
    try {
      const name = await saveDownload("/api/integration/plugin-manager/download", "DubSync-Plugins.exe");
      setPackButton(button, "done", "✓ Gerenciador baixado");
      toast(`${name} salvo na pasta de downloads.`);
    } catch (error) {
      setPackButton(button, "failed", "✕ Falhou, tentar de novo");
      toast(error.message, true);
    } finally { button.disabled = false; }
  });
  const packPost = (action) => request(`/api/integration/voice-pack/${action}`, { method: "POST" });
  $("#voicePackBuild").addEventListener("click", (event) => voicePackAction(event.currentTarget, "Gerando…", "✓ Pacote gerado", async () => {
    const result = await packPost("build");
    return { message: `Pacote gerado: ${result.lines} fala(s) em ${result.files} arquivo(s).`
      + (result.not_separated?.length ? ` Sem separar a voz (música e efeitos também abaixam): ${result.not_separated.join(", ")}.` : "")
      + (result.approximate?.length ? ` Separação aproximada da voz: ${result.approximate.join(", ")}.` : "") };
  }));
  $("#voicePackInstall").addEventListener("click", (event) => {
    if (!confirm("Instalar a dublagem na pasta do jogo? Os arquivos originais serão guardados em _DubSync_originais e podem ser restaurados a qualquer momento.")) return;
    voicePackAction(event.currentTarget, "Instalando…", "✓ Instalado no jogo", async () => {
      const result = await packPost("install");
      const skipped = result.skipped || [];
      return { complete: !skipped.length, message: `Dublagem instalada em ${result.installed} arquivo(s).`
        + (skipped.length ? ` Pulados: ${skipped.join("; ")}.` : "") + (result.installed ? " Feche e abra o jogo para ouvir." : "") };
    });
  });
  $("#voicePackRestore").addEventListener("click", (event) => {
    if (!confirm("Devolver os arquivos de voz originais ao jogo?")) return;
    voicePackAction(event.currentTarget, "Restaurando…", "✓ Originais restaurados", async () => {
      const result = await packPost("restore");
      return { message: `${result.restored} arquivo(s) original(is) restaurado(s).` };
    });
  });
  $("#voicePackDownload").addEventListener("click", (event) => voicePackAction(event.currentTarget, "Baixando…", "✓ ZIP baixado", async () => {
    const name = await saveDownload("/api/integration/voice-pack/download", "pacote-de-vozes.zip");
    return { message: `ZIP baixado: ${name}` };
  }));

  function updateMixLabel() {
    const balance = Number($("#mixBalance").value), auto = $("#mixAuto").checked;
    $("#mixMode").value = auto ? "auto" : "manual";
    $("#mixBalance").disabled = auto;
    $("#mixValue").value = auto ? "Automático"
      : balance <= 0 ? "Só original" : balance >= 100 ? "Só dublagem"
      : `Original ${100 - balance}% · Dublagem ${balance}%`;
  }
  $("#mixBalance").addEventListener("input", updateMixLabel);
  $("#mixAuto").addEventListener("change", updateMixLabel);

  $("#dubSyncVolume").addEventListener("input", (event) => {
    $("#dubSyncVolumeValue").value = `${event.currentTarget.value}%`;
  });

  $("#activePluginSelect").addEventListener("change", async (event) => {
    if (!event.target.value) {
      try {
        const result = await request("/api/integration/bindings", { method: "DELETE" });
        state.profile = result.profile;
        setActivePluginSelect(); fillProfile(); renderCatalog(); renderPackage(); renderTestRuns(); updateCounts();
        toast("Vínculo do plugin removido. Pacotes anteriores ficaram desatualizados.");
      } catch (error) { toast(error.message, true); setActivePluginSelect(); }
      return;
    }
    if (!state.profile) { toast("Salve a configuração do jogo antes de vincular um plugin.", true); event.target.value = ""; return; }
    await bindPlugin(event.target.value);
  });

  async function bindPlugin(pluginRecordId) {
    try {
      const result = await request("/api/integration/bindings", { method: "POST", body: JSON.stringify({ plugin_record_id: pluginRecordId }) });
      state.profile = result.profile;
      setActivePluginSelect(); fillProfile(); renderCatalog(); renderPackage(); renderTestRuns(); updateCounts();
      toast("Plugin vinculado ao perfil do jogo. O hook runtime ainda precisa ser validado.");
    } catch (error) { toast(error.message, true); setActivePluginSelect(); }
  }

  $("#pluginCatalog").addEventListener("click", (event) => {
    const button = event.target.closest("[data-bind-plugin]");
    if (button && !button.disabled) bindPlugin(button.dataset.bindPlugin);
  });

  $$('[data-pick-path]').forEach((button) => button.addEventListener("click", async () => {
    const target = document.getElementById(button.dataset.target);
    button.disabled = true;
    try {
      const selected = await request("/api/local-picker", { method: "POST", body: JSON.stringify({
        kind: button.dataset.pickPath,
        initial_path: target.value.trim() || (button.dataset.pickPath === "directory" ? $("#gameExecutablePath").value.trim() : ""),
      }) });
      if (selected.path) {
        target.value = selected.path;
        target.dispatchEvent(new Event("input", { bubbles: true }));
        if (button.dataset.pickPath === "executable" && !$("#gameInstallRoot").value.trim()) {
          $("#gameInstallRoot").value = selected.path.replace(/[\\/][^\\/]+$/, "");
        }
        $("#profileSaveMessage").textContent = "Caminho selecionado. Salve a configuração para aplicar.";
      }
    } catch (error) { toast(error.message, true); }
    finally { button.disabled = false; }
  }));

  $("#importPluginManifestButton").addEventListener("click", () => $("#pluginManifestFile").click());
  $("#pluginManifestFile").addEventListener("change", async (event) => {
    const file = event.target.files?.[0];
    if (!file) return;
    try {
      if (file.size > 1024 * 1024) throw new Error("O manifesto JSON deve ter até 1 MB.");
      const manifest = JSON.parse(await file.text());
      $("#pluginManifestInput").value = JSON.stringify(manifest, null, 2);
      $("#pluginManifestFileName").textContent = file.name;
      $("#pluginRegisterMessage").textContent = "Arquivo carregado. Confira e registre o manifesto.";
    } catch (error) { toast(error instanceof SyntaxError ? "O arquivo selecionado não contém JSON válido." : error.message, true); }
    event.target.value = "";
  });

  $("#registerPluginButton").addEventListener("click", async () => {
    const message = $("#pluginRegisterMessage");
    try {
      const manifest = JSON.parse($("#pluginManifestInput").value);
      await request("/api/integration/plugins/register", { method: "POST", body: JSON.stringify({ manifest }) });
      message.textContent = "Manifesto registrado como não verificado.";
      toast("Metadados do plugin registrados; nenhum código foi instalado ou executado.");
      await reload();
    } catch (error) {
      message.textContent = error instanceof SyntaxError ? "JSON inválido." : error.message;
      toast(message.textContent, true);
    }
  });

  $("#mappingBody").addEventListener("click", async (event) => {
    const clear = event.target.closest(".clear-mapping");
    if (clear) {
      const row = clear.closest("tr[data-occurrence]");
      clear.disabled = true;
      try {
        await request(`/api/integration/mapping/${encodeURIComponent(row.dataset.occurrence)}`, { method: "DELETE" });
        toast("Gatilho removido; o pacote anterior foi desatualizado.");
        await reload();
      } catch (error) { toast(error.message, true); }
      finally { clear.disabled = false; }
      return;
    }
    const button = event.target.closest(".save-mapping");
    if (!button) return;
    const row = button.closest("tr[data-occurrence]");
    const triggerId = $(".trigger-id", row).value.trim();
    if (!triggerId) { toast("Informe o ID real observado no jogo.", true); return; }
    button.disabled = true;
    try {
      await request(`/api/integration/mapping/${encodeURIComponent(row.dataset.occurrence)}`, {
        method: "PUT", body: JSON.stringify({ runtime_trigger_type: $(".trigger-type", row).value, runtime_trigger_id: triggerId }),
      });
      toast("Gatilho salvo nesta ocorrência.");
      await reload();
    } catch (error) { toast(error.message, true); }
    finally { button.disabled = false; }
  });

  $("#buildPackageButton").addEventListener("click", async () => {
    const button = $("#buildPackageButton");
    const message = $("#packageMessage");
    button.disabled = true;
    message.textContent = "Preparando pacote...";
    try {
      const result = await request("/api/integration/packages", { method: "POST", body: JSON.stringify({ version: $("#packageVersion").value.trim() }) });
      renderPackage(result);
      const deployed = result.deployment?.status === "deployed";
      message.textContent = deployed ? "Pacote gerado, copiado e ativado no jogo." : "Pacote gerado; instalação automática no jogo ainda está pendente.";
      toast(deployed ? "Takes aprovados instalados no REPLACED. O plugin fará a correspondência automática pelo texto." : "Pacote gerado, mas a cópia para o jogo não foi confirmada.", !deployed);
      await reload();
    } catch (error) { message.textContent = error.message; toast(error.message, true); }
    finally { button.disabled = false; }
  });

  $("#testRunsList").addEventListener("click", async (event) => {
    const finish = event.target.closest("[data-finish-test]");
    if (finish) {
      finish.disabled = true;
      try {
        await request(`/api/integration/test-runs/${encodeURIComponent(finish.dataset.finishTest)}/finish`, { method: "POST" });
        const result = await request("/api/integration/test-runs");
        state.testRuns = result.test_runs || [];
        renderTestRuns();
        toast("Checklist encerrado; o resultado reflete somente os eventos registrados.");
      } catch (error) { toast(error.message, true); finish.disabled = false; }
      return;
    }
    const button = event.target.closest("[data-start-test]");
    if (!button) return;
    try {
      const run = await request("/api/integration/test-runs", { method: "POST", body: JSON.stringify({ package_id: button.dataset.startTest }) });
      state.testRuns.unshift(run); renderTestRuns();
      toast(`Checklist aberto: ${run.expected_count} fala(s) no pacote. Isso ainda não registra reprodução real.`);
    } catch (error) { toast(error.message, true); }
  });

  setSubnav(sessionStorage.getItem("dubsync.integration.subnav") === "plugins" ? "plugins" : "games");
  const rememberedTab = sessionStorage.getItem("dubsync.integration.gameTab");
  setGameTab(["overview", "config", "tests", "publication"].includes(rememberedTab) ? rememberedTab : "overview");
  reload();
})();
