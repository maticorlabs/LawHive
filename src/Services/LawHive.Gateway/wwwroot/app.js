"use strict";
// LawHive web client — vanilla JS, no external dependencies (works fully offline).

const state = {
  cases: [],
  current: null,
  documents: [],
  facts: [],
  factKind: "All",
  templates: [],
  drafts: [],
  currentDraft: null,
  sources: [],      // sources of the currently displayed analysis/answer/draft (for citation chips)
  factTags: [],     // [F#] mapping for the current context, when available
  pollTimer: null
};

// ------------------------------------------------------------------ utilities

const $ = (sel) => document.querySelector(sel);
const esc = (v) => String(v ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
const pct = (v) => (v == null ? "—" : `${Math.round(v * 100)}%`);

async function api(path, options = {}) {
  // The custom header marks the call as coming from this UI (the gateway rejects state-changing calls without it: CSRF defence).
  const init = { ...options, credentials: "same-origin", headers: { "X-LawHive-Request": "1", ...(options.headers || {}) } };
  if (init.body && !(init.body instanceof FormData) && typeof init.body !== "string") {
    init.body = JSON.stringify(init.body);
    init.headers["Content-Type"] = "application/json";
  }
  const res = await fetch(path, init);
  if (res.status === 401) {
    // Session expired or never signed in: go through the login flow and come back here.
    location.href = `/auth/login?returnUrl=${encodeURIComponent(location.pathname + location.search)}`;
    throw new Error("Signed out — redirecting to sign-in");
  }
  if (!res.ok) {
    let detail = res.statusText;
    try { const p = await res.json(); detail = p.detail || p.title || detail; } catch { /* not json */ }
    throw new Error(`${res.status}: ${detail}`);
  }
  if (res.status === 204) return null;
  const type = res.headers.get("content-type") || "";
  return type.includes("json") ? res.json() : res.text();
}

let toastTimer;
function toast(message, isError = false) {
  const el = $("#toast");
  el.textContent = message;
  el.className = "toast" + (isError ? " error" : "");
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => el.classList.add("hidden"), isError ? 7000 : 3500);
}

async function withBusy(button, label, work) {
  const original = button.innerHTML;
  button.disabled = true;
  button.innerHTML = `<span class="spinner"></span>${esc(label)}`;
  try { return await work(); }
  catch (e) { toast(e.message, true); }
  finally { button.disabled = false; button.innerHTML = original; }
}

// Renders text with [S#]/[F#] citation chips and highlighted [[MISSING: ...]] placeholders. Input is escaped first.
function richText(text) {
  let html = esc(text);
  html = html.replace(/\[\[MISSING:\s*([^\]]+)\]\]/gi, (_, what) => `<span class="missing" title="Not found in the documents">MISSING: ${what}</span>`);
  html = html.replace(/\[((?:[SF]\d+)(?:\s*[,;]\s*[SF]?\d+)*)\]/g, (_, group) => {
    let prefix = "S";
    return group.split(/\s*[,;]\s*/).map((t) => {
      if (/^[SF]/.test(t)) prefix = t[0]; else t = prefix + t;
      const known = state.sources.some((s) => s.tag === t);
      return `<span class="cite ${t[0] === "F" ? "fact" : ""} ${known ? "" : "invalid"}" data-tag="${t}">${t}</span>`;
    }).join("");
  });
  html = html.replace(/\*\*([^*]+)\*\*/g, "<strong>$1</strong>");
  return html;
}

// Minimal Markdown → HTML (headings, lists, tables, paragraphs) on top of richText.
function markdown(md) {
  const lines = (md || "").replace(/\r\n/g, "\n").split("\n");
  const out = [];
  let list = false, table = [];
  const flushTable = () => {
    if (!table.length) return;
    const rows = table.filter((r) => !/^[\s|:-]+$/.test(r)); // drop the |---|---| separator row
    out.push("<table>" + rows.map((r, i) => {
      const cells = r.trim().replace(/^\||\|$/g, "").split("|");
      const tag = i === 0 ? "th" : "td";
      return "<tr>" + cells.map((c) => `<${tag}>${richText(c.trim())}</${tag}>`).join("") + "</tr>";
    }).join("") + "</table>");
    table = [];
  };
  for (const raw of lines) {
    const line = raw.trimEnd();
    if (line.trim().startsWith("|")) { table.push(line); continue; }
    flushTable();
    const bullet = /^\s*[-*•]\s+(.*)/.exec(line);
    if (bullet) { if (!list) { out.push("<ul>"); list = true; } out.push(`<li>${richText(bullet[1])}</li>`); continue; }
    if (list) { out.push("</ul>"); list = false; }
    const h = /^(#{1,3})\s+(.*)/.exec(line);
    if (h) out.push(`<h${h[1].length}>${richText(h[2])}</h${h[1].length}>`);
    else if (line.trim() === "---") out.push("<hr>");
    else if (line.trim()) out.push(`<p>${richText(line)}</p>`);
  }
  flushTable();
  if (list) out.push("</ul>");
  return out.join("\n");
}

function verificationHtml(v) {
  if (!v) return "";
  const score = v.groundingScore ?? 0;
  const cls = score >= 0.85 ? "" : score >= 0.6 ? "warn" : "bad";
  const issues = (v.issues || []).map((i) =>
    `<li class="${esc(i.severity)}"><strong>${esc(i.severity)}</strong> — ${esc(i.problem)}<div class="muted">${richText(i.sentence)}</div></li>`).join("");
  return `
    <div class="score"><strong>Grounding ${pct(score)}</strong>
      <div class="meter ${cls}"><div style="width:${Math.round(score * 100)}%"></div></div>
      <span class="muted">${v.verifiedCitations}/${v.citedStatements} cited statements verified · ${v.issues?.length || 0} issue(s)</span></div>
    ${issues ? `<details ${v.issues.some((i) => i.severity === "High") ? "open" : ""}><summary>Verification issues</summary><ul class="issues">${issues}</ul></details>` : ""}`;
}

function traceHtml(trace) {
  if (!trace?.length) return "";
  return `<details class="trace"><summary>Agent trace (${trace.length} steps)</summary><table>${trace.map((t) =>
    `<tr><td>${esc(t.agent)}</td><td>${esc(t.model)}</td><td>${t.elapsedMs} ms</td><td>${t.status === "ok" ? "✓" : "⚠ " + esc(t.status)}</td><td>${esc(t.note || "")}</td></tr>`).join("")}</table></details>`;
}

function sourcesHtml(sources) {
  if (!sources?.length) return "";
  const item = (s) => {
    const fact = s.tag.startsWith("F");
    const detail = fact ? ` — <span class="muted">${esc(s.excerpt.split("\n")[0])}</span>` : "";
    return `<li><span class="cite ${fact ? "fact" : ""}" data-tag="${esc(s.tag)}">${esc(s.tag)}</span> ${esc(s.documentName)}, p.${s.pageNumber}${detail}</li>`;
  };
  return `<details><summary>Sources (${sources.length})</summary><ul>${sources.map(item).join("")}</ul></details>`;
}

// ------------------------------------------------------------------ system status

async function refreshStatus() {
  const pill = $("#status-pill");
  try {
    const services = await api("/api/system/health");
    const down = services.filter((s) => !s.reachable);
    const degraded = services.filter((s) => s.reachable && s.detail.status !== "Healthy");
    pill.className = "status-pill " + (down.length ? "bad" : degraded.length ? "warn" : "ok");
    pill.textContent = down.length ? `● ${down.length} service(s) down` : degraded.length ? "● degraded" : "● all systems local & healthy";
    pill.title = services.map((s) => {
      const checks = (s.detail.checks || []).filter((c) => c.status !== "Healthy").map((c) => `  - ${c.name}: ${c.description}`).join("\n");
      return `${s.name}: ${s.reachable ? s.detail.status : "unreachable"}${checks ? "\n" + checks : ""}`;
    }).join("\n");
  } catch {
    pill.className = "status-pill bad";
    pill.textContent = "● gateway unreachable";
  }
}

// ------------------------------------------------------------------ cases

async function loadCases(selectId) {
  state.cases = await api("/api/cases");
  renderCaseList();
  const target = selectId || state.current?.id || state.cases[0]?.id;
  if (target) await selectCase(target); else showEmpty();
}

function renderCaseList() {
  const filter = $("#case-filter").value.toLowerCase();
  $("#case-list").innerHTML = state.cases
    .filter((c) => !filter || `${c.title} ${c.clientName} ${c.matterType || ""}`.toLowerCase().includes(filter))
    .map((c) => `<li data-id="${c.id}" class="${state.current?.id === c.id ? "active" : ""}">
        <div class="title">${esc(c.title)}</div>
        <div class="sub">${esc(c.clientName)} · ${c.documentCount} doc(s)</div></li>`).join("");
}

function showEmpty() {
  state.current = null;
  $("#empty-state").classList.remove("hidden");
  $("#case-view").classList.add("hidden");
}

async function selectCase(id) {
  state.current = state.cases.find((c) => c.id === id) || await api(`/api/cases/${id}`);
  $("#empty-state").classList.add("hidden");
  $("#case-view").classList.remove("hidden");
  $("#case-title").textContent = state.current.title;
  $("#case-meta").textContent = [state.current.clientName, state.current.matterType, state.current.description].filter(Boolean).join(" · ");
  renderCaseList();
  state.documentsSnapshot = null;
  $("#analysis-result").innerHTML = "";
  $("#qa-log").innerHTML = "";
  state.currentDraft = null;
  $("#draft-editor-card").innerHTML = `<div class="muted">Generate or select a draft.</div>`;
  await Promise.all([loadDocuments(), loadFacts(), loadDrafts()]);
}

// ------------------------------------------------------------------ documents

const ACTIVE = ["Queued", "Extracting", "Indexing", "Analyzing"];

async function loadDocuments() {
  if (!state.current) return;
  const docs = await api(`/api/cases/${state.current.id}/documents`);
  // Re-render only on change: replacing rows mid-click while polling would swallow button clicks.
  const snapshot = JSON.stringify(docs);
  if (snapshot !== state.documentsSnapshot) {
    state.documentsSnapshot = snapshot;
    state.documents = docs;
    renderDocuments();
  }
  clearTimeout(state.pollTimer);
  if (state.documents.some((d) => ACTIVE.includes(d.status))) {
    state.pollTimer = setTimeout(async () => {
      const before = state.documents.filter((d) => d.status === "Ready").length;
      await loadDocuments();
      if (state.documents.filter((d) => d.status === "Ready").length !== before) await loadFacts();
    }, 2000);
  }
}

function statusBadge(d) {
  if (ACTIVE.includes(d.status)) return `<span class="badge info"><span class="spinner"></span>${esc(d.status)}</span>`;
  if (d.status === "Failed") return `<span class="badge bad" title="${esc(d.error)}">Failed</span>`;
  return `<span class="badge ok">Ready</span>${d.processingMs ? `<div class="muted" style="font-size:11px">${(d.processingMs / 1000).toFixed(1)} s</div>` : ""}`;
}

function qualityBadge(d) {
  if (d.ocrConfidence == null) return "—";
  const cls = d.ocrConfidence >= 0.9 ? "ok" : d.ocrConfidence >= 0.75 ? "warn" : "bad";
  const low = d.lowConfidencePages?.length ? `<div class="warnings">verify p.${d.lowConfidencePages.slice(0, 8).join(", ")}${d.lowConfidencePages.length > 8 ? "…" : ""}</div>` : "";
  return `<span class="badge ${cls}">${pct(d.ocrConfidence)}</span>${low}`;
}

function renderDocuments() {
  const rows = state.documents.map((d) => `
    <tr data-id="${d.id}">
      <td><div class="doc-name">${esc(d.fileName)}</div>
        ${d.summary ? `<div class="doc-summary">${esc(d.summary)}</div>` : ""}
        ${d.error ? `<div class="warnings">${esc(d.error)}</div>` : ""}
        ${d.warnings?.length ? `<details class="warnings"><summary>${d.warnings.length} note(s)</summary>${d.warnings.map((w) => `<div>${esc(w)}</div>`).join("")}</details>` : ""}</td>
      <td>${esc(d.documentType || d.detectedFormat || "—")}${d.documentDate ? `<div class="muted" style="font-size:12px">${esc(d.documentDate)}</div>` : ""}</td>
      <td>${statusBadge(d)}</td>
      <td>${d.pageCount || "—"}</td>
      <td>${qualityBadge(d)}</td>
      <td>${d.factCount || "—"}</td>
      <td class="actions">
        <button class="btn small" data-act="text" ${d.pageCount ? "" : "disabled"}>Text</button>
        <a class="btn small" href="/api/documents/${d.id}/file" target="_blank" rel="noopener">Original</a>
        <button class="btn small ghost" data-act="reprocess" title="Re-run OCR and analysis">↻</button>
        <button class="btn small ghost danger" data-act="delete" title="Delete">✕</button>
      </td>
    </tr>`).join("");
  $("#doc-table tbody").innerHTML = rows || `<tr><td colspan="7" class="muted">No documents yet — upload the client's files above.</td></tr>`;
}

async function uploadFiles(files) {
  if (!files.length || !state.current) return;
  const form = new FormData();
  for (const f of files) form.append("files", f, f.name);
  const forceOcr = $("#force-ocr").checked;
  try {
    const created = await api(`/api/cases/${state.current.id}/documents?forceOcr=${forceOcr}`, { method: "POST", body: form });
    toast(`${created.length} file(s) queued for reading and analysis`);
    await loadDocuments();
    state.cases = await api("/api/cases");
    renderCaseList();
  } catch (e) { toast(e.message, true); }
}

async function showText(docId) {
  const data = await api(`/api/documents/${docId}/text`);
  $("#text-title").textContent = data.fileName;
  const email = data.email ? `<div class="card"><strong>Email</strong><div>From: ${esc(data.email.from)}</div><div>To: ${esc((data.email.to || []).join("; "))}</div>
      <div>Date: ${esc(data.email.date || "")}</div><div>Subject: ${esc(data.email.subject || "")}</div></div>` : "";
  $("#text-body").innerHTML = email + data.pages.map((p) => {
    const low = p.engine !== "Native" && p.confidence < 0.8;
    return `<div class="page ${low ? "low" : ""}" id="page-${p.pageNumber}">
      <div class="page-head"><strong>Page ${p.pageNumber}</strong>
        <span class="badge ${p.engine === "Native" ? "ok" : "info"}">${esc(p.engine)}</span>
        <span class="badge ${p.confidence >= 0.9 ? "ok" : p.confidence >= 0.75 ? "warn" : "bad"}">${pct(p.confidence)}</span>
        ${(p.warnings || []).map((w) => `<span class="muted">${esc(w)}</span>`).join(" · ")}</div>
      <pre>${esc(p.text || "(no text)")}</pre></div>`;
  }).join("");
  $("#text-dialog").showModal();
}

// ------------------------------------------------------------------ facts

async function loadFacts() {
  if (!state.current) return;
  const data = await api(`/api/cases/${state.current.id}/facts`);
  state.facts = data.facts;
  const kinds = ["All", ...new Set(state.facts.map((f) => f.kind))];
  $("#fact-kinds").innerHTML = kinds.map((k) => `<button class="chip ${state.factKind === k ? "active" : ""}" data-kind="${esc(k)}">${esc(k)}${k === "All" ? "" : ` ${state.facts.filter((f) => f.kind === k).length}`}</button>`).join("");
  renderFacts();
}

function renderFacts() {
  const q = $("#fact-search").value.toLowerCase();
  const rows = state.facts
    .filter((f) => state.factKind === "All" || f.kind === state.factKind)
    .filter((f) => !q || `${f.label} ${f.value} ${f.evidence} ${f.documentName}`.toLowerCase().includes(q))
    .slice(0, 1000)
    .map((f) => `<tr>
      <td><span class="badge">${esc(f.kind)}</span></td>
      <td><strong>${esc(f.label)}</strong><div>${esc(f.value)}</div>${f.normalizedValue && f.normalizedValue !== f.value ? `<div class="normalized">= ${esc(f.normalizedValue)}</div>` : ""}</td>
      <td class="evidence">“${esc(f.evidence)}”</td>
      <td>${esc(f.documentName)}<div class="muted" style="font-size:12px">p.${f.pageNumber} · ${esc(f.source)}</div></td>
      <td><span class="badge ${f.confidence >= 0.85 ? "ok" : f.confidence >= 0.65 ? "warn" : "bad"}">${pct(f.confidence)}</span></td></tr>`).join("");
  $("#fact-table tbody").innerHTML = rows || `<tr><td colspan="5" class="muted">No facts yet. Facts appear once documents finish processing.</td></tr>`;
}

// ------------------------------------------------------------------ analysis

async function runAnalysis() {
  const button = $("#run-analysis");
  await withBusy(button, "Agents working…", async () => {
    const result = await api("/api/agents/analyze", { method: "POST", body: { caseId: state.current.id, focus: $("#analysis-focus").value || null } });
    state.sources = result.sources;
    const list = (title, items) => `<div class="card"><h3>${title}</h3>${items?.length ? `<ul>${items.map((i) => `<li>${richText(i)}</li>`).join("")}</ul>` : `<div class="muted">None identified.</div>`}</div>`;
    const timeline = result.timeline?.length
      ? `<table class="table"><thead><tr><th>Date</th><th>Event</th><th>Source</th></tr></thead><tbody>${result.timeline.map((t) =>
          `<tr><td style="white-space:nowrap"><strong>${esc(t.normalizedDate || t.date)}</strong>${t.normalizedDate && t.date !== t.normalizedDate ? `<div class="normalized">${esc(t.date)}</div>` : ""}</td>
           <td>${esc(t.event)}</td><td>${esc(t.documentName)} <span class="muted">p.${t.pageNumber}</span></td></tr>`).join("")}</tbody></table>`
      : `<div class="muted">No dated events extracted yet.</div>`;
    $("#analysis-result").innerHTML = `
      <div class="card"><h3>Summary</h3>${verificationHtml(result.verification)}<p>${richText(result.summary)}</p></div>
      <div class="grid-2">${list("Key issues", result.keyIssues)}${list("Missing information", result.missingInformation)}</div>
      <div class="grid-2">${list("Strengths", result.strengths)}${list("Risks", result.risks)}</div>
      <div class="card"><h3>Chronology</h3>${timeline}</div>
      <div class="card">${sourcesHtml(result.sources)}${traceHtml(result.trace)}</div>`;
  });
}

// ------------------------------------------------------------------ Q&A

async function ask(question) {
  const log = $("#qa-log");
  log.insertAdjacentHTML("beforeend", `<div class="qa-q">${esc(question)}</div>`);
  const placeholder = document.createElement("div");
  placeholder.className = "qa-a";
  placeholder.innerHTML = `<span class="spinner"></span> Researching the documents…`;
  log.appendChild(placeholder);
  try {
    const result = await api("/api/agents/ask", { method: "POST", body: { caseId: state.current.id, question } });
    state.sources = result.sources;
    placeholder.innerHTML = `${markdown(result.answer)}${verificationHtml(result.verification)}${sourcesHtml(result.sources)}${traceHtml(result.trace)}`;
  } catch (e) {
    placeholder.innerHTML = `<span class="badge bad">Error</span> ${esc(e.message)}`;
  }
}

// ------------------------------------------------------------------ drafts

async function loadTemplates() {
  state.templates = await api("/api/agents/templates").catch(() => []);
  $("#draft-type").innerHTML = state.templates.map((t) => `<option value="${esc(t.key)}" title="${esc(t.description)}">${esc(t.title)}</option>`).join("");
}

async function loadDrafts() {
  if (!state.current) return;
  state.drafts = await api(`/api/cases/${state.current.id}/drafts`);
  $("#draft-list").innerHTML = state.drafts.map((d) => `<li data-id="${d.id}" class="${state.currentDraft?.id === d.id ? "active" : ""}">
      <div><strong>${esc(d.title)}</strong></div>
      <div class="muted" style="font-size:12px">${new Date(d.createdAt).toLocaleString()} · grounding ${pct(d.verification?.groundingScore)}</div></li>`).join("")
    || `<li class="muted">No drafts yet.</li>`;
}

function showDraft(d, trace) {
  state.currentDraft = d;
  state.sources = d.sources || [];
  const placeholders = d.placeholders?.length
    ? `<div class="card"><h3>Information still needed (${d.placeholders.length})</h3><ul>${d.placeholders.map((p) => `<li><span class="missing">${esc(p)}</span></li>`).join("")}</ul></div>` : "";
  $("#draft-editor-card").innerHTML = `
    <input id="draft-title" class="input" value="${esc(d.title)}">
    <div class="draft-toolbar">
      <button class="btn small" id="toggle-preview">Edit text</button>
      <button class="btn small primary" id="save-draft">Save</button>
      <a class="btn small" href="/api/drafts/${d.id}/docx">Word (with citations)</a>
      <a class="btn small" href="/api/drafts/${d.id}/docx?clean=true">Word (clean)</a>
      <button class="btn small" id="copy-draft">Copy</button>
      <button class="btn small ghost danger" id="delete-draft">Delete</button>
    </div>
    ${verificationHtml(d.verification)}
    <div id="draft-preview" class="markdown">${markdown(d.content)}</div>
    <textarea id="draft-content" class="input draft-editor hidden">${esc(d.content)}</textarea>
    ${placeholders}
    <div class="card">${sourcesHtml(d.sources)}${traceHtml(trace)}</div>`;
  loadDrafts();
}

async function generateDraft() {
  const button = $("#generate-draft");
  await withBusy(button, "Researching & drafting…", async () => {
    const result = await api("/api/agents/draft", {
      method: "POST",
      body: {
        caseId: state.current.id,
        draftType: $("#draft-type").value,
        instructions: $("#draft-instructions").value,
        tone: $("#draft-tone").value || null,
        jurisdiction: $("#draft-jurisdiction").value || null
      }
    });
    showDraft({ id: result.draftId, title: result.title, content: result.content, sources: result.sources, placeholders: result.placeholders,
      verification: result.verification, createdAt: result.createdAt }, result.trace);
    toast("Draft ready — review the flagged items before use");
  });
}

// ------------------------------------------------------------------ citation side panel

function openSource(tag) {
  const s = state.sources.find((x) => x.tag === tag);
  $("#source-title").textContent = tag.startsWith("F") ? `${tag} · verified fact` : `${tag} · source excerpt`;
  $("#source-body").innerHTML = s
    ? `<div><strong>${esc(s.documentName)}</strong> — page ${s.pageNumber}</div><div class="source-text">${esc(s.excerpt)}</div>
       <p><a href="/api/documents/${s.documentId}/file" target="_blank" rel="noopener">Open original document</a></p>`
    : `<div class="badge bad">This citation does not match anything the agents were given — treat the statement as unsupported.</div>`;
  $("#source-panel").classList.remove("hidden");
}

function showSystemStatus() {
  $("#source-title").textContent = "System status";
  $("#source-body").innerHTML = `<pre class="source-text">${esc($("#status-pill").title || "No status yet")}</pre>`;
  $("#source-panel").classList.remove("hidden");
}

// ------------------------------------------------------------------ wiring

function wire() {
  $("#new-case-btn").onclick = $("#empty-new-case").onclick = () => { $("#case-form").reset(); $("#case-dialog").showModal(); };
  $("#case-form").addEventListener("submit", async (e) => {
    if (e.submitter?.value !== "create") return;
    const data = Object.fromEntries(new FormData(e.target));
    try {
      const created = await api("/api/cases", { method: "POST", body: data });
      await loadCases(created.id);
      toast("Case created");
    } catch (err) { toast(err.message, true); }
  });
  $("#case-filter").oninput = renderCaseList;
  $("#case-list").onclick = (e) => { const li = e.target.closest("li[data-id]"); if (li) selectCase(li.dataset.id); };
  $("#delete-case-btn").onclick = async () => {
    if (!confirm(`Delete "${state.current.title}" and all its documents, facts and drafts? This cannot be undone.`)) return;
    await api(`/api/cases/${state.current.id}`, { method: "DELETE" });
    state.current = null;
    await loadCases();
  };

  $("#tabs").onclick = (e) => {
    const btn = e.target.closest("button[data-tab]");
    if (!btn) return;
    document.querySelectorAll("#tabs button").forEach((b) => b.classList.toggle("active", b === btn));
    document.querySelectorAll(".tab-panel").forEach((p) => p.classList.toggle("hidden", p.id !== `tab-${btn.dataset.tab}`));
  };

  const dz = $("#dropzone");
  $("#file-input").onchange = (e) => { uploadFiles([...e.target.files]); e.target.value = ""; };
  dz.addEventListener("dragover", (e) => { e.preventDefault(); dz.classList.add("drag"); });
  dz.addEventListener("dragleave", () => dz.classList.remove("drag"));
  dz.addEventListener("drop", (e) => { e.preventDefault(); dz.classList.remove("drag"); uploadFiles([...e.dataTransfer.files]); });

  $("#doc-table").onclick = async (e) => {
    const btn = e.target.closest("button[data-act]");
    if (!btn) return;
    const id = btn.closest("tr").dataset.id;
    try {
      if (btn.dataset.act === "text") await showText(id);
      if (btn.dataset.act === "reprocess") { await api(`/api/documents/${id}/reprocess?forceOcr=${$("#force-ocr").checked}`, { method: "POST" }); await loadDocuments(); }
      if (btn.dataset.act === "delete" && confirm("Delete this document and its facts?")) { await api(`/api/documents/${id}`, { method: "DELETE" }); await loadDocuments(); await loadFacts(); }
    } catch (err) { toast(err.message, true); }
  };
  $("#close-text").onclick = () => $("#text-dialog").close();

  $("#fact-search").oninput = renderFacts;
  $("#fact-kinds").onclick = (e) => {
    const chip = e.target.closest(".chip");
    if (!chip) return;
    state.factKind = chip.dataset.kind;
    document.querySelectorAll("#fact-kinds .chip").forEach((c) => c.classList.toggle("active", c === chip));
    renderFacts();
  };

  $("#run-analysis").onclick = runAnalysis;
  $("#ask-form").onsubmit = (e) => { e.preventDefault(); const q = $("#ask-input").value.trim(); if (q) { $("#ask-input").value = ""; ask(q); } };

  $("#generate-draft").onclick = generateDraft;
  $("#draft-list").onclick = (e) => {
    const li = e.target.closest("li[data-id]");
    if (!li) return;
    const d = state.drafts.find((x) => x.id === li.dataset.id);
    if (d) showDraft(d);
  };
  $("#draft-editor-card").onclick = async (e) => {
    const id = e.target.id;
    const d = state.currentDraft;
    if (!d) return;
    if (id === "toggle-preview") {
      const editing = $("#draft-content").classList.toggle("hidden");
      $("#draft-preview").classList.toggle("hidden", !editing);
      if (editing) $("#draft-preview").innerHTML = markdown($("#draft-content").value);
      e.target.textContent = editing ? "Edit text" : "Preview";
    }
    if (id === "save-draft") {
      try {
        const saved = await api(`/api/drafts/${d.id}`, { method: "PUT", body: { title: $("#draft-title").value, content: $("#draft-content").value } });
        state.currentDraft = { ...d, ...saved };
        toast("Draft saved");
        loadDrafts();
      } catch (err) { toast(err.message, true); }
    }
    if (id === "copy-draft") { await navigator.clipboard.writeText($("#draft-content").value); toast("Copied to clipboard"); }
    if (id === "delete-draft" && confirm("Delete this draft?")) {
      await api(`/api/drafts/${d.id}`, { method: "DELETE" });
      state.currentDraft = null;
      $("#draft-editor-card").innerHTML = `<div class="muted">Generate or select a draft.</div>`;
      loadDrafts();
    }
  };

  document.body.addEventListener("click", (e) => {
    const cite = e.target.closest(".cite[data-tag]");
    if (cite) openSource(cite.dataset.tag);
  });
  $("#close-source").onclick = () => $("#source-panel").classList.add("hidden");
  $("#status-pill").onclick = showSystemStatus;
}

wire();
refreshStatus();
setInterval(refreshStatus, 30000);
loadTemplates();
loadCases().catch((e) => toast(e.message, true));

// ------------------------------------------------------------------ signed-in user

(async function showCurrentUser() {
  try {
    const me = await api("/auth/me");
    $("#current-user").textContent = me.name || me.id;
    $("#current-user").title = me.email || me.id;
  } catch { /* api() redirects to sign-in on 401 */ }
})();
