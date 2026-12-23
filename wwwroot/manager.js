import { api, byId, element, number, setMessage, statusLabel, time } from "./shared.js";

const $ = byId;
const path = "/api/manager";
const selected = new Set();
let active;
let sending = false;
let viewing;
let loading = 0;
let returnReview;
let activity;
let activityBusy = false;
let snapshot;
let watching = false;
let deleteReview;
const exportable = status => ["submitted", "failed", "sending"].includes(status);

function batchButton() {
  $("export-batch").disabled = sending || selected.size === 0;
  $("export-batch").textContent = selected.size ? `Wyślij zaznaczone (${selected.size})` : "Wyślij zaznaczone";
}

async function refresh() {
  const counts = await api(path + "/counts");
  const allowed = new Set(counts.filter(count => exportable(count.status)).map(count => count.id));
  for (const id of selected) if (!allowed.has(id)) selected.delete(id);
  const queue = $("queue");
  queue.replaceChildren();
  for (const count of counts) {
    const row = element("div", "", "entry");
    const choose = element("input");
    choose.type = "checkbox";
    choose.checked = selected.has(count.id);
    choose.disabled = !allowed.has(count.id) || sending;
    choose.setAttribute("aria-label", `Zaznacz spis · ${count.author} · ${time.format(new Date(count.createdAt))}`);
    choose.addEventListener("change", () => {
      if (choose.checked) selected.add(count.id);
      else selected.delete(count.id);
      batchButton();
    });
    const details = element("button", "", "entry-button");
    details.type = "button";
    details.dataset.count = count.id;
    details.setAttribute("aria-current", String(active === count.id));
    details.append(element("strong", count.author), element("small",
      `${count.warehouse} · ${count.positions} poz. · ${statusLabel[count.status]} · ${time.format(new Date(count.createdAt))}`));
    details.addEventListener("click", () => run(() => openCount(count.id)));
    row.append(choose, details);
    queue.append(row);
  }
  if (!counts.length) queue.append(element("p", "Spisy pojawią się w tym miejscu.", "empty"));
  batchButton();
}

async function openCount(id) {
  const version = ++loading;
  const review = await api(path + "/counts/" + id);
  if (version !== loading) return;
  active = id;
  viewing = review;
  for (const button of $("queue").querySelectorAll("[data-count]")) {
    button.setAttribute("aria-current", String(button.dataset.count === id));
  }
  $("detail").hidden = false;
  $("detail-empty").hidden = true;
  $("detail-author").textContent = review.state.author;
  $("detail-status").textContent = statusLabel[review.state.status];
  $("detail-meta").textContent = `${review.warehouse.symbol} · Stan z ${time.format(new Date(review.takenAt))}`;
  $("detail-locations").hidden = !review.state.locations?.length;
  $("detail-locations").textContent = review.state.locations?.join(" · ") || "";
  const notice = $("detail-note");
  const targets = review.state.review?.targets;
  const scope = targets?.length ? `Wybrane pozycje (${targets.length})` : "Cały spis";
  notice.textContent = review.state.documentNumber || review.state.exportError ||
    (review.state.managerNote ? `${scope}\n${review.state.managerNote}` : "");
  notice.hidden = !notice.textContent;
  notice.dataset.error = String(Boolean(review.state.exportError));
  $("detail-private-note").hidden = !review.state.privateNote;
  $("detail-private-text").textContent = review.state.privateNote || "";
  const body = $("review-lines");
  body.replaceChildren();
  const locations = new Map();
  for (const position of review.state.lines) {
    const items = locations.get(position.productId) || [];
    items.push(position);
    locations.set(position.productId, items);
  }
  for (const line of review.lines) {
    const row = element("tr");
    const product = element("td", line.name);
    product.append(element("small", line.sku));
    const entries = locations.get(line.productId);
    if (entries.length > 1 || entries[0].location) {
      product.append(element("small",
        entries.map(entry => (entry.location || "Bez lokalizacji") + " · " + number.format(entry.quantity)).join(" / ")));
    }
    const quantity = element("td", number.format(line.quantity) + (line.unit ? " " + line.unit : ""));
    const expected = element("td", number.format(line.expected));
    const delta = element("td", (line.difference > 0 ? "+" : "") + number.format(line.difference), line.difference ? "delta" : "match");
    row.append(product, quantity, expected, delta);
    body.append(row);
  }
  actionButtons();
}

function actionButtons() {
  $("export-one").hidden = !viewing || !exportable(viewing.state.status);
  $("export-one").disabled = sending;
  $("export-one").textContent = viewing?.state.status === "submitted" ? "Zatwierdź i wyślij" : "Ponów wysyłkę";
  $("return").hidden = viewing?.state.status !== "submitted";
  const canReview = activity?.active && (!viewing?.state.activityId || viewing.state.activityId === activity.id);
  $("return").disabled = sending || !canReview;
  $("delete-count").disabled = sending || ["sending", "failed"].includes(viewing?.state.status);
}

async function loadActivity() {
  snapshot = await api(path + "/snapshot");
  activity = await api(path + "/activity");
  $("activity-status").textContent = activity.active
    ? "Trwa od " + time.format(new Date(activity.startedAt))
    : activity.endedAt ? "Zakończona " + time.format(new Date(activity.endedAt)) : "Oczekuje na rozpoczęcie";
  $("activity-toggle").textContent = activity.active ? "Zakończ inwentaryzację" : "Rozpocznij inwentaryzację";
  $("activity-toggle").disabled = activityBusy || snapshot.running && snapshot.starting;
  $("snapshot-refresh").hidden = !activity.active;
  $("snapshot-refresh").disabled = snapshot.running;
  $("snapshot-status").textContent = snapshotText();
  $("snapshot-status").hidden = !$("snapshot-status").textContent;
  if (viewing) actionButtons();
  if (snapshot.running) void watchSnapshot();
}

function snapshotText() {
  if (snapshot.running) {
    return "Pobieranie produktów i stanów z Subiekta…" +
      (snapshot.total ? ` ${number.format(snapshot.loaded)} z ${number.format(snapshot.total)}` : "");
  }
  if (!activity.active) return "";
  return snapshot.takenAt
    ? `Stany z ${time.format(new Date(snapshot.takenAt))} · ${number.format(snapshot.products)} towarów`
    : "Brak pobranych produktów. Wybierz Aktualizuj stany.";
}

async function watchSnapshot() {
  if (watching) return;
  watching = true;
  try {
    while (snapshot.running) {
      await new Promise(resolve => setTimeout(resolve, 1000));
      await loadActivity().catch(() => {});
    }
  } finally { watching = false; }
  reportSnapshot();
}

function reportSnapshot() {
  if (snapshot.error) setMessage(snapshot.error, true);
  else setMessage(snapshot.starting ? "Inwentaryzacja rozpoczęta. Kolektory mogą liczyć."
    : "Zaktualizowano stany. Nowe spisy skorzystają z nowych danych.");
}

async function exportCounts(ids) {
  if (!ids.length || sending) return;
  sending = true;
  actionButtons();
  batchButton();
  setMessage("Wysyłanie spisów do Subiekta…");
  try {
    const results = await api(path + "/exports", { method: "POST", data: { ids } });
    const messages = results.map(result => result.number
      ? `Zapisano ${result.number}` : `Spis ${result.id.slice(0, 8)} · ${result.error}`);
    setMessage(messages.join("\n"), results.some(result => result.error));
  } finally {
    sending = false;
    await refresh();
    if (active) await openCount(active);
  }
}

async function run(action) {
  try { await action(); }
  catch (error) { setMessage(error.message, true); }
}

$("refresh").addEventListener("click", () => run(async () => {
  await loadActivity();
  await refresh();
  if (active) await openCount(active);
}));
$("activity-toggle").addEventListener("click", () => run(async () => {
  if (activityBusy) return;
  if (activity.active && !window.confirm("Zakończyć inwentaryzację i zamknąć edycję spisów na kolektorach?")) return;
  activityBusy = true;
  $("activity-toggle").disabled = true;
  try {
    const starting = !activity.active;
    setMessage();
    await api(path + (starting ? "/activity/start" : "/activity/end"), { method: "POST" });
    await loadActivity();
    if (starting && !snapshot.running) reportSnapshot();
  } finally {
    activityBusy = false;
    $("activity-toggle").disabled = Boolean(snapshot?.running && snapshot.starting);
  }
}));
$("snapshot-refresh").addEventListener("click", () => run(async () => {
  $("snapshot-refresh").disabled = true;
  setMessage();
  try { await api(path + "/snapshot/refresh", { method: "POST" }); }
  finally { await loadActivity(); }
  if (!snapshot.running) reportSnapshot();
}));

$("delete-count").addEventListener("click", () => {
  deleteReview = viewing.state;
  const symbol = deleteReview.documentNumber;
  $("delete-summary").textContent = symbol
    ? `Ten spis został wysłany do Subiekta nexo. Usunięcie spisu z aplikacji pozostawi dokument ${symbol} w systemie. Dokument ${symbol} możesz usunąć bezpośrednio w Subiekcie nexo.`
    : deleteReview.author + " · " + time.format(new Date(deleteReview.createdAt));
  $("delete-error").hidden = true;
  $("delete-dialog").showModal();
});
$("delete-cancel").addEventListener("click", () => $("delete-dialog").close());
$("delete-form").addEventListener("submit", async event => {
  event.preventDefault();
  const submit = $("confirm-delete");
  if (submit.disabled) return;
  submit.disabled = true;
  const { id } = deleteReview;
  $("delete-error").hidden = true;
  try {
    await api(path + "/counts/" + id + "/delete", { method: "POST", data: { deleteInErp: false } });
  } catch (problem) {
    $("delete-error").textContent = problem.message;
    $("delete-error").hidden = false;
    return;
  } finally { submit.disabled = false; }
  $("delete-dialog").close();
  if (active === id) {
    active = null;
    viewing = null;
    $("detail").hidden = true;
    $("detail-empty").hidden = false;
  }
  setMessage("Usunięto spis z aplikacji.");
  await run(refresh);
});
$("export-batch").addEventListener("click", () => run(() => exportCounts([...selected])));
$("export-one").addEventListener("click", () => run(() => exportCounts([active])));
$("return").addEventListener("click", () => {
  returnReview = viewing;
  $("review-kind").value = "correction";
  $("review-scope").value = "whole";
  $("review-targets").hidden = true;
  $("return-error").hidden = true;
  $("reason").value = "";
  const products = new Map(viewing.lines.map(line => [line.productId, line]));
  const list = $("review-target-list");
  list.replaceChildren();
  for (const [index, line] of viewing.state.lines.entries()) {
    const product = products.get(line.productId);
    const checkbox = element("input");
    checkbox.type = "checkbox";
    checkbox.value = String(index);
    const label = element("label", "", "review-target");
    const detail = element("span");
    detail.append(element("strong", product.name),
      element("small", `${product.sku} · ${line.location || "Bez lokalizacji"} · ${number.format(line.quantity)}`));
    label.append(checkbox, detail);
    list.append(label);
  }
  $("return-dialog").showModal();
});
$("review-scope").addEventListener("change", () => {
  $("review-targets").hidden = $("review-scope").value !== "selected";
  $("return-error").hidden = true;
});
$("return-cancel").addEventListener("click", () => $("return-dialog").close());
$("return-form").addEventListener("submit", async event => {
  event.preventDefault();
  if ($("request-review").disabled) return;
  const state = returnReview.state;
  const targets = $("review-scope").value === "selected"
    ? [...$("review-target-list").querySelectorAll("input:checked")].map(box => {
      const { productId, location } = state.lines[Number(box.value)];
      return { productId, location };
    }) : null;
  const error = $("return-error");
  if (targets?.length === 0) {
    error.textContent = "Wybierz co najmniej jedną pozycję.";
    error.hidden = false;
    return;
  }
  $("request-review").disabled = true;
  error.hidden = true;
  try {
    await api(path + "/counts/" + state.id + "/return", {
      method: "POST", data: { reason: $("reason").value, kind: $("review-kind").value,
        targets, previousReviewId: state.review?.id }
    });
    $("return-dialog").close();
    setMessage("Zlecenie przekazano magazynierowi.");
    await run(async () => {
      await refresh();
      if (active === state.id) await openCount(state.id);
    });
  } catch (problem) {
    error.textContent = problem.message;
    error.hidden = false;
  } finally { $("request-review").disabled = false; }
});

$("adapter-form").addEventListener("submit", event => {
  event.preventDefault();
  run(async () => {
    $("adapter-connect").disabled = true;
    try {
      const result = await api(path + "/connection", { method: "POST", data: { apiKey: $("adapter-key").value } });
      $("adapter-key").value = "";
      $("adapter-connection").open = false;
      setMessage("Połączono z Upsert API. Dostępne magazyny: " + result.warehouses + ".");
    } finally { $("adapter-connect").disabled = false; }
  });
});

void run(async () => {
  await loadActivity();
  const connection = await api(path + "/connection");
  $("demo").hidden = !connection.demo;
  $("adapter-connection").hidden = connection.demo;
  $("adapter-connection").open = !connection.demo && !connection.hasKey;
  $("adapter-address").textContent = connection.address || "";
  await refresh();
});
