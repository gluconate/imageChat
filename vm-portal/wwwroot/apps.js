(() => {
  "use strict";
  const element = id => document.getElementById(id);
  const drafts = new Map();
  const maxImageBytes = 20 * 1024 * 1024;
  const targetLabels = { web: "Website", android: "Android debug APK", windows: "Windows desktop software (x64)" };
  let attachment = null, attachmentRevision = 0;
  let preview = null;
  let sharing = null, shareBusy = false;
  let models = [], defaultModel = "gpt-6.1-sol";
  let quota = null;
  let mentionOptions = [], mentionIndex = 0, mentionStart = -1;
  let account = null, selected = null, projects = [], ready = false, pending = false, timer = null, revision = 0;
  const states = { queued: "Queued", generating: "Generating source", building: "Building", cancelling: "Cancelling", cancelled: "Cancelled", completed: "Completed", failed: "Failed" };
  function error(message = "") { element("project-error").textContent = message; element("project-error").hidden = !message; }
  function text(tag, value, className) { const node = document.createElement(tag); node.textContent = value; if (className) node.className = className; return node; }
  function modelReady() { return models.some(model => model.id === element("build-model").value && model.configured); }
  function parsedMentions() {
    const prompt = element("build-prompt").value, result = [];
    let problem = "";
    for (let index = 0; index < prompt.length; index++) {
      if (prompt[index] !== "@" || (index > 0 && !/[\s([]/.test(prompt[index - 1]))) continue;
      const start = index, tail = prompt.slice(index);
      let matches = [], length = 0;
      if (tail.startsWith('@"')) {
        const quoted = tail.match(/^@("(?:\\.|[^"\\])*")/);
        if (!quoted) { problem = "Complete the project mention or choose a suggestion."; continue; }
        try { const title = JSON.parse(quoted[1]); matches = projects.filter(project => project.title.toUpperCase() === title.toUpperCase()); }
        catch { problem = "Invalid quoted project name."; continue; }
        length = quoted[0].length;
      } else if (tail.startsWith("@{")) {
        const token = tail.match(/^@\{([a-fA-F0-9]{32})\}/);
        if (!token) { problem = "Invalid project mention."; continue; }
        matches = projects.filter(project => project.id === token[1].toLowerCase()); length = token[0].length;
      } else {
        const candidates = projects.filter(project => tail.slice(1, project.title.length + 1).toUpperCase() === project.title.toUpperCase() &&
          (!tail[project.title.length + 1] || !/[\p{L}\p{N}_]/u.test(tail[project.title.length + 1]))).sort((left, right) => right.title.length - left.title.length);
        if (!candidates.length) continue;
        length = candidates[0].title.length + 1; matches = candidates.filter(project => project.title.length === length - 1);
      }
      index += length - 1;
      if (matches.length !== 1) { problem = matches.length ? "Ambiguous project name. Choose a suggestion." : "Referenced project is unavailable."; continue; }
      if (matches[0].id === selected?.id || !matches[0].canReference) { problem = "Mention another project with successful source."; continue; }
      result.push({ project: matches[0], start, end: start + length });
    }
    if (new Set(result.map(item => item.project.id)).size > 2) problem = "Reference up to two projects per message.";
    return { result, problem };
  }
  function hideMentions() {
    element("project-mentions").hidden = true; mentionOptions = []; mentionStart = -1;
    element("build-prompt").removeAttribute("aria-activedescendant");
  }
  function renderMentionReferences() {
    const mentions = parsedMentions(), seen = new Set();
    element("message-references").replaceChildren();
    for (const item of mentions.result) {
      if (seen.has(item.project.id)) continue;
      seen.add(item.project.id);
      const row = text("li", item.project.title), remove = text("button", "", "icon-button");
      remove.type = "button"; remove.title = `Remove mention of ${item.project.title}`; remove.setAttribute("aria-label", remove.title);
      remove.append(element("build-image-remove").querySelector("svg").cloneNode(true)); remove.disabled = pending;
      remove.addEventListener("click", () => {
        const field = element("build-prompt");
        for (const match of parsedMentions().result.filter(value => value.project.id === item.project.id).reverse()) field.setRangeText("", match.start, match.end, "end");
        saveDraft(); renderMentionReferences(); controls(); field.focus();
      });
      row.append(remove); element("message-references").append(row);
    }
    element("mention-status").hidden = !mentions.problem;
    element("mention-status").textContent = mentions.problem;
  }
  function chooseMention(project) {
    if (mentionStart < 0 || pending) return;
    const field = element("build-prompt"), duplicates = projects.filter(item => item.title.toUpperCase() === project.title.toUpperCase()).length > 1;
    const token = duplicates ? `@{${project.id}}` : "@" + JSON.stringify(project.title);
    if (field.value.length - (field.selectionStart - mentionStart) + token.length + 1 > field.maxLength) { error("Message is too long for this mention."); return; }
    field.setRangeText(token + " ", mentionStart, field.selectionStart, "end"); hideMentions();
    saveDraft(); renderMentionReferences(); controls(); field.focus();
  }
  function suggestMentions() {
    hideMentions();
    if (pending || !selected) return;
    const field = element("build-prompt"), before = field.value.slice(0, field.selectionStart);
    const match = before.match(/(?:^|[\s(\[])@([^@\n]{0,100})$/);
    if (!match || match[1].includes('"') || match[1].includes("{")) return;
    mentionStart = before.length - match[1].length - 1;
    mentionOptions = projects.filter(project => project.id !== selected.id && project.canReference && project.title.toUpperCase().includes(match[1].toUpperCase())).slice(0, 8);
    if (!mentionOptions.length) { hideMentions(); return; }
    mentionIndex = 0; const list = element("project-mentions"); list.replaceChildren(); list.hidden = false;
    mentionOptions.forEach((project, index) => {
      const row = document.createElement("li"), option = text("button", project.title);
      row.setAttribute("role", "presentation"); option.type = "button"; option.id = `project-mention-${index}`; option.tabIndex = -1;
      option.setAttribute("role", "option"); option.setAttribute("aria-selected", String(index === 0));
      option.append(text("small", `${targetLabels[project.target] || project.target} / ${project.id.slice(0, 8)}`));
      option.addEventListener("mousedown", event => event.preventDefault());
      option.addEventListener("click", () => chooseMention(project)); row.append(option); list.append(row);
    });
    field.setAttribute("aria-activedescendant", "project-mention-0");
  }
  function imageSupported() { return models.some(model => model.id === element("build-model").value && model.supportsImages === true); }
  function saveDraft() {
    if (selected) drafts.set(selected.id, { prompt: element("build-prompt").value, model: element("build-model").value, mode: element("request-mode").value, attachment });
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
    if (element("asset-share").open) element("asset-share").close();
    sharing = null; element("share-url").value = "";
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
    element("chat-images-link").hidden = account.chatImagesAllowed !== true;
    element("project-admin").hidden = account.role !== "admin";
    element("project-account-actions").hidden = false;
    return true;
  }
  const passwordDialog = element("project-password-dialog");
  const passwordForm = element("project-password-form");
  const passwordError = element("project-password-error");
  const passwordSave = element("project-password-save");
  const passwordClose = element("project-password-close");
  function signedOut() {
    clearDrafts();
    try { localStorage.removeItem("frame.activeChatId"); } catch { /* Storage is optional. */ }
    location.replace("/login");
  }
  element("project-logout").addEventListener("click", async event => {
    if (!confirm("Sign out? Unsent drafts in this tab will be cleared.")) return;
    const button = event.currentTarget;
    button.disabled = true;
    try { await api("/api/auth/logout", { method: "POST" }); signedOut(); }
    catch (problem) { error(problem.message); }
    finally { button.disabled = false; }
  });
  element("project-password-open").addEventListener("click", () => {
    passwordError.hidden = true;
    passwordDialog.showModal();
  });
  passwordClose.addEventListener("click", () => passwordDialog.close());
  passwordDialog.addEventListener("close", () => passwordForm.reset());
  passwordDialog.addEventListener("cancel", event => { if (passwordSave.disabled) event.preventDefault(); });
  passwordForm.addEventListener("submit", async event => {
    event.preventDefault();
    if (passwordSave.disabled) return;
    passwordSave.disabled = passwordClose.disabled = true;
    passwordError.hidden = true;
    try {
      await api("/api/auth/password", { method: "POST", body: JSON.stringify({
        currentPassword: element("project-current-password").value,
        newPassword: element("project-new-password").value
      }) });
      passwordDialog.close();
      signedOut();
    } catch (problem) {
      passwordError.textContent = problem.message;
      passwordError.hidden = false;
    } finally {
      passwordForm.reset();
      passwordSave.disabled = passwordClose.disabled = false;
    }
  });
  function controls() {
    const asking = element("request-mode").value === "question";
    element("request-mode").disabled = pending;
    element("build-prompt").placeholder = asking ? "Ask about this project, its source, or a previous result..." : selected?.target === "windows" ? "Describe your Windows software, or a change to this project..." : "Create an app, or describe a change to this project...";
    element("project-create").disabled = !ready || pending;
    element("build-prompt").disabled = !selected || pending;
    element("build-submit").disabled = !ready || !modelReady() || !selected || pending || !quota || !!parsedMentions().problem || (asking ? quota.questionsRemaining === 0 : quota.remaining === 0) || (!!attachment && !imageSupported());
    element("build-prompt").required = !attachment;
    element("build-image-input").disabled = !selected || pending || !imageSupported();
    element("build-image-add").disabled = element("build-image-input").disabled;
    element("build-image-remove").disabled = pending;
    element("build-image-limit").textContent = attachment && !imageSupported() ? "Remove image or choose an image-capable model." : "PNG / JPEG, up to 20 MB";
    element("build-submit").textContent = asking ? selected?.activeBuild ? "Queue question" : "Ask AI" : selected?.activeBuild ? "Queue follow-up" : "Generate build";
    element("build-model").disabled = !ready || pending;
    for (const button of document.querySelectorAll("[data-retry-build]"))
      button.disabled = !ready || !modelReady() || pending || !quota || (button.dataset.mode === "question" ? quota.questionsRemaining === 0 : quota.remaining === 0) || (button.dataset.hasImage === "true" && !imageSupported());
    for (const button of document.querySelectorAll("[data-cancel-build]"))
      button.disabled = pending;
    for (const button of document.querySelectorAll("[data-delete-asset]"))
      button.disabled = pending || !!selected?.activeBuild;
    for (const button of document.querySelectorAll("[data-share-asset]")) button.disabled = pending;
    const model = models.find(item => item.id === element("build-model").value);
    element("project-quota").textContent = quota ? `${quota.used} / ${quota.dailyLimit} app builds; ${quota.questionsUsed} / ${quota.questionDailyLimit} questions today. Resets ${new Date(quota.resetsAt).toUTCString()}.` : "App quota unavailable. Refresh projects to retry.";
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
      button.append(text("small", targetLabels[project.target] || project.target));
      button.addEventListener("click", () => { void select(project.id).catch(problem => error(problem.message)); });
      item.append(button); element("projects-list").append(item);
    }
  }
  function render() {
    element("project-title").textContent = selected?.title || "Select a project";
    const references = selected?.references || [];
    element("project-references").hidden = references.length === 0;
    element("project-references").textContent = references.length ? "Reference snapshots: " + references.map(reference => `${reference.title} (${targetLabels[reference.target] || reference.target}, build ${reference.buildId.slice(0, 8)})`).join("; ") : "";
    element("project-target-label").textContent = selected ? (targetLabels[selected.target] || selected.target).toUpperCase() : "BUILD WORKSPACE";
    element("build-prompt").placeholder = selected?.target === "windows" ? "Describe your Windows software, or a change to this project..." : "Create an app, or describe a change to this project...";
    element("project-builds").replaceChildren(); element("project-assets").replaceChildren();
    let count = 0;
    for (const build of selected?.builds || []) {
      const row = document.createElement("li"), meta = document.createElement("div"); meta.className = "build-meta";
      const status = build.mode === "question" && build.status === "generating" ? "Answering" : build.mode === "question" && build.status === "completed" ? "Answered" : states[build.status] || build.status;
      meta.append(text("strong", status), text("time", new Date(build.createdAt).toLocaleString()));
      meta.append(text("span", build.model || "Original configured model", "build-model"));
      meta.append(text("span", build.mode === "question" ? "Question / no assets" : "Asset build"));
      if (build.androidSigning) {
        const signing = text("span", `Android version ${build.androidSigning.versionCode} / project signing key`, "build-model");
        signing.title = `Certificate SHA-256: ${build.androidSigning.certificateSha256}`;
        meta.append(signing);
      }
      row.append(meta, text("p", build.prompt, "build-prompt"));
      if (build.imageUrl) {
        const image = document.createElement("img");
        image.src = `/api/projects/${encodeURIComponent(selected.id)}/builds/${encodeURIComponent(build.id)}/image`;
        image.alt = "Build reference image"; image.className = "build-reference"; image.loading = "lazy";
        row.append(image);
      }
      if (build.summary) row.append(text("p", build.summary, "build-summary"));
      if (build.references?.length) row.append(text("p", "Sources: " + build.references.map(reference => `${reference.title} / ${reference.buildId.slice(0, 8)}`).join("; "), "build-summary"));
      if (build.error) row.append(text("p", build.error, "build-error"));
      if (["queued", "generating", "building"].includes(build.status)) {
        const cancel = text("button", build.mode === "question" ? "Cancel question" : build.status === "queued" ? "Cancel queued build" : "Cancel build", "secondary-button build-cancel");
        cancel.type = "button"; cancel.dataset.cancelBuild = build.id;
        cancel.title = build.mode === "question" ? "Cancel this question" : build.status === "queued" ? "Cancel this queued build" : "Stop this running build";
        const projectId = selected.id;
        cancel.addEventListener("click", () => { void cancelBuild(projectId, build); });
        row.append(cancel);
      }
      if (build.status === "failed" && !build.retriedBy) {
        const retry = text("button", build.mode === "question" ? "Retry question" : "Retry build", "secondary-button build-retry");
        retry.type = "button"; retry.dataset.retryBuild = build.id;
        retry.dataset.mode = build.mode || "build";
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
        const share = document.createElement("button");
        share.type = "button"; share.className = "icon-button"; share.dataset.shareAsset = asset.id;
        share.title = `Share ${asset.name}`; share.setAttribute("aria-label", share.title);
        const shareIcon = document.createElementNS("http://www.w3.org/2000/svg", "svg"); shareIcon.classList.add("icon"); shareIcon.setAttribute("aria-hidden", "true");
        const shareUse = document.createElementNS("http://www.w3.org/2000/svg", "use"); shareUse.setAttribute("href", "#i-share"); shareIcon.append(shareUse); share.append(shareIcon);
        share.addEventListener("click", () => { void openShare(projectId, build.id, asset); });
        actions.append(link, share, remove);
        item.append(info, actions); element("project-assets").append(item);
      }
    }
    element("asset-count").textContent = String(count);
    element("assets-empty").hidden = count > 0;
    element("builds-empty").hidden = !!selected?.builds.length;
    controls(); navigation(); renderMentionReferences();
  }
  async function refresh() {
    if (!await session()) return;
    quota = null;
    controls();
    const currentQuota = await api("/api/projects/quota");
    if (!Number.isInteger(currentQuota?.dailyLimit) || currentQuota.dailyLimit < 0 || !Number.isInteger(currentQuota.used) || currentQuota.used < 0 ||
        currentQuota.remaining !== Math.max(0, currentQuota.dailyLimit - currentQuota.used) || !Number.isInteger(currentQuota.questionsUsed) || currentQuota.questionsUsed < 0 ||
        !Number.isInteger(currentQuota.questionDailyLimit) || currentQuota.questionsRemaining !== Math.max(0, currentQuota.questionDailyLimit - currentQuota.questionsUsed) || Number.isNaN(Date.parse(currentQuota.resetsAt)))
      throw new Error("Invalid app quota response. Refresh before submitting.");
    quota = currentQuota;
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
    hideMentions();
    attachmentRevision++; attachment = drafts.get(id)?.attachment || null; element("build-image-input").value = ""; renderAttachment();
    element("build-prompt").value = drafts.get(id)?.prompt || "";
    element("build-model").value = drafts.get(id)?.model || defaultModel;
    element("request-mode").value = drafts.get(id)?.mode || "build";
    error(); render(); schedule();
  }
  element("new-project-form").addEventListener("submit", async event => {
    event.preventDefault(); if (pending || !ready) return;
    pending = true; controls(); error();
    try {
      const project = await api("/api/projects", { method: "POST", body: JSON.stringify({ title: element("project-name").value, target: element("project-target").value }) });
      saveDraft();
      selected = project; revision++; element("build-prompt").value = ""; element("project-name").value = "";
      hideMentions();
      attachmentRevision++; attachment = null; renderAttachment();
      element("build-model").value = defaultModel;
      element("request-mode").value = "build";
      await refresh();
    } catch (problem) { error(problem.message); }
    finally { pending = false; controls(); }
  });
  element("project-build-form").addEventListener("submit", async event => {
    event.preventDefault(); if (pending || !selected || !ready || !modelReady() || (attachment && !imageSupported())) return;
    pending = true; revision++; controls(); error();
    hideMentions();
    const id = selected.id;
    try {
      const latest = selected.builds.find(build => build.status === "completed" && build.mode !== "question");
      let body = JSON.stringify({ prompt: element("build-prompt").value, expectedBuild: latest?.id || null, model: element("build-model").value, mode: element("request-mode").value });
      if (attachment) {
        body = new FormData(); body.append("prompt", element("build-prompt").value);
        body.append("expectedBuild", latest?.id || ""); body.append("model", element("build-model").value);
        body.append("mode", element("request-mode").value);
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
    if (!confirm(build.mode === "question" ? `Retry this question with ${model}? It counts toward the question limit and may incur model charges, but will not generate assets.` : `Retry this failed build with ${model}? This queues a new attempt using the latest successful source when it starts and counts toward your build limits. It may incur new model and build charges.`)) return;
    pending = true; controls(); error();
    try {
      const latest = selected.builds.find(item => item.status === "completed" && item.mode !== "question");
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
  function shareControls() {
    element("share-create").disabled = shareBusy || !sharing;
    element("share-revoke").disabled = shareBusy || !sharing?.active;
    element("share-copy").disabled = shareBusy || !element("share-url").value;
    element("share-close").disabled = shareBusy;
    element("share-create").textContent = sharing?.active ? "Replace link" : "Create public link";
  }
  function shareError(message = "") { element("share-error").textContent = message; element("share-error").hidden = !message; }
  async function openShare(projectId, buildId, asset) {
    if (pending || shareBusy) return;
    const current = { path: `/api/projects/${encodeURIComponent(projectId)}/builds/${encodeURIComponent(buildId)}/assets/${encodeURIComponent(asset.id)}/share`, active: false };
    sharing = current; shareBusy = true;
    element("share-title").textContent = `Share / ${asset.name}`;
    element("share-url").value = ""; element("share-link-field").hidden = true;
    element("share-status").textContent = "Checking share status..."; shareError(); shareControls(); element("asset-share").showModal();
    try {
      const status = await api(current.path);
      if (sharing !== current) return;
      current.active = !!status.expiresAt;
      element("share-status").textContent = current.active ? `An existing link expires ${new Date(status.expiresAt).toLocaleString()}. Replace it to obtain a new link.` : "This asset has no active share link.";
    } catch (problem) { if (sharing === current) shareError(problem.message); }
    finally { shareBusy = false; shareControls(); }
  }
  element("share-create").addEventListener("click", async () => {
    if (shareBusy || !sharing) return;
    if (sharing.active && !confirm("Replace the existing link? The old link will stop working.")) return;
    const current = sharing; shareBusy = true; shareError(); shareControls();
    try {
      const link = await api(current.path, { method: "POST", body: "{}" });
      if (sharing !== current) return;
      if (!/^\/share\/[a-f0-9]{64}$/.test(link.url)) throw new Error("Invalid share URL. Reopen sharing to check status.");
      current.active = true;
      element("share-url").value = new URL(link.url, location.origin).href;
      element("share-link-field").hidden = false;
      element("share-status").textContent = `Link expires ${new Date(link.expiresAt).toLocaleString()}.`;
    } catch (problem) { if (sharing === current) shareError(problem.message); }
    finally { shareBusy = false; shareControls(); }
  });
  element("share-revoke").addEventListener("click", async () => {
    if (shareBusy || !sharing?.active || !confirm("Revoke this share link? Anyone using it will lose access.")) return;
    const current = sharing; shareBusy = true; shareError(); shareControls();
    try {
      await api(current.path, { method: "DELETE" });
      if (sharing !== current) return;
      current.active = false; element("share-url").value = ""; element("share-link-field").hidden = true;
      element("share-status").textContent = "Share link revoked.";
    } catch (problem) { if (sharing === current) shareError(problem.message); }
    finally { shareBusy = false; shareControls(); }
  });
  element("share-copy").addEventListener("click", async () => {
    if (!element("share-url").value) return;
    try { await navigator.clipboard.writeText(element("share-url").value); element("share-status").textContent = "Link copied."; }
    catch { element("share-url").focus(); element("share-url").select(); element("share-status").textContent = "Select and copy the link above."; }
  });
  element("share-close").addEventListener("click", () => { if (!shareBusy) element("asset-share").close(); });
  element("asset-share").addEventListener("cancel", event => { if (shareBusy) event.preventDefault(); });
  element("asset-share").addEventListener("close", () => { sharing = null; element("share-url").value = ""; element("share-link-field").hidden = true; });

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
  element("build-prompt").addEventListener("input", () => { saveDraft(); renderMentionReferences(); suggestMentions(); controls(); });
  element("build-prompt").addEventListener("click", suggestMentions);
  element("build-prompt").addEventListener("keydown", event => {
    if (event.isComposing || element("project-mentions").hidden) return;
    if (event.key === "Escape") { event.preventDefault(); hideMentions(); }
    else if (event.key === "ArrowDown" || event.key === "ArrowUp") {
      event.preventDefault(); mentionIndex = (mentionIndex + (event.key === "ArrowDown" ? 1 : -1) + mentionOptions.length) % mentionOptions.length;
      for (const [index, option] of [...element("project-mentions").querySelectorAll('[role="option"]')].entries()) option.setAttribute("aria-selected", String(index === mentionIndex));
      element("build-prompt").setAttribute("aria-activedescendant", `project-mention-${mentionIndex}`);
    } else if (event.key === "Enter" || event.key === "Tab") { event.preventDefault(); chooseMention(mentionOptions[mentionIndex]); }
  });
  document.addEventListener("click", event => { if (event.target !== element("build-prompt") && !element("project-mentions").contains(event.target)) hideMentions(); });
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
  element("request-mode").addEventListener("change", () => { saveDraft(); controls(); });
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
    defaultModel = status.defaultModel || "gpt-6.1-sol";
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