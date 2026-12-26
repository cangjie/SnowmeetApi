"use strict";

const board = document.querySelector("#board");
const connection = document.querySelector("#connection");
const refreshButton = document.querySelector("#refresh");
const refreshStatus = document.querySelector("#refresh-status");
const notice = document.querySelector("#notice");
const dialog = document.querySelector("#actions");
const actionBody = document.querySelector("#action-body");
const actionNotice = document.querySelector("#action-notice");
const time = new Intl.DateTimeFormat("zh-CN", {
  timeZone: "Asia/Shanghai", hour: "2-digit", minute: "2-digit", second: "2-digit"
});
const tableSort = new Intl.Collator("zh-CN", { numeric: true });
const categoryOrder = new Map([
  "凉菜", "炒菜", "烧烤", "主食", "酒水", "精酿啤酒", "白酒", "啤酒",
  "饮料", "咖啡", "特调饮品"
].map((category, index) => [category, index]));
const tableStatusLabels = { waiting: "未上菜", partial: "部分已上", served: "全部上齐" };
const stages = [
  ["pending", "待配菜"], ["prepared", "已配菜"], ["cooking", "炒制中"],
  ["ready", "已出菜"], ["served", "已上菜"], ["returned", "已退菜"]
];
let snapshot;
let state = "loading";
let preview = false;
let busy = false;
let holding = false; // 有人正按着菜品，先不重画，免得长按被打断
let collecting = false;
let request;
let timer;
let lastRender;
let nextExpiry = Infinity;
let selection;
let model = { tables: [], dishes: [] };

function element(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

function button(text, handler, className = "action", disabled = busy || state !== "ready") {
  const node = element("button", className, text);
  node.type = "button";
  node.disabled = disabled;
  node.addEventListener("click", handler);
  return node;
}

function field(max, label) {
  const input = element("input", "qty");
  Object.assign(input, {
    type: "number", inputMode: "decimal", min: "0", max: String(max), step: "any",
    value: String(max), disabled: busy || state !== "ready"
  });
  input.setAttribute("aria-label", label);
  return input;
}

function showNotice(text = "") {
  const target = dialog.open ? actionNotice : notice;
  target.textContent = text;
  target.hidden = !text;
}

function details(dish) {
  return [dish.specs, dish.attributes, dish.note].filter(Boolean).join(" · ");
}

function badge(stage, text) {
  return element("span", `stage ${stage}`, text);
}

function waitTime(openedAt) {
  const node = element("time", "wait-time");
  if (openedAt) {
    node.dateTime = openedAt;
    node.title = `开单 ${time.format(new Date(openedAt))}`;
  }
  return node;
}

function tick() {
  const now = Date.now();
  if (now >= nextExpiry) {
    lastRender = null;
    render();
    return;
  }
  for (const node of document.querySelectorAll(".wait-time")) {
    const opened = Date.parse(node.dateTime);
    const minutes = Math.max(0, Math.floor((now - opened) / 60000));
    const label = !Number.isFinite(opened) ? "开单时间未知" :
      minutes < 1 ? "已等 <1 分钟" : `已等 ${minutes} 分钟`;
    if (node.textContent !== label) node.textContent = label;
  }
}

function buildModel() {
  const tables = new Map();
  const tableStatuses = new Map((snapshot?.tables || []).map(table => [table.key, table]));
  const dishes = new Map();
  const now = Date.now();
  nextExpiry = Infinity;
  for (const order of snapshot?.orders || []) {
    if (!order.dishes.length) continue;
    const tableKey = order.tableNo || order.key;
    const summary = tableStatuses.get(tableKey);
    const table = tables.get(tableKey) || {
      key: tableKey, label: order.tableNo || "桌台待确认",
      status: summary?.status, waitingSince: summary?.waitingSince
    };
    for (const source of order.dishes) {
      const line = { ...source, served: 0, returned: 0 };
      for (const completion of source.completions || []) {
        const expiry = Date.parse(completion.expiresAt);
        if (!(expiry > now) || !["served", "returned"].includes(completion.status)) continue;
        nextExpiry = Math.min(nextExpiry, expiry);
        line[completion.status] += completion.quantity;
      }
      if (stages.every(([stage]) => line[stage] <= 0)) continue;
      if (snapshot?.tables && !summary && line.served > 0) table.status = "served";
      tables.set(tableKey, table);
      const key = line.dish.matchKey;
      const row = dishes.get(key) || { key, dish: line.dish, cells: new Map(), entries: [] };
      const entry = { order, table, line };
      const cell = row.cells.get(tableKey) || [];
      cell.push(entry);
      row.cells.set(tableKey, cell);
      row.entries.push(entry);
      dishes.set(key, row);
    }
  }
  return {
    tables: [...tables.values()].sort((a, b) => tableSort.compare(a.label, b.label)),
    dishes: [...dishes.values()]
  };
}

function totals(entries) {
  return stages.map(([key, label]) => [key, label, entries.reduce((sum, { line }) => sum + line[key], 0)])
    .filter(([, , count]) => count > 0);
}

function earliest(entries) {
  return entries.map(({ order }) => order.openedAt).filter(Boolean)
    .sort((a, b) => Date.parse(a) - Date.parse(b))[0];
}

const round = value => Math.round(value * 1000) / 1000;

// 这一格里某个状态下能动的菜；同桌分几次点的同一道菜一起算
function stepLines(entries, stage, reverse) {
  const lines = entries.map(({ line }) => line).filter(line => line[stage] > 0 &&
    (reverse || stage !== "ready" || line.canServe));
  return { lines, total: round(lines.reduce((sum, line) => sum + line[stage], 0)) };
}

function postStep(lines, stage, reverse, quantity) {
  const commands = [];
  let rest = quantity;
  for (const line of lines) {
    const take = Math.min(rest, line[stage]);
    if (take <= 0) break;
    commands.push({ action: reverse ? "rollback" : "advance", stage, portion: portion(line, take) });
    rest = round(rest - take);
  }
  return post("DishProgress", ...commands);
}

function dishStep(entries, stage, reverse) {
  if (busy || state !== "ready") return;
  const entry = entries.find(({ line }) => line[stage] > 0);
  if (!entry) return;
  const { line, table } = entry;
  if (stage === "returned") return showNotice("已退菜由美团更新。");
  if (reverse && stage === "pending") return showNotice(`${stageLabel(line.dish, stage)}已经是第一个状态。`);
  if (!reverse && stage === "served") return showNotice("这份菜已上桌，长按 3 秒可以回退。");
  const { lines, total } = stepLines(entries, stage, reverse);
  if (!lines.length) return showNotice("请先上这桌的凉菜。");
  if (stage === "prepared" && !reverse && line.dish.station === "unknown")
    return showNotice("请先确认这道菜的分类。");
  if (!reverse && total <= 1) {
    postStep(lines, stage, false, total);
    return;
  }

  // quantity 为空表示没改过：推进默认全部，回退默认一份
  selection = { step: true, undo: reverse, dishKey: line.dish.matchKey, tableKey: table.key, stage, quantity: null };
  notice.hidden = true;
  actionNotice.hidden = true;
  renderActions();
  dialog.showModal();
}

const holdTime = 3000; // 按住这么久才回退
const tapTime = 800; // 超过这么久松手就不算点击，免得没按够 3 秒反而推进一步

function bindGestures(node, entries, defaultStage) {
  let hold;
  let origin;
  let pressedAt = 0;
  let ignoreClick = false;
  const chooseStage = event => event.target.closest("[data-stage]")?.dataset.stage || defaultStage;
  const cancelHold = () => {
    if (!origin) return;
    clearTimeout(hold);
    hold = undefined;
    origin = undefined;
    holding = false;
    setTimeout(render, 100); // 等松手后的点击先处理完，再补画按住期间的更新
  };

  node.addEventListener("pointerdown", event => {
    if (!event.isPrimary || event.button !== 0) return;
    cancelHold();
    ignoreClick = false;
    origin = { x: event.clientX, y: event.clientY };
    pressedAt = Date.now();
    holding = true;
    const stage = chooseStage(event);
    hold = setTimeout(() => {
      ignoreClick = true;
      cancelHold();
      dishStep(entries, stage, true);
    }, holdTime);
  });
  node.addEventListener("pointermove", event => {
    if (origin && Math.hypot(event.clientX - origin.x, event.clientY - origin.y) > 20) {
      ignoreClick = true;
      cancelHold();
    }
  });
  node.addEventListener("pointerup", () => {
    if (origin && Date.now() - pressedAt > tapTime) {
      ignoreClick = true;
      showNotice("要回退请按住 3 秒。");
    }
    cancelHold();
  });
  for (const type of ["pointercancel", "pointerleave"]) node.addEventListener(type, cancelHold);
  node.addEventListener("click", event => {
    if (ignoreClick) {
      ignoreClick = false;
      if (event.detail !== 0) return;
    }
    dishStep(entries, chooseStage(event), false);
  });
  node.addEventListener("contextmenu", event => {
    event.preventDefault();
    if (ignoreClick || origin) return; // 触屏按住约半秒系统会发这个事件，仍要按满 3 秒
    ignoreClick = true;
    dishStep(entries, chooseStage(event), true);
  });
  node.addEventListener("keydown", event => {
    if (event.key !== "Enter" || !event.shiftKey) return;
    event.preventDefault();
    dishStep(entries, chooseStage(event), true);
  });
}

function matrixCell(row, table) {
  const entries = row.cells.get(table.key);
  if (!entries) return element("td", "empty-cell", "—");
  const cell = element("td", "filled-cell");
  const counts = totals(entries);
  const pending = entries.filter(({ line }) => line.pending + line.prepared + line.cooking + line.ready > 0);
  const control = element("div", `cell-button tone-${counts[0][0]}`);
  const defaultStage = counts.find(([key]) => !["served", "returned"].includes(key))?.[0] || counts[0][0];
  control.append(waitTime(earliest(pending.length ? pending : entries)));
  const labels = element("div", "cell-stages");
  for (const [key, , count] of counts) {
    const label = stageLabel(row.dish, key);
    const target = element("button", `stage stage-control ${key}`, `${label} ${count}`);
    target.type = "button";
    target.disabled = busy || state !== "ready";
    target.dataset.stage = key;
    target.setAttribute("aria-label", `${table.label}，${row.dish.name}，${label} ${count}`);
    labels.append(target);
  }
  control.append(labels);
  if (entries.some(({ line }) => line.ready > 0 && !line.canServe && line.dish.station === "cook")) {
    control.append(element("span", "cell-warning", "等凉菜"));
  }
  if (row.dish.station === "unknown") control.append(element("span", "cell-warning", "分类待确认"));
  bindGestures(cell, entries, defaultStage);
  cell.append(control);
  return cell;
}

function groupDishes(dishes) {
  const groups = new Map();
  for (const row of dishes) {
    const category = row.dish.category?.trim() || "";
    const rows = groups.get(category) || [];
    rows.push(row);
    groups.set(category, rows);
  }
  const rank = category => category ? (categoryOrder.get(category) ?? categoryOrder.size) : Infinity;
  return [...groups].sort(([first], [second]) =>
    rank(first) - rank(second) || tableSort.compare(first, second));
}

function dishRow(row, tables) {
  const tr = element("tr");
  const heading = element("th", "row-heading");
  heading.scope = "row";
  const { steps } = rowSteps(row);
  if (steps.length) {
    const name = button(row.dish.name, () => advanceRow(row.key), "dish-name dish-advance");
    name.setAttribute("aria-label", `${row.dish.name}，整行前进一步`);
    heading.append(name);
  } else heading.append(element("strong", "dish-name", row.dish.name));
  const description = details(row.dish);
  if (description) heading.append(element("div", "detail", description));
  const prepared = row.entries.reduce((sum, { line }) => sum + line.prepared, 0);
  if (row.dish.station === "cook" && !row.dish.makeAtOnce && row.entries.some(({ line }) => line.prepared || line.cooking)) {
    heading.append(button(prepared > 0 ? `炒制 · ${prepared}${row.dish.unit || "份"}已配` : "查看炒制",
      () => openActions(row.key), "batch-link", false));
  }
  tr.append(heading, ...tables.map(table => matrixCell(row, table)));
  return tr;
}

function renderMatrix() {
  const { tables, dishes } = model;
  if (!dishes.length) {
    const message = state === "loading" ? "正在读取未结算菜品…" : state === "ready"
      ? "当前无未结算菜品" : "暂未取得订单，页面会自动重试。";
    board.replaceChildren(element("p", "empty", message));
    return;
  }
  const table = element("table", "matrix");
  const header = element("tr");
  const corner = element("th", "row-heading", "菜品 / 桌号");
  corner.scope = "col";
  header.append(corner);
  for (const item of tables) {
    const heading = element("th", "column-heading");
    heading.scope = "col";
    heading.append(element("span", "table-number", item.label));
    if (tableStatusLabels[item.status]) {
      heading.classList.add(`table-${item.status}`);
      heading.append(element("span", "table-status", tableStatusLabels[item.status]));
      if (item.status !== "served") heading.append(waitTime(item.waitingSince));
    }
    header.append(heading);
  }
  table.createTHead().append(header);
  for (const [category, rows] of groupDishes(dishes)) {
    const body = table.createTBody();
    const title = element("tr", "category-title");
    const heading = element("th");
    heading.colSpan = tables.length + 1;
    heading.scope = "rowgroup";
    heading.append(element("span", "category-label", category || "未分类"));
    title.append(heading);
    body.append(title, ...rows.map(row => dishRow(row, tables)));
  }
  board.replaceChildren(table);
}

function openActions(dishKey) {
  selection = { dishKey };
  notice.hidden = true;
  actionNotice.hidden = true;
  renderActions();
  if (!dialog.open) dialog.showModal();
}

// 酒水、饮料：待上菜 → 已上菜；烧烤：待制作 → 已出菜 → 已上菜
function stageLabel(dish, stage) {
  if (dish.serveAtOnce && stage === "pending") return "待上菜";
  if (dish.makeAtOnce && stage === "pending") return "待制作";
  return stages.find(([key]) => key === stage)[1];
}

function nextStage(dish, stage) {
  if (dish.serveAtOnce) return "已上菜";
  if (dish.makeAtOnce && stage !== "ready") return "已出菜";
  return { pending: "已配菜", prepared: dish.station === "cook" ? "炒制中" : "已出菜", cooking: "已出菜", ready: "已上菜" }[stage];
}

// 整行前进一步：各桌各状态的份数都走一步；凉菜没上、分类没定的先留着
function rowSteps(row) {
  const steps = [];
  const waiting = [];
  for (const [stage] of stages.slice(0, 4)) {
    for (const { table, line } of row.entries) {
      if (!(line[stage] > 0)) continue;
      const reason = stage === "ready" && !line.canServe ? "先上凉菜"
        : stage === "prepared" && line.dish.station === "unknown" ? "分类待确认" : "";
      (reason ? waiting : steps).push({ stage, label: stageLabel(line.dish, stage), table, line, reason });
    }
  }
  return { steps, waiting };
}

function postRow(steps) {
  return post("AdvanceRow", { steps: steps.map(({ stage, line }) => ({ stage, portion: portion(line, line[stage]) })) });
}

function advanceRow(dishKey) {
  if (busy || state !== "ready") return;
  const row = model.dishes.find(item => item.key === dishKey);
  const { steps } = row ? rowSteps(row) : { steps: [] };
  if (!steps.length) return;
  if (steps.length === 1 && steps[0].line[steps[0].stage] <= 1) {
    postRow(steps);
    return;
  }
  selection = { row: true, dishKey };
  notice.hidden = true;
  actionNotice.hidden = true;
  renderActions();
  dialog.showModal();
}

function renderRow(title, current) {
  const row = model.dishes.find(item => item.key === current.dishKey);
  title.textContent = row ? `${row.dish.name} · 整行前进一步` : "菜品已移出看板";
  const { steps, waiting } = row ? rowSteps(row) : { steps: [], waiting: [] };
  if (!steps.length) {
    actionBody.replaceChildren(element("p", "empty", "当前没有可操作份数"));
    return;
  }
  const unit = row.dish.unit || "份";
  const block = element("article", "action-block");
  // 同一桌同一状态的合成一行
  const groups = new Map();
  for (const item of [...steps, ...waiting]) {
    const key = JSON.stringify([item.table.key, item.stage, item.reason]);
    const group = groups.get(key) || { ...item, count: 0 };
    group.count = round(group.count + item.line[item.stage]);
    groups.set(key, group);
  }
  for (const { table, stage, label, line, reason, count } of
    [...groups.values()].sort((a, b) => tableSort.compare(a.table.label, b.table.label))) {
    const entry = element("div", "step-row");
    entry.append(element("strong", "", `${table.label} · ${count} ${unit}`),
      element("span", reason ? "cell-warning" : "", reason ? `${label}，${reason}，这次不动` : `${label} → ${nextStage(line.dish, stage)}`));
    block.append(entry);
  }
  const total = round(steps.reduce((sum, { line, stage }) => sum + line[stage], 0));
  const footer = element("div", "batch-footer");
  footer.append(button(`确定，前进 ${total} ${unit}`, async () => {
    const ok = await postRow(steps);
    if (ok && selection === current) dialog.close();
  }));
  actionBody.replaceChildren(block, footer);
}

function portion(line, quantity) {
  return { dishKey: line.dish.key, quantity, version: line.version };
}

function batchActions(row) {
  const result = [];
  const keys = new Set(row.entries.map(({ line }) => line.dish.key));
  for (const batch of snapshot?.batches || []) {
    if (!batch.portions.some(entry => keys.has(entry.dishKey))) continue;
    const block = element("article", "action-block");
    const header = element("div", "step-row");
    header.append(badge("cooking", "炒制中"), button("出锅完成", () => post("CookBatch", { batchId: batch.id })));
    block.append(header);
    for (const entry of batch.portions) {
      const line = element("div", "step-row");
      line.append(element("strong", "", entry.tableNo || "桌台待确认"),
        element("span", "", `${entry.quantity}${batch.unit || "份"}`));
      block.append(line);
    }
    result.push(block);
  }

  const prepared = row.entries.filter(({ line }) => line.prepared > 0)
    .sort((a, b) => Number(b.line.canServe) - Number(a.line.canServe));
  if (prepared.length) {
    const block = element("article", "action-block");
    block.append(element("p", "batch-instruction", "选要下锅的份数，跳过的桌填 0。"));
    const fields = prepared.map(({ table, line }) => {
      const entry = element("div", "step-row");
      const info = element("div");
      info.append(element("strong", "", table.label),
        element("p", "detail", `已配 ${line.prepared}${line.dish.unit || "份"} · ${line.canServe ? "可上热菜" : "凉菜未上"}`));
      const input = field(line.prepared, `${table.label}下锅份数`);
      entry.append(info, input);
      block.append(entry);
      return { line, input };
    });
    const footer = element("div", "batch-footer");
    footer.append(button("按所选份数开炒", () => {
      if (fields.some(({ line, input }) => !(input.valueAsNumber >= 0 && input.valueAsNumber <= line.prepared))) {
        return showNotice("请输入有效份数。");
      }
      const portions = fields.filter(({ input }) => input.valueAsNumber > 0)
        .map(({ line, input }) => portion(line, input.valueAsNumber));
      if (!portions.length) return showNotice("至少选一份菜下锅。");
      post("CookBatch", { portions });
    }));
    block.append(footer);
    result.push(block);
  }
  return result;
}

function renderStep(title, current) {
  const { stage, undo } = current;
  title.textContent = undo ? "确认回退" : "确认份数";
  const entries = model.dishes.find(row => row.key === current.dishKey)?.cells.get(current.tableKey) || [];
  const { lines, total } = stepLines(entries, stage, undo);
  if (!lines.length) {
    actionBody.replaceChildren(element("p", "empty", "当前没有可操作份数"));
    return;
  }
  const { dish } = lines[0];
  const cook = dish.station === "cook";
  const target = undo
    ? dish.serveAtOnce && stage === "served" ? "待上菜" : dish.makeAtOnce && stage === "ready" ? "待制作" : { prepared: "待配菜", cooking: "已配菜", ready: cook ? "炒制中" : "已配菜", served: "已出菜" }[stage]
    : nextStage(dish, stage);
  const unit = dish.unit || "份";
  const smallest = Math.min(1, total);
  const text = element("p", "dialog-message",
    `${entries[0].table.label} · ${dish.name}：从「${stageLabel(dish, stage)}」${undo ? "退回" : "改为"}「${target}」`);
  const input = field(total, undo ? "回退份数" : "推进份数");
  input.value = String(Math.min(total, current.quantity ?? (undo ? smallest : total)));
  input.addEventListener("input", () => { current.quantity = input.valueAsNumber || null; });
  const change = delta => {
    const next = Math.min(total, Math.max(smallest, round((input.valueAsNumber || 0) + delta)));
    current.quantity = next;
    input.value = String(next);
  };
  const minus = button("−", () => change(-1), "action qty-step");
  const plus = button("+", () => change(1), "action qty-step");
  minus.setAttribute("aria-label", "减一份");
  plus.setAttribute("aria-label", "加一份");
  const picker = element("div", "qty-picker");
  picker.append(minus, input, plus, element("span", "", `${unit}，共 ${total} ${unit}`));
  const footer = element("div", "batch-footer");
  footer.append(button(undo ? "确认回退" : "确定", async () => {
    const quantity = round(input.valueAsNumber);
    if (!(quantity > 0 && quantity <= total)) return showNotice(`请输入有效份数，最多 ${total}。`);
    const ok = await postStep(lines, stage, undo, quantity);
    if (ok && selection === current) dialog.close();
  }));
  actionBody.replaceChildren(text, picker, footer);
}

function renderActions() {
  if (!selection) return;
  const title = document.querySelector("#action-title");
  dialog.classList.toggle("undo-gesture", Boolean(selection.undo));
  dialog.querySelector("form button").textContent = selection.undo ? "取消" : "关闭";
  if (selection.step) return renderStep(title, selection);
  if (selection.row) return renderRow(title, selection);
  const row = model.dishes.find(item => item.key === selection.dishKey);
  title.textContent = row?.dish.name || "菜品已移出看板";
  const controls = row ? batchActions(row) : [];
  actionBody.replaceChildren(...(controls.length ? controls : [element("p", "empty", "当前没有可操作份数")]));
}

function render() {
  if (holding) return;
  const collectedAt = snapshot?.lastSuccessfulCollectionAt;
  const collected = collectedAt ? ` · 采集 ${time.format(new Date(collectedAt))}` : "";
  connection.className = `connection ${state}`;
  connection.textContent = (state === "ready" ? (preview ? "演示数据" : "美团已连接") :
    state === "loading" ? "正在连接美团" : snapshot?.orders.length ? "数据未更新" : "暂未取得订单") + collected;
  const signature = JSON.stringify([busy, state, snapshot?.orders, snapshot?.batches, snapshot?.tables]);
  if (signature === lastRender) return;
  lastRender = signature;
  model = buildModel();
  document.querySelector("#summary").textContent = model.tables.length
    ? `${model.tables.length} 桌 · ${model.dishes.length} 道菜品` : "";
  renderMatrix();
  if (dialog.open) renderActions();
  tick();
}

async function refresh() {
  if (request || collecting) return request;
  clearTimeout(timer);
  request = (async () => {
    try {
      const result = await fetch("/api/Kds/Orders", { cache: "no-store", signal: AbortSignal.timeout(14000) });
      if (!result.ok) throw new Error();
      const next = await result.json();
      preview = result.headers.get("X-Kds-Preview") === "fixture";
      state = next.state;
      if (!snapshot || state === "ready") snapshot = next;
    } catch {
      state = "unavailable";
    } finally {
      render();
      if (!collecting) timer = setTimeout(refresh, 10000);
    }
  })();
  try { await request; } finally { request = null; }
}

function showRefreshStatus(kind, text) {
  refreshStatus.dataset.state = kind;
  refreshStatus.textContent = text;
  refreshStatus.hidden = false;
}

async function readRefreshRequest(url, options = {}) {
  const response = await fetch(url, { cache: "no-store", signal: AbortSignal.timeout(12000), ...options });
  if (!response.ok) throw new Error("刷新请求失败");
  return response.json();
}

async function refreshFromMeituan() {
  if (collecting) return;
  collecting = true;
  clearTimeout(timer);
  refreshButton.disabled = true;
  refreshButton.textContent = "抓取中…";
  showRefreshStatus("running", "正在从美团抓取最新订单，抓取完成后会更新看板。");

  const deadline = Date.now() + 265000;
  let outcome;
  try {
    if (request) await request;
    outcome = await readRefreshRequest("/api/Kds/Refresh", {
      method: "POST", headers: { "Content-Type": "application/json" }, body: "{}"
    });
    while (outcome.state === "running" && Date.now() < deadline) {
      await new Promise(resolve => setTimeout(resolve, 2000));
      outcome = await readRefreshRequest(`/api/Kds/Refresh/${encodeURIComponent(outcome.id)}`);
    }
  } catch {
    outcome = { state: "failed", message: "暂时无法确认美团抓取结果，看板会继续自动更新。" };
  } finally {
    collecting = false;
    await refresh();
    refreshButton.disabled = false;
    refreshButton.textContent = "刷新";
  }

  if (outcome.state === "completed" && state === "ready") {
    showRefreshStatus("completed", "美团订单已刷新。");
  } else if (outcome.state === "completed") {
    showRefreshStatus("failed", "美团抓取已结束，暂未读取到最新订单，看板会继续自动更新。");
  } else {
    showRefreshStatus("failed", outcome.message || "等待美团抓取超时，看板会继续自动更新。");
  }
}

async function post(endpoint, ...payloads) {
  if (busy || state !== "ready") return;
  busy = true;
  showNotice();
  render();
  let success = false;
  try {
    for (const payload of payloads) {
      const result = await fetch(`/api/Kds/${endpoint}`, {
        method: "POST", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ requestId: crypto.randomUUID(), ...payload }), signal: AbortSignal.timeout(14000)
      });
      success = result.ok;
      if (!result.ok) {
        const error = await result.json().catch(() => ({}));
        showNotice(error.message || "操作未完成，请刷新后再试。");
        break;
      }
    }
  } catch {
    success = false;
    showNotice("连接中断，正在重新读取菜品状态。");
  } finally {
    if (request) await request;
    busy = false;
    if (collecting) render();
    else await refresh();
  }
  return success;
}

document.querySelector("#legend").append(...stages.map(([key, label]) => badge(key, label)));
refreshButton.addEventListener("click", refreshFromMeituan);
document.addEventListener("visibilitychange", () => { if (!document.hidden) { tick(); refresh(); } });
dialog.addEventListener("contextmenu", event => {
  if (selection?.undo) event.preventDefault();
});
dialog.addEventListener("close", () => { selection = null; });
if (["#prep", "#cook", "#serve"].includes(location.hash)) history.replaceState(null, "", location.pathname + location.search);
setInterval(tick, 1000);
render();
refresh();
