let settingsState = null;
let calibrationDraft = null;
let navBeforeSettings = null;
const FONT_SIZE_FIELDS = {
  title: "fontSizeTitle", panel_title: "fontSizePanelTitle", subtitle: "fontSizeSubtitle",
  body: "fontSizeBody", field: "fontSizeField", button: "fontSizeButton",
  description: "fontSizeDescription", data: "fontSizeData", metadata: "fontSizeMetadata",
  monospace: "fontSizeMonospace", icon: "fontSizeIcon",
};
const FONT_SIZE_DEFAULT_FALLBACK = {
  title: 31, panel_title: 15, subtitle: 13, body: 12, field: 11, button: 11,
  description: 10, data: 11, metadata: 10, monospace: 10, icon: 16,
};
const BORDER_COLOR_FALLBACK = "#26364d";

function validBorderColor(value) {
  const color = String(value || "").trim();
  return /^#[0-9a-f]{6}$/i.test(color) ? color.toLowerCase() : null;
}

function currentBorderColor() {
  return validBorderColor($("#cfgBorderColor").value)
    || validBorderColor($("#cfgBorderColorPicker").value)
    || BORDER_COLOR_FALLBACK;
}

function fontSizeDefaults() {
  return settingsState?.font_size_defaults || FONT_SIZE_DEFAULT_FALLBACK;
}

function fontSizesFromForm() {
  return Object.fromEntries(Object.entries(FONT_SIZE_FIELDS).map(([role, id]) => [role, Number($(`#${id}`).value)]));
}

function fontSizesEqual(left = {}, right = {}) {
  return Object.keys(FONT_SIZE_FIELDS).every((role) => Math.abs(Number(left[role]) - Number(right[role])) < 0.01);
}

function applyFontSizesToForm(fontSizes = {}) {
  const defaults = fontSizeDefaults();
  Object.entries(FONT_SIZE_FIELDS).forEach(([role, id]) => {
    $(`#${id}`).value = String(fontSizes[role] ?? defaults[role] ?? FONT_SIZE_DEFAULT_FALLBACK[role]);
  });
  applyAppearanceSettings({
    border_width: $("#cfgBorderWidth").value,
    border_color: currentBorderColor(),
    font_sizes: fontSizesFromForm(),
  });
}

function renderFontProfileOptions(appearance = {}) {
  const select = $("#fontProfileSelect");
  const profiles = Array.isArray(appearance.font_profiles) ? appearance.font_profiles : [];
  const current = fontSizesFromForm();
  const matchingProfile = profiles.find((profile) => fontSizesEqual(current, profile.font_sizes));
  const preferredId = appearance.font_profile_id;
  const preferredProfile = profiles.find((profile) => profile.id === preferredId);
  const preferredMatches = preferredId === "default"
    ? fontSizesEqual(current, fontSizeDefaults())
    : preferredId === "custom"
      ? true
      : Boolean(preferredProfile && fontSizesEqual(current, preferredProfile.font_sizes));
  const selected = preferredMatches
    ? (preferredId === "default" ? "__default__" : preferredId === "custom" ? "__current__" : preferredId)
    : matchingProfile?.id || (fontSizesEqual(current, fontSizeDefaults()) ? "__default__" : "__current__");
  select.replaceChildren();
  const addOption = (value, label) => {
    const option = document.createElement("option");
    option.value = value;
    option.textContent = label;
    select.append(option);
  };
  addOption("__current__", "Configuração atual");
  addOption("__default__", "Padrão do DubSync");
  profiles.forEach((profile) => addOption(profile.id, profile.name));
  select.value = selected;
  $("#fontProfileName").value = matchingProfile?.name || "";
  syncFontProfileActions();
}

function syncFontProfileActions() {
  const selected = $("#fontProfileSelect").value;
  const isSavedProfile = (settingsState?.appearance?.font_profiles || []).some((profile) => profile.id === selected);
  $("#fontProfileUpdate").disabled = !isSavedProfile;
  $("#fontProfileDelete").disabled = !isSavedProfile;
}

function onFontProfileSelected() {
  const selected = $("#fontProfileSelect").value;
  if (selected === "__default__") {
    applyFontSizesToForm(fontSizeDefaults());
    $("#fontProfileName").value = "";
  } else if (selected === "__current__") {
    $("#fontProfileName").value = "";
  } else {
    const profile = (settingsState?.appearance?.font_profiles || []).find((item) => item.id === selected);
    if (profile) {
      applyFontSizesToForm(profile.font_sizes);
      $("#fontProfileName").value = profile.name;
    }
  }
  syncFontProfileActions();
}

function profileNameIsAvailable(name, exceptId = null) {
  const normalized = name.trim().toLocaleLowerCase("pt-BR");
  return !(settingsState?.appearance?.font_profiles || []).some((profile) =>
    profile.id !== exceptId && profile.name.trim().toLocaleLowerCase("pt-BR") === normalized);
}

function createFontProfileId() {
  if (window.crypto?.randomUUID) return `font-${window.crypto.randomUUID()}`;
  return `font-${Date.now()}-${Math.random().toString(36).slice(2, 10)}`;
}

function selectedFontProfileIdForSave() {
  const selected = $("#fontProfileSelect").value;
  const current = fontSizesFromForm();
  if (selected === "__default__") return fontSizesEqual(current, fontSizeDefaults()) ? "default" : "custom";
  if (selected === "__current__") return "custom";
  const profile = (settingsState?.appearance?.font_profiles || []).find((item) => item.id === selected);
  return profile && fontSizesEqual(current, profile.font_sizes) ? selected : "custom";
}

async function persistFontProfileConfiguration(profiles, selectedProfileId) {
  if (!settingsState) throw new Error("As configurações ainda não foram carregadas.");
  const settings = JSON.parse(JSON.stringify(settingsState));
  delete settings.openai;
  delete settings.font_size_defaults;
  settings.appearance = {
    ...(settings.appearance || {}),
    font_sizes: fontSizesFromForm(),
    font_profiles: profiles,
    font_profile_id: selectedProfileId,
  };
  const result = await api("/api/settings", {
    method: "PUT",
    body: JSON.stringify({ settings }),
  });
  settingsState = result;
  renderFontProfileOptions(result.appearance || {});
  const selectedValue = selectedProfileId === "default" ? "__default__"
    : selectedProfileId === "custom" ? "__current__" : selectedProfileId;
  if ([...$("#fontProfileSelect").options].some((option) => option.value === selectedValue)) {
    $("#fontProfileSelect").value = selectedValue;
  }
  const profile = (result.appearance?.font_profiles || []).find((item) => item.id === selectedProfileId);
  $("#fontProfileName").value = profile?.name || "";
  syncFontProfileActions();
  return result;
}

async function saveFontProfileAsNew() {
  const name = $("#fontProfileName").value.trim();
  const profiles = settingsState?.appearance?.font_profiles || [];
  if (!name) {
    toast("Digite um nome para o perfil de tipografia.", true);
    $("#fontProfileName").focus();
    return;
  }
  if (profiles.length >= 20) {
    toast("O limite de 20 perfis de tipografia foi atingido.", true);
    return;
  }
  if (!profileNameIsAvailable(name)) {
    toast("Já existe um perfil com esse nome. Selecione-o para atualizar.", true);
    return;
  }
  const profile = { id: createFontProfileId(), name: name.slice(0, 40), font_sizes: fontSizesFromForm() };
  try {
    await persistFontProfileConfiguration([...profiles, profile], profile.id);
    $("#settingsStatus").textContent = `Perfil “${profile.name}” salvo.`;
    toast(`Perfil “${profile.name}” salvo e aplicado.`);
  } catch (error) {
    $("#settingsStatus").textContent = `Não foi possível salvar o perfil: ${error.message}`;
    toast("Não foi possível salvar o perfil.", true);
  }
}

async function updateSelectedFontProfile() {
  const selected = $("#fontProfileSelect").value;
  const current = (settingsState?.appearance?.font_profiles || []).find((profile) => profile.id === selected);
  const name = $("#fontProfileName").value.trim();
  if (!current) return;
  if (!name) {
    toast("Digite um nome para o perfil.", true);
    $("#fontProfileName").focus();
    return;
  }
  if (!profileNameIsAvailable(name, selected)) {
    toast("Já existe outro perfil com esse nome.", true);
    return;
  }
  const profiles = settingsState.appearance.font_profiles.map((profile) => profile.id === selected
    ? { ...profile, name: name.slice(0, 40), font_sizes: fontSizesFromForm() }
    : profile);
  try {
    await persistFontProfileConfiguration(profiles, selected);
    $("#settingsStatus").textContent = `Perfil “${name}” atualizado.`;
    toast(`Perfil “${name}” atualizado.`);
  } catch (error) {
    $("#settingsStatus").textContent = `Não foi possível atualizar o perfil: ${error.message}`;
    toast("Não foi possível atualizar o perfil.", true);
  }
}

async function deleteSelectedFontProfile() {
  const selected = $("#fontProfileSelect").value;
  const current = (settingsState?.appearance?.font_profiles || []).find((profile) => profile.id === selected);
  if (!current || !window.confirm(`Excluir o perfil de tipografia “${current.name}”?`)) return;
  const profiles = settingsState.appearance.font_profiles.filter((profile) => profile.id !== selected);
  try {
    await persistFontProfileConfiguration(profiles, "custom");
    $("#settingsStatus").textContent = `Perfil “${current.name}” excluído.`;
    toast(`Perfil “${current.name}” excluído.`);
  } catch (error) {
    $("#settingsStatus").textContent = `Não foi possível excluir o perfil: ${error.message}`;
    toast("Não foi possível excluir o perfil.", true);
  }
}

function restoreDefaultFontSizes() {
  applyFontSizesToForm(fontSizeDefaults());
  $("#fontProfileSelect").value = "__default__";
  $("#fontProfileName").value = "";
  syncFontProfileActions();
  $("#settingsStatus").textContent = "Padrão aplicado; clique em “Salvar configurações” para manter essa alteração.";
}

function renderOpenAiTestResult(result, saved = true) {
  const target = $("#openaiTestResult");
  if (!target) return;
  if (!result?.tested_at) {
    target.className = "openai-test-result";
    target.textContent = "Teste ainda não realizado.";
    return;
  }
  const ok = result.ok === true;
  const testedAt = new Date(result.tested_at);
  const date = Number.isNaN(testedAt.getTime()) ? result.tested_at : testedAt.toLocaleString("pt-BR");
  const model = result.selected_model || "modelo selecionado";
  target.className = `openai-test-result ${ok ? "good" : "error"}`;
  target.textContent = `${ok ? "✓ Teste aprovado" : "✕ Teste com erro"} · ${model} · ${date} — ${result.message || ""}${saved ? "" : " (resultado não salvo no serviço)"}`;
}

function settingsFormValue() {
  const modelSelect = $("#cfgOpenAiModel");
  const calibrationModel = modelSelect.value === "__custom__"
    ? $("#cfgOpenAiModelCustom").value.trim()
    : modelSelect.value;
  if (!calibrationModel) throw new Error("Informe o identificador do modelo com visão.");
  return {
    detection: {
      analysis_fps: Number($("#cfgAnalysisFps").value),
      periodic_ocr_seconds: Number($("#cfgPeriodicOcr").value),
      change_threshold: Number($("#cfgChangeThreshold").value),
      changed_pixel_fraction: Number($("#cfgChangedPixels").value) / 100,
      stable_observations: Number($("#cfgStable").value),
      absence_observations: Number($("#cfgAbsence").value),
    },
    preprocess: {
      mode: $("#cfgPreMode").value,
      contrast: Number($("#cfgContrast").value),
      brightness: Number($("#cfgBrightness").value),
      clahe: $("#cfgClahe").checked,
      threshold: $("#cfgThreshold").value,
      threshold_value: Number($("#cfgThresholdValue").value),
      morphology: Number($("#cfgMorphology").value),
      fallback_confidence: Number($("#cfgFallbackConfidence").value),
      smart_upscale: $("#cfgUpscale").checked,
      smart_sharpen: $("#cfgSharpen").checked,
    },
    ocr: {
      min_confidence: Number($("#cfgMinConfidence").value),
      detection_side_limit: Number($("#cfgDetectionSide").value),
      strip_trailing_hud_artifacts: $("#cfgStripHudSuffix").checked,
    },
    calibration: {
      model: calibrationModel,
      duration_seconds: Number($("#cfgSampleDuration").value),
      sample_count: Number($("#cfgSampleCount").value),
    },
    review: {
      show_split_preview: $("#cfgSplitPreview").checked,
      permanent_discard: $("#cfgPermanentDiscard").checked,
      confirm_dialogue_removal: $("#cfgConfirmDialogueRemoval").checked,
    },
    dubbing: {
      base_url: $("#cfgDubbingBaseUrl").value,
      timeout_seconds: Number($("#cfgDubbingTimeout").value),
      auto_start_docker: $("#cfgDubbingAutoStart").checked,
    },
    appearance: {
      border_width: Number($("#cfgBorderWidth").value),
      border_color: currentBorderColor(),
      font_sizes: fontSizesFromForm(),
      font_profiles: settingsState?.appearance?.font_profiles || [],
      font_profile_id: selectedFontProfileIdForSave(),
    },
    shortcuts: {
      bindings: shortcutBindings,
      steps: shortcutSteps,
    },
  };
}

function applyAppearanceSettings(appearance = {}) {
  const width = Math.max(.5, Math.min(4, Number(appearance.border_width) || 1));
  const color = validBorderColor(appearance.border_color) || BORDER_COLOR_FALLBACK;
  document.documentElement.style.setProperty("--ui-border-width", `${width}px`);
  document.documentElement.style.setProperty("--ui-border-color", color);
  window.applyDubSyncFontSizes?.(appearance.font_sizes || {});
}

function fillSettingsForm(data) {
  const value = data || {};
  const detection = value.detection || {}, preprocess = value.preprocess || {};
  const ocr = value.ocr || {}, calibration = value.calibration || {}, review = value.review || {}, dubbing = value.dubbing || {};
  const appearance = value.appearance || {};
  $("#cfgAnalysisFps").value = detection.analysis_fps ?? 8;
  $("#cfgPeriodicOcr").value = detection.periodic_ocr_seconds ?? 1.25;
  $("#cfgChangeThreshold").value = detection.change_threshold ?? 2.4;
  $("#cfgChangedPixels").value = ((detection.changed_pixel_fraction ?? .006) * 100).toFixed(2);
  $("#cfgStable").value = detection.stable_observations ?? 3;
  $("#cfgAbsence").value = detection.absence_observations ?? 2;
  $("#cfgPreMode").value = preprocess.mode ?? "balanced";
  $("#cfgContrast").value = preprocess.contrast ?? 1.15;
  $("#cfgBrightness").value = preprocess.brightness ?? 0;
  $("#cfgClahe").checked = preprocess.clahe ?? true;
  $("#cfgThreshold").value = preprocess.threshold ?? "otsu";
  $("#cfgThresholdValue").value = preprocess.threshold_value ?? 180;
  $("#cfgMorphology").value = preprocess.morphology ?? 1;
  $("#cfgFallbackConfidence").value = preprocess.fallback_confidence ?? .78;
  $("#cfgUpscale").checked = preprocess.smart_upscale ?? true;
  $("#cfgSharpen").checked = preprocess.smart_sharpen ?? false;
  $("#cfgMinConfidence").value = ocr.min_confidence ?? .30;
  $("#cfgDetectionSide").value = ocr.detection_side_limit ?? 1280;
  $("#cfgStripHudSuffix").checked = ocr.strip_trailing_hud_artifacts ?? false;
  const calibrationModel = calibration.model ?? "gpt-5.4-mini";
  const knownModels = [...$("#cfgOpenAiModel").options].some((option) => option.value === calibrationModel);
  $("#cfgOpenAiModel").value = knownModels ? calibrationModel : "__custom__";
  $("#cfgOpenAiModelCustom").value = knownModels ? "" : calibrationModel;
  $("#cfgOpenAiModelCustom").hidden = knownModels;
  $("#cfgSampleDuration").value = calibration.duration_seconds ?? 10;
  $("#cfgSampleCount").value = calibration.sample_count ?? 6;
  $("#cfgSplitPreview").checked = review.show_split_preview ?? true;
  $("#cfgPermanentDiscard").checked = review.permanent_discard ?? false;
  $("#cfgConfirmDialogueRemoval").checked = review.confirm_dialogue_removal ?? true;
  window.setPermanentDiscardEnabled?.(review.permanent_discard ?? false, review.confirm_dialogue_removal ?? true);
  $("#cfgDubbingBaseUrl").value = dubbing.base_url ?? "http://127.0.0.1:8015";
  $("#cfgDubbingTimeout").value = dubbing.timeout_seconds ?? 600;
  $("#cfgDubbingAutoStart").checked = dubbing.auto_start_docker ?? false;
  $("#cfgBorderWidth").value = appearance.border_width ?? 1;
  const borderColor = validBorderColor(appearance.border_color) || BORDER_COLOR_FALLBACK;
  $("#cfgBorderColor").value = borderColor;
  $("#cfgBorderColorPicker").value = borderColor;
  Object.entries(FONT_SIZE_FIELDS).forEach(([role, id]) => {
    $(`#${id}`).value = String(appearance.font_sizes?.[role] ?? window.getDubSyncFontSize?.(role) ?? 10);
  });
  applyAppearanceSettings(appearance);
  renderFontProfileOptions(appearance);
  showSplitPreview = $("#cfgSplitPreview").checked;
  const openai = value.openai || {};
  applyRemoteShortcutSettings(value.shortcuts);
  renderShortcutSettings();
  $("#openaiKeyStatus").textContent = openai.configured
    ? `Chave configurada em ${openai.env_file || ".env.local"}; início e final visíveis, restante mascarado.`
    : `Chave não encontrada. Defina OPENAI_API_KEY em ${openai.env_file || ".env.local"}.`;
  $("#openaiKeyStatus").classList.toggle("good", Boolean(openai.configured));
  const keyInput = $("#openaiApiKey");
  if (openai.configured) {
    keyInput.type = "text";
    keyInput.readOnly = true;
    keyInput.value = openai.key_hint || "sk-...";
  } else {
    if (keyInput.readOnly) keyInput.value = "";
    keyInput.type = "password";
    keyInput.readOnly = false;
  }
  $("#saveOpenAiKey").hidden = Boolean(openai.configured);
  $("#editOpenAiKey").hidden = !openai.configured;
  $("#removeOpenAiKey").hidden = !openai.configured;
  $("#runCalibration").disabled = !openai.configured || !$("#calibrationConsent").checked;
  renderOpenAiTestResult(openai.last_test);
}

async function openSettingsDialog() {
  const dialog = $("#settingsDialog");
  navBeforeSettings = document.querySelector(".nav-item.active");
  $$(".nav-item").forEach((item) => item.classList.toggle("active", item.hasAttribute("data-settings-open")));
  if (!dialog.open) dialog.showModal();
  $("#settingsStatus").textContent = "Carregando configurações locais…";
  try {
    settingsState = await api("/api/settings");
    fillSettingsForm(settingsState);
    renderShortcutSettings();
    $("#settingsStatus").textContent = "Configurações lidas do armazenamento local.";
  } catch (error) {
    $("#settingsStatus").textContent = `Não foi possível carregar as configurações: ${error.message}`;
    toast(`Não foi possível carregar as configurações: ${error.message}`, true);
  }
}

async function persistSettings(appearanceOverrides = {}) {
  const settings = settingsFormValue();
  settings.appearance = { ...settings.appearance, ...appearanceOverrides };
  const result = await api("/api/settings", {
    method: "PUT",
    body: JSON.stringify({ settings }),
  });
  settingsState = result;
  fillSettingsForm(result);
  $("#settingsStatus").textContent = "Salvo localmente. A aparência dos cards foi aplicada em todas as telas.";
  return result;
}

function renderCalibrationResult(result) {
  const box = $("#calibrationResults");
  box.replaceChildren();
  const summary = document.createElement("div");
  const current = result.similarity?.current;
  const suggested = result.similarity?.suggested;
  summary.innerHTML = "";
  const headline = document.createElement("b");
  headline.textContent = `${result.sample_count} frames · ${result.duration_seconds}s · ${result.model}`;
  box.append(headline);
  const reviewed = result.reviewed_accuracy;
  if (Number(reviewed?.total) > 0) {
    summary.textContent = `Acerto exato da IA em frames com falas aceitas/corrigidas: ${reviewed.exact_percent}% (${reviewed.correct}/${reviewed.total}; comparação normalizada, sem pontuação). Similaridade textual média: ${reviewed.similarity_percent}%.`;
    box.append(summary);
  } else if (current != null || suggested != null) {
    const estimate = result.estimated_agreement_percent ?? suggested ?? current;
    summary.textContent = `Não há falas revisadas neste trecho para medir o acerto da IA. Aderência estimada do OCR: ${estimate ?? "—"}% · atual: ${current ?? "—"}% · com a sugestão: ${suggested ?? "—"}%. Essa comparação não substitui uma validação humana.`;
    box.append(summary);
  } else {
    const noScore = document.createElement("p");
    noScore.textContent = "A IA analisou os frames, mas não houve texto legível suficiente para calcular um percentual de concordância.";
    box.append(noScore);
  }
  if (result.suggested_region) {
    const roi = result.suggested_region;
    const region = document.createElement("div");
    region.textContent = `ROI sugerida: x ${Number(roi.x).toFixed(3)}, y ${Number(roi.y).toFixed(3)}, largura ${Number(roi.width).toFixed(3)}, altura ${Number(roi.height).toFixed(3)}.`;
    box.append(region);
  }
  if (result.notes) {
    const notes = document.createElement("p");
    notes.textContent = result.notes;
    box.append(notes);
  }
  const list = document.createElement("ul");
  for (const sample of result.samples || []) {
    const row = document.createElement("li");
    row.textContent = `${timecode(sample.source_time, true)} · ${sample.has_dialogue ? "diálogo provável" : "sem diálogo"}${sample.text ? ` · ${sample.text}` : ""}`;
    list.append(row);
  }
  box.append(list);
}

function setCalibrationProgress(percent, stage, state = "running") {
  const panel = $("#calibrationProgress");
  const fill = $("#calibrationProgressFill");
  const track = $("#calibrationProgressTrack");
  panel.hidden = false;
  panel.dataset.state = state;
  $("#calibrationProgressLabel").textContent = `${Math.max(0, Math.min(100, percent))}% · ${stage || "Analisando…"}`;
  fill.style.width = `${Math.max(0, Math.min(100, percent))}%`;
  track.setAttribute("aria-valuenow", String(Math.max(0, Math.min(100, percent))));
}

const calibrationDelay = (milliseconds) => new Promise((resolve) => window.setTimeout(resolve, milliseconds));

async function runOpenAiCalibration() {
  if (!$("#calibrationConsent").checked) return toast("Marque o consentimento para enviar as imagens desta amostra.", true);
  const sessionId = $("#sessionFilter").value || activeSessionId;
  const session = sessions.find((item) => item.session_id === sessionId) || currentSession;
  if (!session) return toast("Carregue uma sessão de vídeo antes da calibração.", true);
  const player = $("#videoPlayer");
  const length = Number($("#cfgSampleDuration").value) || 10;
  const rangeEnd = Number(session.source_start) + Number(session.requested_duration);
  const fromPlayer = !player.classList.contains("hidden") && Number.isFinite(player.currentTime)
    ? player.currentTime : Number(session.source_start);
  const startTime = Math.max(Number(session.source_start), Math.min(fromPlayer, rangeEnd - length));
  const button = $("#runCalibration"), resultBox = $("#calibrationResults");
  button.disabled = true;
  $("#applyCalibration").disabled = true;
  setCalibrationProgress(0, "Salvando configurações e preparando a amostra…");
  resultBox.textContent = "A calibração está em andamento. O painel acima indica o que está sendo analisado.";
  try {
    await persistSettings();
    const queued = await api("/api/settings/calibrate", {
      method: "POST",
      body: JSON.stringify({
        session_id: session.session_id,
        consent_to_send_frames: true,
        start_time: startTime,
        duration_seconds: length,
        sample_count: Number($("#cfgSampleCount").value) || 6,
      }),
    });
    let status = queued;
    while (status.status === "queued" || status.status === "running") {
      setCalibrationProgress(status.progress_percent || 0, status.stage || "Aguardando…");
      await calibrationDelay(450);
      status = await api(`/api/settings/calibrate/${encodeURIComponent(queued.job_id)}`);
    }
    if (status.status !== "completed" || !status.result) {
      throw new Error(status.error || status.stage || "A análise não foi concluída.");
    }
    setCalibrationProgress(100, status.stage || "Calibração concluída.", "completed");
    calibrationDraft = status.result;
    renderCalibrationResult(calibrationDraft);
    $("#applyCalibration").disabled = false;
    $("#settingsStatus").textContent = "Sugestão pronta; nada foi aplicado automaticamente.";
  } catch (error) {
    setCalibrationProgress(0, `Falha: ${error.message}`, "error");
    resultBox.textContent = `Falha na calibração: ${error.message}`;
  } finally {
    button.disabled = !settingsState?.openai?.configured || !$("#calibrationConsent").checked;
  }
}

async function applyCalibrationDraft() {
  if (!calibrationDraft) return;
  const sessionId = $("#sessionFilter").value || activeSessionId;
  const button = $("#applyCalibration");
  button.disabled = true;
  try {
    const result = await api("/api/settings/calibration/apply", {
      method: "POST",
      body: JSON.stringify({
        session_id: sessionId,
        settings: calibrationDraft.suggested_settings,
        region: calibrationDraft.suggested_region,
      }),
    });
    settingsState = result.settings;
    fillSettingsForm(settingsState);
    if (Array.isArray(result.regions) && result.regions.length) {
      regions = result.regions.map((region, index) => ({
        ...region,
        color: region.color || ["#e43c46", "#24a4ee", "#dd9d2e", "#b26be5"][index % 4],
        enabled: region.enabled !== false,
      }));
      updateRoiList();
      if (preview) drawPreview();
    }
    $("#settingsStatus").textContent = "Sugestão salva. A ROI e os parâmetros já aparecem nas configurações locais.";
    toast("Configuração de OCR e ROI atualizadas para a próxima análise.");
  } catch (error) {
    toast(`Não foi possível aplicar a sugestão: ${error.message}`, true);
  } finally {
    button.disabled = false;
  }
}

async function refreshOpenAiStatus() {
  try {
    settingsState = await api("/api/settings");
    fillSettingsForm(settingsState);
  } catch (error) {
    $("#openaiKeyStatus").textContent = `Não foi possível ler a configuração local: ${error.message}`;
  }
}

async function saveOpenAiKey() {
  const input = $("#openaiApiKey");
  const key = input.value.trim();
  if (!key) {
    $("#settingsStatus").textContent = "Informe uma chave OpenAI iniciada por sk-.";
    return;
  }
  const button = $("#saveOpenAiKey");
  button.disabled = true;
  button.textContent = "Salvando…";
  try {
    settingsState = await api("/api/settings/openai/key", {
      method: "PUT",
      body: JSON.stringify({ key }),
    });
    fillSettingsForm(settingsState);
    $("#settingsStatus").textContent = "Chave salva localmente; o campo mostra o início e o final, com o restante mascarado.";
  } catch (error) {
    $("#settingsStatus").textContent = `Não foi possível salvar a chave: ${error.message}`;
  } finally {
    button.disabled = false;
    button.textContent = "Salvar chave";
  }
}

async function removeOpenAiKey() {
  if (!confirm("Remover a chave OpenAI do arquivo local do DubSync?")) return;
  const button = $("#removeOpenAiKey");
  button.disabled = true;
  try {
    settingsState = await api("/api/settings/openai/key", {
      method: "PUT",
      body: JSON.stringify({ key: null }),
    });
    $("#openaiApiKey").value = "";
    fillSettingsForm(settingsState);
    $("#settingsStatus").textContent = "Chave removida do arquivo local.";
  } catch (error) {
    $("#settingsStatus").textContent = `Não foi possível remover a chave: ${error.message}`;
  } finally {
    button.disabled = false;
  }
}

async function updateMarkerButton() {
  const sessionId = $("#sessionFilter").value || activeSessionId;
  const player = $("#videoPlayer");
  $("#addAudioMarker").disabled = !sessionId || player.classList.contains("hidden") || !Number.isFinite(player.currentTime);
}

async function addAudioStartMarker() {
  const sessionId = $("#sessionFilter").value || activeSessionId;
  const player = $("#videoPlayer");
  if (!sessionId || player.classList.contains("hidden") || !Number.isFinite(player.currentTime)) {
    return toast("Abra uma sessão e posicione o player antes de criar o ponto.", true);
  }
  try {
    const result = await api(`/api/sessions/${sessionId}/markers`, {
      method: "POST",
      body: JSON.stringify({ source_time: Number(player.currentTime.toFixed(3)), kind: "audio_start", label: "Início de áudio (futuro)" }),
    });
    timelineMarkers = [...(timelineMarkers || []), result.marker];
    renderTimeline();
    toast(`Ponto salvo em ${timecode(result.marker.source_time, true)}; áudio não foi lido.`);
  } catch (error) {
    toast(`Não foi possível salvar o ponto: ${error.message}`, true);
  }
}

async function deleteAudioStartMarker(marker) {
  if (!confirm(`Excluir o ponto ${timecode(marker.source_time, true)}?`)) return;
  try {
    await api(`/api/markers/${marker.marker_id}`, { method: "DELETE" });
    timelineMarkers = timelineMarkers.filter((item) => item.marker_id !== marker.marker_id);
    renderTimeline();
  } catch (error) {
    toast(error.message, true);
  }
}

$("[data-settings-open]").addEventListener("click", openSettingsDialog);
$("#closeSettings").addEventListener("click", () => $("#settingsDialog").close());
$("#cancelSettings").addEventListener("click", () => $("#settingsDialog").close());
$("#settingsDialog").addEventListener("close", () => {
  $("[data-settings-open]").classList.remove("active");
  if (navBeforeSettings?.isConnected) navBeforeSettings.classList.add("active");
  navBeforeSettings = null;
  if (window.DUBSYNC_PROJECT_ID && window.DUBSYNC_SETTINGS_RETURN_URL) {
    history.replaceState(null, "", window.DUBSYNC_SETTINGS_RETURN_URL);
  }
});
$("#saveSettings").addEventListener("click", async () => {
  try {
    await persistSettings();
    toast("Configurações salvas. As opções de revisão já estão ativas.");
  } catch (error) {
    $("#settingsStatus").textContent = `Falha ao salvar: ${error.message}`;
  }
});
$("#testOpenAi").addEventListener("click", async (event) => {
  const button = event.currentTarget;
  button.disabled = true;
  button.textContent = "Testando…";
  try {
    const model = settingsFormValue().calibration.model;
    const result = await api("/api/settings/openai/test", { method: "POST", body: JSON.stringify({ model }) });
    renderOpenAiTestResult(result);
    $("#settingsStatus").textContent = "Resultado do teste salvo com data e hora.";
  } catch (error) {
    renderOpenAiTestResult({ ok: false, tested_at: new Date().toISOString(), message: error.message }, false);
    $("#settingsStatus").textContent = `Teste da API falhou: ${error.message}`;
  } finally {
    button.disabled = false;
    button.textContent = "Testar conexão";
  }
});
$("#saveOpenAiKey").addEventListener("click", saveOpenAiKey);
$("#editOpenAiKey").addEventListener("click", () => {
  const input = $("#openaiApiKey");
  input.type = "password";
  input.readOnly = false;
  input.value = "";
  $("#saveOpenAiKey").hidden = false;
  $("#editOpenAiKey").hidden = true;
  input.focus();
});
$("#removeOpenAiKey").addEventListener("click", removeOpenAiKey);
$("#runCalibration").addEventListener("click", runOpenAiCalibration);
$("#applyCalibration").addEventListener("click", applyCalibrationDraft);
$("#calibrationConsent").addEventListener("change", () => {
  $("#runCalibration").disabled = !settingsState?.openai?.configured || !$("#calibrationConsent").checked;
});
$("#cfgOpenAiModel").addEventListener("change", (event) => {
  const custom = $("#cfgOpenAiModelCustom");
  custom.hidden = event.currentTarget.value !== "__custom__";
  if (!custom.hidden) custom.focus();
});
Object.values(FONT_SIZE_FIELDS).forEach((id) => {
  $(`#${id}`).addEventListener("input", () => applyAppearanceSettings({
    border_width: $("#cfgBorderWidth").value,
    border_color: currentBorderColor(),
    font_sizes: Object.fromEntries(Object.entries(FONT_SIZE_FIELDS).map(([role, fieldId]) => [role, Number($(`#${fieldId}`).value)])),
  }));
});
function previewBorderColor() {
  applyAppearanceSettings({
    border_width: $("#cfgBorderWidth").value,
    border_color: currentBorderColor(),
    font_sizes: fontSizesFromForm(),
  });
}
$("#cfgBorderColor").addEventListener("input", () => {
  const color = validBorderColor($("#cfgBorderColor").value);
  if (color) $("#cfgBorderColorPicker").value = color;
  previewBorderColor();
});
$("#cfgBorderColorPicker").addEventListener("input", (event) => {
  $("#cfgBorderColor").value = event.currentTarget.value.toLowerCase();
  previewBorderColor();
});
$("#fontProfileSelect").addEventListener("change", onFontProfileSelected);
$("#fontProfileRestore").addEventListener("click", restoreDefaultFontSizes);
$("#fontProfileSave").addEventListener("click", saveFontProfileAsNew);
$("#fontProfileUpdate").addEventListener("click", updateSelectedFontProfile);
$("#fontProfileDelete").addEventListener("click", deleteSelectedFontProfile);
$("#addAudioMarker").addEventListener("click", addAudioStartMarker);
$("#sessionFilter").addEventListener("change", updateMarkerButton);
$("#videoPlayer").addEventListener("timeupdate", updateMarkerButton);
$("#videoPlayer").addEventListener("loadedmetadata", updateMarkerButton);
$("#videoPlayer").addEventListener("play", updateMarkerButton);
for (const tab of $$(".settings-tab")) {
  tab.addEventListener("click", () => {
    $$(".settings-tab").forEach((item) => item.classList.toggle("active", item === tab));
    $$(".settings-page").forEach((page) => page.classList.toggle("active", page.dataset.settingsPage === tab.dataset.settingsTab));
  });
}
$("#settingsDialog").addEventListener("click", (event) => {
  if (event.target === $("#settingsDialog")) $("#settingsDialog").close();
});
refreshOpenAiStatus();
updateMarkerButton();
