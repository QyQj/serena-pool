import {byId, el, icon, action, replaceContent, tableCell, restoreFocus} from "./table.js";

const messages = __DASHBOARD_MESSAGES__;
const text = (key, ...values) => messages[key].replace(/\{(\d+)\}/g, (_, index) => String(values[index]));
const locale = document.documentElement.lang;
const clockFormat = new Intl.DateTimeFormat(locale, {timeStyle: "medium", hour12: false});
const dateFormat = new Intl.DateTimeFormat(locale, {dateStyle: "short"});
const timestampFormat = new Intl.DateTimeFormat(locale, {dateStyle: "medium", timeStyle: "medium"});
const durationFormat = new Intl.NumberFormat(locale, {style: "unit", unit: "millisecond", maximumFractionDigits: 0});
const clock = value => clockFormat.format(new Date(value));
const basename = path => path.split(/[\\/]/).filter(Boolean).at(-1) ?? path;
const states = {
  starting: text("DashboardStarting"), active: text("DashboardActive"),
  idle: text("DashboardIdle"), failed: text("DashboardWorkerFailed")
};
const callStates = {
  succeeded: text("DashboardCallSucceeded"), failed: text("DashboardCallFailed"),
  canceled: text("DashboardCallCanceled"), unknown: text("DashboardCallUnknown"),
  unverified: text("DashboardCallUnverified")
};
const detail = byId("detail"), callResponse = byId("call-response"), confirmDialog = byId("confirm");
const search = byId("search"), filter = byId("filter"), connection = byId("connection");
let workers = [], historyData, selected, version = "", activityVersion = "", syncing;

async function api(path, method = "GET") {
  const res = await fetch(path, {method, cache: "no-store"});
  if (res.status === 409) throw new Error(text("DashboardConflict"));
  if (!res.ok) throw new Error(text("DashboardHttpError", res.status));
  if (method === "GET") return res.json();
}

function renderWorkers() {
  const query = search.value.trim().toLocaleLowerCase();
  const rows = document.createDocumentFragment();
  for (const w of workers) {
    if (!w.workdir.toLocaleLowerCase().includes(query)) continue;
    const row = el("tr"), heading = el("th"), directory = el("div", undefined, "directory");
    heading.scope = "row";
    const name = el("div");
    name.title = w.workdir;
    name.append(el("span", basename(w.workdir), "basename"), el("span", w.workdir, "path mono"));
    directory.append(icon("folder"), name);
    heading.append(directory);
    const view = action(text("DashboardView"), "view-" + w.number, () => {
      selected = w.number;
      byId("detail-error").textContent = "";
      renderDetail();
      detail.showModal();
    }, "link");
    view.append(icon("chevron"));
    row.append(heading,
      tableCell(text("DashboardStatus"), el("span", states[w.state], "tag " + w.state)),
      tableCell(text("DashboardLeases"), w.leases.length),
      tableCell(text("DashboardQueue"), Number(w.running) + " / " + w.queued),
      tableCell(text("DashboardActions"), view));
    rows.append(row);
  }
  byId("empty").hidden = workers.length !== 0;
  byId("no-workers").hidden = !workers.length || !!rows.childElementCount;
  replaceContent(byId("rows"), rows);
}

function renderDetail() {
  const w = workers.find(item => item.number === selected);
  byId("detail-title").textContent = text("DashboardWorker", selected);
  const body = byId("detail-body");
  if (!w) {
    body.textContent = text("DashboardWorkerGone");
    return;
  }
  const fragment = document.createDocumentFragment(), info = el("dl");
  const status = el("dd");
  status.append(el("span", states[w.state], "tag " + w.state));
  info.append(el("dt", text("DashboardStatus")), status);
  for (const [label, value] of [
    ["DashboardWorkdir", w.workdir], ["DashboardPid", w.pid ?? "—"],
    ["DashboardStarted", timestampFormat.format(new Date(w.started))],
    ["DashboardRecycleAt", w.recycleAt && clock(w.recycleAt)], ["DashboardLastError", w.lastError]
  ]) {
    if (value) info.append(el("dt", text(label)), el("dd", value));
  }
  fragment.append(info);
  for (const lease of w.leases) {
    const item = el("div", undefined, "lease"), label = text("DashboardRelease");
    item.append(el("strong", text("DashboardLease", lease.number)), el("span", text("DashboardAcquired", clock(lease.acquired))),
      el("span", text("DashboardLastActivity", clock(lease.lastActivity))), action(label, "release-" + lease.number,
        () => change("/api/leases/" + lease.number, label, text("DashboardConfirmRelease", lease.number)), "warning"));
    fragment.append(item);
  }
  if (!w.running && w.queued === 0 && w.leases.length === 0) {
    const label = text("DashboardRecycle");
    fragment.append(action(label, "recycle-" + w.number,
      () => change("/api/workers/" + w.number, label, text("DashboardConfirmRecycle", w.number)), "warning"));
  }
  replaceContent(body, fragment);
}

function change(path, label, message) {
  byId("question").textContent = message;
  byId("proceed").textContent = label;
  confirmDialog.returnValue = "";
  confirmDialog.showModal();
  confirmDialog.onclose = async () => {
    if (confirmDialog.returnValue !== "confirm") return;
    byId("detail-error").textContent = "";
    try {
      await api(path, "DELETE");
      if (path === "/api/workers/" + selected) detail.close();
      await syncing;
      await refresh();
    } catch (err) {
      byId(detail.open ? "detail-error" : "notice").textContent = err.message;
    }
  };
}

function renderCalls() {
  if (!historyData) return;
  const expanded = new Set(Array.from(byId("call-rows").querySelectorAll("details[open] summary"), node => node.dataset.key));
  const rows = document.createDocumentFragment();
  for (const call of historyData.calls) {
    if (filter.value && call.status !== filter.value) continue;
    const row = el("tr"), heading = el("th"), time = el("time", clock(call.at));
    time.dateTime = call.at;
    time.append(el("small", dateFormat.format(new Date(call.at))));
    heading.scope = "row";
    heading.append(time);
    const name = el("details", undefined, "project"), summary = el("summary");
    summary.dataset.key = "dir-" + (call.responseId ?? call.at + "-" + call.lease);
    summary.title = call.workdir;
    summary.append(el("span", basename(call.workdir), "basename"), icon("chevron"));
    name.append(summary, el("span", call.workdir, "path mono"));
    name.open = expanded.has(summary.dataset.key);
    const tools = Object.entries(call.tools ?? {});
    if (call.replCalls) tools.unshift(["serena_repl", call.replCalls]);
    const invocations = el("div", undefined, "tools mono");
    for (const [tool, count] of tools) invocations.append(el("span", tool + " ×" + count));
    const response = action(undefined, "call-" + call.responseId, () => showCallResponse(call.responseId), "icon");
    response.title = text("DashboardResponseView");
    response.setAttribute("aria-label", response.title);
    response.append(icon("terminal"));
    row.append(heading, tableCell(text("DashboardWorkdir"), name),
      tableCell(text("DashboardCallLease"), "#" + call.lease),
      tableCell(text("DashboardStatus"), el("span", callStates[call.status], "tag " + call.status)),
      tableCell(text("DashboardCallDuration"), el("span", durationFormat.format(call.elapsedMs), "elapsed")),
      tableCell(text("DashboardReplTools"), tools.length ? invocations : "—"),
      tableCell(text("DashboardCallResponse"), call.responseId ? response : "—"));
    rows.append(row);
  }
  byId("calls-empty").hidden = historyData.calls.length > 0;
  byId("no-calls").hidden = !historyData.calls.length || !!rows.childElementCount;
  replaceContent(byId("call-rows"), rows);
}

function renderUsage({capacity, calls, replCalls = 0}) {
  const totals = new Map(), list = document.createDocumentFragment();
  let observed = 0;
  for (const call of calls) {
    if (!call.tools) continue;
    observed++;
    for (const [name, count] of Object.entries(call.tools)) totals.set(name, (totals.get(name) ?? 0) + count);
  }
  const ranked = [...totals].sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]));
  for (const [name, count] of ranked) {
    const item = el("li"), bar = el("meter");
    bar.max = ranked[0][1];
    bar.value = count;
    bar.setAttribute("aria-hidden", "true");
    item.append(el("code", name), el("strong", count), bar);
    list.append(item);
  }
  byId("usage-rows").replaceChildren(list);
  byId("call-summary").textContent = text("DashboardCallSummary", calls.length, capacity);
  byId("repl-count").textContent = replCalls;
  byId("usage-summary").hidden = calls.length === 0;
  byId("usage-summary").textContent = text("DashboardUsageSummary", observed, calls.length);
  byId("usage-empty").hidden = totals.size > 0;
}

async function showCallResponse(id) {
  const status = byId("call-response-status"), body = byId("call-response-body");
  status.textContent = text("DashboardCallResponseLoading");
  body.hidden = true;
  body.firstElementChild.textContent = "";
  callResponse.dataset.id = id;
  callResponse.showModal();
  try {
    const response = await api("/api/calls/" + encodeURIComponent(id));
    if (!callResponse.open || callResponse.dataset.id !== id) return;
    body.firstElementChild.textContent = response.text;
    body.hidden = response.text.length === 0;
    body.scrollTop = 0;
    status.textContent = response.truncated ? text("DashboardCallResponseTruncated")
      : body.hidden ? text("DashboardCallResponseEmpty") : "";
  } catch (err) {
    if (callResponse.open && callResponse.dataset.id === id) status.textContent = err.message;
  }
}

async function update() {
  try {
    const [data, activity] = await Promise.all([api("/api/workers"), api("/api/calls")]);
    const next = JSON.stringify(data);
    if (next !== version) {
      workers = data;
      byId("workers").textContent = workers.length;
      byId("leases").textContent = workers.reduce((n, w) => n + w.leases.length, 0);
      byId("running").textContent = workers.filter(w => w.running).length;
      byId("queued").textContent = workers.reduce((n, w) => n + w.queued, 0);
      renderWorkers();
      if (detail.open) renderDetail();
      version = next;
    }
    const nextActivity = JSON.stringify(activity);
    if (nextActivity !== activityVersion) {
      historyData = activity;
      renderCalls();
      renderUsage(activity);
      activityVersion = nextActivity;
    }
    if (connection.dataset.state !== "online") {
      byId("notice").textContent = "";
      connection.dataset.state = "online";
      connection.textContent = text("DashboardConnected");
    }
    byId("updated").textContent = clock(Date.now());
  } catch (err) {
    if (connection.dataset.state !== "failed") {
      connection.dataset.state = "failed";
      connection.textContent = text("DashboardFailed");
    }
    if (byId("notice").textContent !== err.message) byId("notice").textContent = err.message;
  }
}

function refresh() {
  return syncing ??= update().finally(() => { syncing = null; });
}

function setTheme(dark) {
  document.documentElement.dataset.theme = dark ? "dark" : "light";
  const button = byId("theme");
  button.title = text(dark ? "DashboardLight" : "DashboardDark");
  button.setAttribute("aria-label", button.title);
}

byId("host").textContent = location.host;
let dark = matchMedia("(prefers-color-scheme: dark)").matches;
try {
  const saved = localStorage.getItem("serena-pool-theme");
  if (saved) dark = saved === "dark";
} catch (error) { console.warn(error); }
setTheme(dark);
byId("theme").onclick = () => {
  setTheme(document.documentElement.dataset.theme !== "dark");
  try { localStorage.setItem("serena-pool-theme", document.documentElement.dataset.theme); }
  catch (error) { console.warn(error); }
};
for (const [value, label] of Object.entries(callStates)) filter.add(new Option(label, value));
search.oninput = renderWorkers;
filter.onchange = renderCalls;
detail.onclose = () => restoreFocus("rows", "view-" + selected);
callResponse.onclose = () => restoreFocus("call-rows", "call-" + callResponse.dataset.id);
byId("refresh").onclick = refresh;
document.addEventListener("visibilitychange", () => { if (!document.hidden) refresh(); });
setInterval(() => { if (!document.hidden) refresh(); }, 2500);
refresh();
