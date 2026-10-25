(() => {
  "use strict";
  const element = id => document.getElementById(id);
  const drafts = new Map();
  const maxImageBytes = 20 * 1024 * 1024;
  let attachment = null, attachmentRevision = 0;
  let preview = null;
  let models = [], defaultModel = "gpt-6-astra";
  let account = null, selected = null, projects = [], ready = false, pending = false, timer = null, revision = 0;
  const states = { queued: "Queued", generating: "Generating source", building: "Building", cancelling: "Cancelling", cancelled: "Cancelled", completed: "Completed", failed: "Failed" };
  function error(message = "") { element("project-error").textContent = message; element("project-error").hidden = !message; }
  function text(tag, value, className) { const node = document.createElement(tag); node.textContent = value; if (className) node.className = className; return node; }
  function modelReady() { return models.some(model => model.id === element("build-model").value && model.configured); }
  function imageSupported() { return models.some(model => model.id === element("build-model").value && model.supportsImages === true); }
  function saveDraft() {
    if (selected) drafts.set(selected.id, { prompt: element("build-prompt").value, model: element("build-model").value, attachment });
  }
  function renderAttachment() {
    element("build-image-preview").hidden = !attachment;
    if (attachment) {
      element("build-image-thumbnail").src = attachment.url;
      element("build-image-name").textContent = attachment.file.name;
    } else element("build-image-thumbnail").removeAttribute("src");
  }
  function removeAttachment() {
    attachmentRevision++;
    if (attachment) URL.revokeObjectURL(attachment.url);
    attachment = null; element("build-image-input").value = "";
    saveDraft(); renderAttachment(); controls();
  }
  function clearDrafts() {
    for (const draft of drafts.values()) if (draft.attachment) URL.revokeObjectURL(draft.attachment.url);
    if (attachment) URL.revokeObjectURL(attachment.url);
    attachment = null; attachmentRevision++; drafts.clear();
  }
  async function attachFiles(files) {
    if (!selected || pending) return;
    if (!imageSupported()) { error("The selected model does not support image input."); return; }
    const file = files[0];
    if (files.length !== 1 || !file || file.size === 0 || file.size > maxImageBytes) { error("Attach one PNG or JPEG, up to 20 MB."); return; }
    const current = ++attachmentRevision, projectId = selected.id;
    try {
      const bytes = new Uint8Array(await file.slice(0, 24).arrayBuffer());
      const png = bytes.length >= 24 && [137,80,78,71,13,10,26,10].every((value, index) => bytes[index] === value);
      const jpeg = bytes.length >= 4 && bytes[0] === 255 && bytes[1] === 216 && bytes[2] === 255;
      if (!png && !jpeg) throw new Error("Only PNG and JPEG image contents are supported.");
      if (current !== attachmentRevision || selected?.id !== projectId || pending) return;
      if (attachment) URL.revokeObjectURL(attachment.url);
      attachment = { file, url: URL.createObjectURL(file) };
      error(); saveDraft(); renderAttachment(); controls();
    } catch (problem) { if (current === attachmentRevision) error(problem.message); }
  }
  async function api(path, options = {}) {
    const response = await fetch(path, { credentials: "same-origin", ...options, headers: { "X-ImageChat-Request": "1", ...(options.body instanceof FormData ? {} : { "Content-Type": "application/json" }), ...options.headers } });
    if (response.status === 401) { clearDrafts(); location.assign("/login"); throw new Error("Sign in again."); }
    if (!response.ok) { const body = await response.json().catch(() => ({})); throw new Error(body.error || "Request failed. Refresh saved results before retrying."); }
    return response.status === 204 ? null : response.json();
  }
  async function session() {
    const value = await api("/api/auth/session");
    if (!value.authenticated) { clearDrafts(); location.assign("/login"); return false; }
    if (account && value.user.id !== account.id) { clearDrafts(); selected = null; location.reload(); return false; }
    account = value.user;
    element("project-account").textContent = account.username;
    return true;
  }
  function controls() {
    element("project-create").disabled = !ready || pending;
    element("build-prompt").disabled = !selected || pending;
    element("build-submit").disabled = !ready || !modelReady() || !selected || pending || (!!attachment && !imageSupported());
    element("build-prompt").required = !attachment;
    element("build-image-input").disabled = !selected || pending || !imageSupported();
    element("build-image-add").disabled = element("build-image-input").disabled;
    element("build-image-remove").disabled = pending;
    element("build-image-limit").textContent = attachment && !imageSupported() ? "Remove image or choose an image-capable model." : "PNG / JPEG, up to 20 MB";
    element("build-submit").textContent = selected?.activeBuild ? "Queue follow-up" : "Generate build";
    element("build-model").disabled = !ready || pending;
    for (const button of document.querySelectorAll("[data-retry-build]"))
      button.disabled = !ready || !modelReady() || pending || (button.dataset.hasImage === "true" && !imageSupported());
    for (const button of document.querySelectorAll("[data-cancel-build]"))
      button.disabled = pending;
    for (const button of document.querySelectorAll("[data-delete-asset]"))
      button.disabled = pending || !!selected?.activeBuild;
    const model = models.find(item => item.id === element("build-model").value);
    if (ready) element("project-readiness").textContent = model?.configured
      ? "Build service ready" : `${model?.id || defaultModel}: ${model?.message || "Model unavailable"}`;
    element("project-delete").disabled = !selected || !!selected.activeBuild || pending;
    const queued = selected?.builds.filter(build => build.status === "queued").length || 0;
    element("build-status").textContent = selected?.activeBuild ? `${queued} queued` : selected?.builds.some(build => build.status === "completed") ? "Next request reuses the latest successful source." : "";
  }
  function navigation() {
    element("projects-list").replaceChildren();
    element("projects-empty").hidden = projects.length > 0;
    element("projects-empty").textContent = "No projects yet.";
    for (const project of projects) {
      const item = document.createElement("li"), button = text("button", project.title);
      button.type = "button"; button.setAttribute("aria-current", String(project.id === selected?.id));
      button.append(text("small", project.target === "web" ? "Website" : "Android"));
      button.addEventListener("click", () => { void select(project.id).catch(problem => error(problem.message)); });
      item.append(button); element("projects-list").append(item);
    }
  }
  function render() {
    element("project-title").textContent = selected?.title || "Select a project";
    element("project-target-label").textContent = selected ? selected.target === "web" ? "WEBSITE" : "ANDROID DEBUG APK" : "BUILD WORKSPACE";
    element("project-builds").replaceChildren(); element("project-assets").replaceChildren();
    let count = 0;
    for (const build of selected?.builds || []) {
      const row = document.createElement("li"), meta = document.createElement("div"); meta.className = "build-meta";
      meta.append(text("strong", states[build.status] || build.status), text("time", new Date(build.createdAt).toLocaleString()));
      meta.append(text("span", build.model || "Original configured model", "build-model"));
      row.append(meta, text("p", build.prompt, "build-prompt"));
      if (build.imageUrl) {
        const image = document.createElement("img");
        image.src = `/api/projects/${encodeURIComponent(selected.id)}/builds/${encodeURIComponent(build.id)}/image`;
        image.alt = "Build reference image"; image.className = "build-reference"; image.loading = "lazy";
        row.append(image);
      }
      if (build.summary) row.append(text("p", build.summary, "build-summary"));
      if (build.error) row.append(text("p", build.error, "build-error"));
      if (["queued", "generating", "building"].includes(build.status)) {
        const cancel = text("button", build.status === "queued" ? "Cancel queued build" : "Cancel build", "secondary-button build-cancel");
        cancel.type = "button"; cancel.dataset.cancelBuild = build.id;
        cancel.title = build.status === "queued" ? "Cancel this queued build" : "Stop this running build";
        const projectId = selected.id;
        cancel.addEventListener("click", () => { void cancelBuild(projectId, build); });
        row.append(cancel);
      }
      if (build.status === "failed" && !build.retriedBy) {
        const retry = text("button", "Retry build", "secondary-button build-retry");
        retry.type = "button"; retry.dataset.retryBuild = build.id;
        retry.dataset.hasImage = String(!!build.imageUrl);
        const projectId = selected.id;
        retry.addEventListener("click", () => { void retryBuild(projectId, build); });
        row.append(retry);
      } else if (build.retriedBy) row.append(text("p", "Retry submitted", "build-summary"));
      element("project-builds").append(row);
      for (const asset of build.assets) {
        count++;
        const item = document.createElement("li"), info = document.createElement("div"), link = document.createElement("a");
        info.append(text("strong", asset.name), text("small", `${(asset.bytes / 1024).toFixed(0)} KB / ${new Date(build.createdAt).toLocaleString()}`));
        link.href = `/api/projects/${encodeURIComponent(selected.id)}/builds/${encodeURIComponent(build.id)}/assets/${encodeURIComponent(asset.id)}`;
        link.download = asset.name; link.textContent = "Download";
        const remove = document.createElement("button"), actions = document.createElement("div");
        remove.type = "button"; remove.className = "icon-button asset-delete"; remove.dataset.deleteAsset = asset.id;
        remove.title = `Delete ${asset.name}`; remove.setAttribute("aria-label", remove.title);
        const icon = element("project-delete").querySelector("svg").cloneNode(true);
        icon.setAttribute("aria-hidden", "true"); remove.append(icon);
        const projectId = selected.id;
        remove.addEventListener("click", () => { void deleteAsset(projectId, build.id, asset); });
        info.className = "asset-info"; actions.className = "asset-actions";
        if (selected.target === "web" && asset.contentType === "application/zip") {
          const view = text("button", "Preview", "secondary-button");
          view.type = "button";
          view.addEventListener("click", () => { void openPreview(projectId, build.id, asset); });
          actions.append(view);
        }
        actions.append(link, remove);
        item.append(info, actions); element("project-assets").append(item);
      }
    }
    element("asset-count").textContent = String(count);
    element("assets-empty").hidden = count > 0;
    element("builds-empty").hidden = !!selected?.builds.length;
    controls(); navigation();
  }
  async function refresh() {
    if (!await session()) return;
    const current = selected?.id, generation = revision;
    projects = await api("/api/projects");
    if (current) {
      const saved = await api(`/api/projects/${encodeURIComponent(current)}`);
      if (revision === generation && selected?.id === current) selected = saved;
    }
    render(); schedule();
  }
  function schedule() {
    clearTimeout(timer);
    if (selected?.activeBuild) timer = setTimeout(() => { void refresh().catch(problem => { error(problem.message); schedule(); }); }, 5000);
  }
  async function select(id) {
    if (pending) return;
    saveDraft();
    const generation = ++revision;
    const project = await api(`/api/projects/${encodeURIComponent(id)}`);
    if (generation !== revision) return;
    selected = project;
    attachmentRevision++; attachment = drafts.get(id)?.attachment || null; element("build-image-input").value = ""; renderAttachment();
    element("build-prompt").value = drafts.get(id)?.prompt || "";
    element("build-model").value = drafts.get(id)?.model || defaultModel;
    error(); render(); schedule();
  }
  element("new-project-form").addEventListener("submit", async event => {
    event.preventDefault(); if (pending || !ready) return; pending = true; controls(); error();
    try {
      const project = await api("/api/projects", { method: "POST", body: JSON.stringify({ title: element("project-name").value, target: element("project-target").value }) });
      saveDraft();
      selected = project; revision++; element("build-prompt").value = ""; element("project-name").value = "";
      attachmentRevision++; attachment = null; renderAttachment();
      element("build-model").value = defaultModel;
      await refresh();
    } catch (problem) { error(problem.message); }
    finally { pending = false; controls(); }
  });
  element("project-build-form").addEventListener("submit", async event => {
    event.preventDefault(); if (pending || !selected || !ready || !modelReady() || (attachment && !imageSupported())) return;
    pending = true; revision++; controls(); error();
    const id = selected.id;
    try {
      const latest = selected.builds.find(build => build.status === "completed");
      let body = JSON.stringify({ prompt: element("build-prompt").value, expectedBuild: latest?.id || null, model: element("build-model").value });
      if (attachment) {
        body = new FormData(); body.append("prompt", element("build-prompt").value);
        body.append("expectedBuild", latest?.id || ""); body.append("model", element("build-model").value);
        body.append("image", attachment.file);
      }
      await api(`/api/projects/${encodeURIComponent(id)}/builds`, { method: "POST", body });
      element("build-prompt").value = ""; removeAttachment(); saveDraft();
      revision++;
      await refresh();
    } catch (problem) {
      error(problem.message + " Check saved builds before submitting again.");
      await refresh().catch(() => {});
    } finally { pending = false; controls(); }
  });
  async function retryBuild(projectId, build) {
    if (pending || selected?.id !== projectId || !ready || !modelReady() || build.retriedBy || (build.imageUrl && !imageSupported())) return;
    const model = element("build-model").value;
    if (!confirm(`Retry this failed build with ${model}? This queues a new attempt using the latest successful source when it starts and counts toward your build limits. It may incur new model and build charges.`)) return;
    pending = true; controls(); error();
    try {
      const latest = selected.builds.find(item => item.status === "completed");
      await api(`/api/projects/${encodeURIComponent(projectId)}/builds/${encodeURIComponent(build.id)}/retry`, {
        method: "POST", body: JSON.stringify({ expectedBuild: latest?.id || null, model })
      });
      await refresh();
    } catch (problem) {
      error(problem.message + " Check saved builds before retrying again.");
      await refresh().catch(() => {});
    } finally { pending = false; controls(); }
  }
  async function cancelBuild(projectId, build) {
    if (pending || selected?.id !== projectId) return;
    const warning = build.status === "queued"
      ? "Cancel this queued build? If execution has started, it will be asked to stop."
      : "Cancel this running build? Model and build usage already incurred may still be charged.";
    if (!confirm(warning + " Other queued builds will remain queued and use the last successful source. Submission limits are not refunded.")) return;
    pending = true; revision++; controls(); error();
    try {
      await api(`/api/projects/${encodeURIComponent(projectId)}/builds/${encodeURIComponent(build.id)}/cancel`, { method: "POST", body: "{}" });
      revision++;
      await refresh();
    } catch (problem) {
      error(problem.message + " Refresh build status before trying again.");
      revision++;
      await refresh().catch(() => {});
    } finally { pending = false; controls(); }
  }
  async function openPreview(projectId, buildId, asset) {
    const current = { projectId, buildId, asset };
    preview = current;
    element("preview-title").textContent = asset.name;
    element("preview-status").textContent = "Loading preview...";
    element("website-frame").removeAttribute("src");
    element("preview-reload").disabled = true;
    if (!element("website-preview").open) element("website-preview").showModal();
    try {
      const result = await api(`/api/projects/${encodeURIComponent(projectId)}/builds/${encodeURIComponent(buildId)}/assets/${encodeURIComponent(asset.id)}/preview`, { method: "POST", body: "{}" });
      if (preview !== current) return;
      if (typeof result.url !== "string" || !result.url.startsWith("/preview/") || result.url.includes("\\")) throw new Error("Invalid preview address.");
      element("website-frame").src = result.url;
      element("preview-status").textContent = `Preview expires ${new Date(result.expiresAt).toLocaleTimeString()}`;
    } catch (problem) {
      if (preview === current) element("preview-status").textContent = problem.message;
    } finally {
      if (preview === current) element("preview-reload").disabled = false;
    }
  }
  element("preview-close").addEventListener("click", () => element("website-preview").close());
  element("website-preview").addEventListener("close", () => { preview = null; element("website-frame").removeAttribute("src"); });
  element("preview-reload").addEventListener("click", () => { if (preview) void openPreview(preview.projectId, preview.buildId, preview.asset); });
  async function deleteAsset(projectId, buildId, asset) {
    if (pending || selected?.id !== projectId || selected.activeBuild) return;
    if (!confirm(`Delete ${asset.name}? Only this download will be removed. Other assets, build history, and source for follow-up builds will be kept. This cannot be undone in the portal.`)) return;
    pending = true; revision++; controls(); error();
    try {
      await api(`/api/projects/${encodeURIComponent(projectId)}/builds/${encodeURIComponent(buildId)}/assets/${encodeURIComponent(asset.id)}`, { method: "DELETE" });
      revision++;
      await refresh();
    } catch (problem) {
      error(problem.message + " Refresh assets before trying again.");
      revision++;
      await refresh().catch(() => {});
    } finally { pending = false; controls(); }
  }
  element("build-model").addEventListener("change", () => { saveDraft(); controls(); });
  element("build-image-add").addEventListener("click", () => element("build-image-input").click());
  element("build-image-remove").addEventListener("click", removeAttachment);
  element("build-image-input").addEventListener("change", event => { const files = [...event.target.files]; event.target.value = ""; if (files.length) void attachFiles(files); });
  element("project-build-form").addEventListener("paste", event => {
    const files = [...(event.clipboardData?.files || [])];
    if (files.length) { event.preventDefault(); void attachFiles(files); }
  });
  element("project-build-form").addEventListener("dragover", event => { event.preventDefault(); if (!pending && selected) element("project-build-form").classList.add("dragging"); });
  element("project-build-form").addEventListener("dragleave", event => { if (!event.currentTarget.contains(event.relatedTarget)) event.currentTarget.classList.remove("dragging"); });
  element("project-build-form").addEventListener("drop", event => { event.preventDefault(); event.currentTarget.classList.remove("dragging"); void attachFiles([...event.dataTransfer.files]); });
  element("project-delete").addEventListener("click", async () => {
    if (!selected || pending || selected.activeBuild || !confirm(`Delete ${selected.title} and its assets?`)) return;
    pending = true; controls();
    try { await api(`/api/projects/${encodeURIComponent(selected.id)}`, { method: "DELETE" }); removeAttachment(); drafts.delete(selected.id); selected = null; revision++; element("build-prompt").value = ""; await refresh(); }
    catch (problem) { error(problem.message); }
    finally { pending = false; controls(); }
  });
  element("project-refresh").addEventListener("click", () => { void refresh().catch(problem => error(problem.message)); });
  for (const tab of ["builds", "assets"]) element(`${tab}-tab`).addEventListener("click", () => {
    for (const other of ["builds", "assets"]) { element(`${other}-tab`).setAttribute("aria-pressed", String(tab === other)); element(`${other}-panel`).hidden = tab !== other; }
  });
  window.addEventListener("focus", () => { void refresh().catch(problem => error(problem.message)); });
  void (async () => {
    if (!await session()) return;
    const status = await api("/api/projects/status"); ready = status.configured;
    models = status.models || [];
    defaultModel = status.defaultModel || "gpt-6-astra";
    element("build-model").replaceChildren();
    for (const model of models) {
      const option = text("option", model.id + (model.configured ? "" : " (unavailable)"));
      option.value = model.id; option.disabled = !model.configured;
      element("build-model").append(option);
    }
    element("build-model").value = defaultModel;
    element("project-readiness").textContent = ready ? "Build service ready" : status.message || "Build service unavailable";
    await refresh();
  })().catch(problem => error(problem.message));
})();