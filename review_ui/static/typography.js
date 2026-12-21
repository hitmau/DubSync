(() => {
  const defaults = Object.freeze({
    title: 31, panel_title: 15, subtitle: 13, body: 12, field: 11,
    button: 11, description: 10, data: 11, metadata: 10, monospace: 10, icon: 16,
  });
  const roles = new Set(Object.keys(defaults));
  let current = { ...defaults };

  function roleFromText(value) {
    const text = String(value || "").toLowerCase();
    if (/\b(?:icon|glyph|resize-glyph|toolbar-glyph|symbol)\b/.test(text)) return "icon";
    if (/\b(?:monospace|mono|timecode|time-code|timestamp|timeline|ruler|code)\b/.test(text)) return "monospace";
    if (/\b(?:tooltip|description|desc|help|hint|note|instruction|explanation|helper|empty-state)\b/.test(text)) return "description";
    if (/\b(?:metadata|meta|caption|eyebrow|badge|status|legend|kicker|overline|counter)\b/.test(text)) return "metadata";
    if (/\b(?:button|btn|nav-item|switch-tab|dock-tab|toolbar-action|action-button|action)\b/.test(text)) return "button";
    if (/(?:^|[\s,>])small\b/.test(text)) return "description";
    if (/\b(?:input|select|textarea|field|label|combobox|form-control)\b/.test(text)) return "field";
    if (/\b(?:table|list|grid|row|cell|data-|event-list|event-row)\b/.test(text)) return "data";
    if (/(?:^|[\s,>])h1\b|\b(?:page|screen|workspace|app|preview)-title\b|\bbrand-name\b/.test(text)) return "title";
    if (/\b(?:panel|card|dialog|modal|dock)-title\b|(?:^|[\s,>])h2\b/.test(text)) return "panel_title";
    if (/\b(?:subtitle|sub-title|section-title|section-heading)\b|(?:^|[\s,>])h3\b/.test(text)) return "subtitle";
    return "body";
  }

  function roleForElement(element) {
    const explicit = element.getAttribute?.("data-font-role");
    if (roles.has(explicit)) return explicit;
    const ownName = `${element.id || ""} ${typeof element.className === "string" ? element.className : ""}`;
    if (/\b(?:icon|glyph|resize-glyph|toolbar-glyph|symbol)\b/i.test(ownName)) return "icon";
    const tag = element.tagName?.toLowerCase() || "";
    if (/^(input|select|textarea|label)$/.test(tag)) return "field";
    if (element.closest?.("button, .button, .btn, [role='button'], .nav-item, .dock-tab, .switch-tab")) return "button";
    if (element.closest?.("tr, [role='row'], .event-row, .data-grid, .list-row")) return "data";
    const names = [];
    for (let node = element, depth = 0; node && depth < 5; node = node.parentElement, depth++) {
      names.push(node.tagName || "");
      if (node.id) names.push(node.id);
      if (typeof node.className === "string") names.push(node.className);
      if (node === document.body) break;
    }
    const descriptor = names.join(" ");
    if (/(?:^|\s)(?:icon|glyph|resize-glyph|toolbar-glyph)(?:\s|$)/i.test(descriptor)) return "icon";
    if (/^(?:svg|path)$/.test(tag)) return "icon";
    if (tag === "h1") return "title";
    if (tag === "h2") return "panel_title";
    if (tag === "h3") return "subtitle";
    if (tag === "small") return "description";
    return roleFromText(descriptor);
  }

  function cssVariable(role) {
    return `var(--font-size-${role.replaceAll("_", "-")})`;
  }

  function setFontRole(style, role) {
    if (!style || !role || !roles.has(role)) return;
    const declared = style.getPropertyValue("font-size") || style.getPropertyValue("font");
    if (!declared) return;
    const value = cssVariable(role);
    if (style.getPropertyValue("font-size") === value) return;
    const priority = style.getPropertyPriority("font-size") || style.getPropertyPriority("font");
    style.setProperty("font-size", value, priority);
  }

  function applyRule(rule) {
    if (rule.style && rule.selectorText) {
      const role = roleFromText(rule.selectorText);
      setFontRole(rule.style, role);
    }
    if (rule.cssRules) {
      for (const child of rule.cssRules) applyRule(child);
    }
  }

  function applyStylesheets() {
    for (const sheet of document.styleSheets) {
      try {
        for (const rule of sheet.cssRules) applyRule(rule);
      } catch {
        // Ignore browser-managed or cross-origin stylesheets.
      }
    }
  }

  function applyInline(root) {
    if (root instanceof HTMLElement && root.hasAttribute("style"))
      setFontRole(root.style, roleForElement(root));
    root.querySelectorAll?.("[style]").forEach((element) => setFontRole(element.style, roleForElement(element)));
  }

  function applyFontSizes(values = {}) {
    const next = { ...defaults };
    for (const role of roles) {
      const numeric = Number(values[role]);
      if (Number.isFinite(numeric)) next[role] = Math.max(7, Math.min(48, numeric));
    }
    current = next;
    for (const [role, size] of Object.entries(current))
      document.documentElement.style.setProperty(cssVariable(role), `${size}px`);
    applyStylesheets();
    applyInline(document.documentElement);
  }

  window.applyDubSyncFontSizes = applyFontSizes;
  window.getDubSyncFontSize = (role) => current[role] ?? defaults.body;

  applyFontSizes();
  fetch("/api/settings", { headers: { Accept: "application/json" } })
    .then((response) => response.ok ? response.json() : null)
    .then((settings) => { if (settings?.appearance?.font_sizes) applyFontSizes(settings.appearance.font_sizes); })
    .catch(() => {});

  const observer = new MutationObserver((changes) => {
    let styleRulesChanged = false;
    for (const change of changes) {
      if (change.type === "attributes") applyInline(change.target);
      else for (const node of change.addedNodes) {
        if (!(node instanceof HTMLElement)) continue;
        applyInline(node);
        if (node.matches("style, link[rel='stylesheet']") || node.querySelector("style, link[rel='stylesheet']")) styleRulesChanged = true;
      }
    }
    if (styleRulesChanged) applyStylesheets();
  });
  observer.observe(document.documentElement, { subtree: true, childList: true, attributes: true, attributeFilter: ["style"] });
})();
