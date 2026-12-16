import { api, byId, element, number, setMessage, showMode, statusLabel, time } from "./shared.js";

const $ = byId;
const prefix = "/api/collector";
const device = localStorage.getItem("upsert-iw-device") || randomId();
localStorage.setItem("upsert-iw-device", device);
let database;
let activeKey;
let renderedLocations;
let renderedHistory;
let reviewToOpen;
let activity;
const call = (path, method, data) => api(prefix + path, { method, data, device });
let active;
let productIndex = new Map();
let barcodeIndex = new Map();
let draining;
let editing;
let mode = "auto";
let submitBusy = false;
let quantityBusy = false;
let queuedWrite = Promise.resolve();
const formatter = number;

function randomId() {
  const bytes = crypto.getRandomValues(new Uint8Array(16));
  bytes[6] = (bytes[6] & 15) | 64;
  bytes[8] = (bytes[8] & 63) | 128;
  return Array.from(bytes, value => value.toString(16).padStart(2, "0")).join("");
}

function changeId() {
  return randomId().replace(/^(.{8})(.{4})(.{4})(.{4})(.{12})$/, "$1-$2-$3-$4-$5");
}

function openDatabase(name) {
  return new Promise((resolve, reject) => {
    const request = indexedDB.open(name, 1);
    request.onupgradeneeded = () => request.result.createObjectStore("counts");
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(new Error("Pamięć spisów na urządzeniu jest niedostępna."));
  });
}

async function local(id, update, connection = database) {
  const db = await connection;
  return new Promise((resolve, reject) => {
    const transaction = db.transaction("counts", update ? "readwrite" : "readonly");
    const store = transaction.objectStore("counts");
    const request = id ? store.get(id) : store.getAll();
    let result;
    request.onsuccess = () => {
      result = update ? update(request.result) : request.result;
      if (update && result === null) store.delete(id);
      else if (update && result) store.put(result, id);
    };
    transaction.oncomplete = () => resolve(result);
    transaction.onabort = transaction.onerror = () => reject(new Error("Nie udało się zapisać danych na urządzeniu."));
  });
}

function setSync(level, label) {
  $("sync").dataset.level = level;
  $("sync").lastElementChild.textContent = label;
}

function isEditable(state) {
  return activityAllows(state) && (state.status === "draft" || requiresReview(state));
}

function activityAllows(state) {
  return activity?.active && (!state.activityId || state.activityId === activity.id);
}

async function loadActivity() {
  const previous = activity;
  activity = await call("/activity");
  $("start").hidden = !activity.active;
  $("activity-wait").hidden = activity.active;
  $("activity-wait").textContent = activity.endedAt
    ? "Inwentaryzacja została zakończona. Oczekiwanie na kierownika."
    : "Inwentaryzacja jeszcze się nie rozpoczęła. Oczekiwanie na kierownika.";
  if (previous?.id !== activity.id || previous?.active !== activity.active) {
    renderedHistory = null;
    if (active) render(await local(active));
  }
  if (activity.active && !previous?.active)
    void loadWarehouses();
}

function requiresReview(state) {
  return state.status === "returned" || state.status === "recheck";
}

function flagged(state, line) {
  return state.review?.targets.some(target =>
    target.productId === line.productId && target.location === line.location);
}

function canEditLine(state, line) {
  return isEditable(state) && (!state.review?.targets.length || flagged(state, line));
}

function optimistic(entry) {
  const state = { ...entry.view.state, lines: [...entry.view.state.lines] };
  const locations = new Set([...(state.locations || []), ...state.lines.map(line => line.location), state.location]);
  locations.delete("");
  for (const change of entry.pending) {
    if (change.privateNote !== undefined) {
      state.privateNote = change.privateNote;
      continue;
    }
    if (change.location) locations.add(change.location);
    if (change.productId === undefined) {
      state.location = change.location;
      continue;
    }
    const index = state.lines.findIndex(line => line.productId === change.productId && line.location === change.location);
    const quantity = change.increment ? (index < 0 ? 1 : state.lines[index].quantity + 1) : change.quantity;
    if (index >= 0) state.lines.splice(index, 1);
    if (quantity !== null) state.lines.push({ productId: change.productId, location: change.location, quantity });
  }
  state.locations = [...locations];
  return state;
}

function installIndex(catalog) {
  productIndex = new Map(catalog.map(product => [product.id, product]));
  barcodeIndex = new Map();
  for (const product of catalog) {
    for (const key of new Set([product.sku, product.ean].filter(Boolean).map(value => value.trim().toUpperCase()))) {
      if (!barcodeIndex.has(key)) barcodeIndex.set(key, []);
      barcodeIndex.get(key).push(product);
    }
  }
}

function render(entry) {
  if (!entry || entry.view.state.id !== active) return;
  const state = optimistic(entry);
  const editable = isEditable(state);
  $("home").hidden = true;
  $("count").hidden = false;
  $("count-controls").hidden = !editable;
  $("closed-count").hidden = !activity?.active || activityAllows(state) || !state.activityId;
  $("count-actions").hidden = !editable;
  $("submit-count").disabled = submitBusy || !state.lines.length;
  $("submit-label").textContent = requiresReview(state)
    ? "Prześlij ponownie" : "Wyślij do kierownika";
  $("count-warehouse").textContent = entry.view.warehouse.name;
  $("count-author").textContent = state.author + (state.documentNumber ? " · " + state.documentNumber : "");
  $("count-status").textContent = statusLabel[state.status];
  $("active-location").textContent = state.location || "Bez lokalizacji";
  renderLocations(state);
  const targets = state.review?.targets;
  const scope = targets?.length ? `Wybrane pozycje (${targets.length})` : "Cały spis";
  const instruction = requiresReview(state) && state.managerNote
    ? `${statusLabel[state.status]} · ${scope}\n${state.managerNote}` : "";
  if ($("manager-note").textContent !== instruction)
    $("manager-note").textContent = instruction;
  $("manager-note").hidden = !instruction;
  $("private-note").hidden = !editable && !state.privateNote;
  $("private-note-text").textContent = state.privateNote || "";
  $("private-note-text").hidden = !state.privateNote;
  $("edit-note").hidden = !editable;
  $("edit-note").disabled = submitBusy;
  $("edit-note").textContent = state.privateNote ? "Edytuj" : "Dodaj uwagi";
  const list = $("positions");
  const touched = new Set(entry.pending.map(change => change.productId));
  const matching = new Set(entry.view.matching.filter(id => !touched.has(id)));
  $("position-count").textContent = new Set(state.lines.map(line => line.productId)).size;
  list.replaceChildren();
  const lines = [...state.lines].reverse();
  if (requiresReview(state) && targets?.length)
    lines.sort((first, second) => Number(flagged(state, second)) - Number(flagged(state, first)));
  for (const line of lines) {
    const product = productIndex.get(line.productId);
    if (!product) continue;
    const row = element("div", "", "entry");
    const title = element("div");
    title.append(element("strong", product.name), element("small", product.sku + (line.location ? " · " + line.location : "")));
    if (requiresReview(state) && flagged(state, line))
      title.append(element("small", statusLabel[state.status], "review-flag"));
    const quantity = element("span", formatter.format(line.quantity), "amount");
    if (product.unit) quantity.append(element("small", " " + product.unit, "unit"));
    row.append(title, quantity);
    if (matching.has(line.productId)) {
      const mark = element("span", "✓", "match");
      mark.setAttribute("aria-label", "Zgodność ze stanem ewidencyjnym");
      row.append(mark);
    }
    if (canEditLine(state, line)) {
      const edit = element("button", "Zmień", "quiet");
      edit.type = "button";
      edit.setAttribute("aria-label", "Zmień ilość · " + product.name);
      edit.disabled = submitBusy;
      edit.addEventListener("click", () => {
        openQuantity(product, line.location, line.quantity);
      });
      row.append(edit);
    }
    list.append(row);
  }
  if (!list.childElementCount) list.append(element("p", "Zeskanuj pierwszy towar.", "empty"));
}

function renderLocations(state) {
  const locations = [...state.locations];
  if (!state.location || state.lines.some(line => !line.location))
    locations.unshift("");
  const signature = JSON.stringify([locations, state.location]);
  if (renderedLocations === signature) return;
  renderedLocations = signature;
  const list = $("count-locations");
  list.hidden = locations.length < 2;
  list.replaceChildren();
  for (const location of locations) {
    const button = element("button", location || "Bez lokalizacji", "location-option");
    button.type = "button";
    button.setAttribute("aria-pressed", String(location === state.location));
    button.title = button.textContent;
    button.addEventListener("click", () => run(async () => {
      if (submitBusy || !active) return;
      await addChanges([{ location }]);
      $("scan-code").focus();
    }));
    list.append(button);
  }
}

async function refreshHistory() {
  const name = $("author").value.trim();
  const list = $("history");
  if (!name) {
    renderedHistory = null;
    $("review-alert").hidden = true;
    list.replaceChildren(element("p", "Podaj imię i nazwisko, aby wyświetlić spisy z tego urządzenia.", "empty"));
    return;
  }
  let counts;
  try {
    counts = await call("/counts?author=" + encodeURIComponent(name));
  } catch {
    counts = (await local()).filter(entry => entry.view.state.author.toLowerCase() === name.toLowerCase())
      .map(entry => ({
        ...optimistic(entry), warehouse: entry.view.warehouse.symbol, positions: optimistic(entry).lines.length
      }));
  }
  if ($("author").value.trim() !== name) return;
  const pendingReviews = counts.filter(count => count.id !== active && requiresReview(count))
    .sort((first, second) => (second.review?.requestedAt || "").localeCompare(first.review?.requestedAt || ""));
  reviewToOpen = pendingReviews[0]?.id;
  const reviewMessage = pendingReviews.length
    ? `Spisy do poprawy lub ponownego sprawdzenia (${pendingReviews.length})` : "";
  if ($("review-alert-text").textContent !== reviewMessage)
    $("review-alert-text").textContent = reviewMessage;
  $("review-alert").hidden = !reviewToOpen;
  const signature = JSON.stringify(counts);
  if (signature === renderedHistory) return;
  renderedHistory = signature;
  list.replaceChildren();
  for (const count of [...counts].sort((first, second) => Number(requiresReview(second)) - Number(requiresReview(first)))) {
    const row = element("div", "", requiresReview(count) ? "entry review-flag" : "entry");
    const details = element("div");
    details.append(element("strong", count.warehouse + " · " + statusLabel[count.status]),
      element("small", time.format(new Date(count.createdAt)) + " · " + count.positions + " poz."
        + (count.documentNumber ? " · " + count.documentNumber : "")));
    const open = element("button", isEditable(count) ? "Wznów" : "Otwórz", "quiet");
    open.type = "button";
    open.addEventListener("click", () => run(() => openCount(count.id)));
    row.append(details, open);
    list.append(row);
  }
  if (!counts.length) list.append(element("p", "Nie ma jeszcze spisów na tym urządzeniu.", "empty"));
}

async function openCount(id, knownView) {
  let entry = await local(id);
  try {
    const view = knownView || await call("/counts/" + id);
    const catalog = entry?.catalog || await call("/counts/" + id + "/catalog");
    let legacy;
    if (!entry) {
      const oldDatabase = await openDatabase("upsert-iw");
      try { legacy = await local(id, undefined, oldDatabase); }
      finally { oldDatabase.close(); }
    }
    entry = await local(id, previous => ({ view, catalog, pending: previous?.pending || legacy?.pending || [] }));
  } catch (error) {
    if (!entry || error.status === 404) throw error;
    setSync("pending", "Brak połączenia");
  }
  active = id;
  if (reviewToOpen === id) $("review-alert").hidden = true;
  localStorage.setItem(activeKey, id);
  if (localStorage.getItem("upsert-iw-active") === id) localStorage.removeItem("upsert-iw-active");
  installIndex(entry.catalog);
  render(entry);
  if (isEditable(entry.view.state)) $("scan-code").focus();
  void sync();
}

function addChanges(changes) {
  const id = active;
  queuedWrite = queuedWrite.catch(() => {}).then(async () => {
    const entry = await local(id, previous => ({
      ...previous, pending: [...previous.pending, ...changes.map(change => ({
        ...change, id: changeId(), reviewId: previous.view.state.review?.id
      }))]
    }));
    render(entry);
    setSync("pending", "Czeka na zapis");
    void sync();
  });
  return queuedWrite;
}

function sync() {
  if (draining || !active) return draining;
  const id = active;
  draining = (async () => {
    let entry = await local(id);
    if (!entry?.pending.length || !activityAllows(entry.view.state)) {
      const view = await call("/counts/" + id);
      if (JSON.stringify(view) !== JSON.stringify(entry.view)) {
        entry = await local(id, previous => ({ ...previous, view }));
        render(entry);
      }
    }
    while (entry?.pending.length && activityAllows(entry.view.state)) {
      const change = entry.pending[0];
      setSync("pending", "Synchronizowanie");
      const view = await call("/counts/" + id + "/changes", "POST", change);
      entry = await local(id, previous => ({
        ...previous, view, pending: previous.pending.filter(item => item.id !== change.id)
      }));
      render(entry);
    }
    if (active === id) {
      if (entry?.pending.length)
        setSync("pending", "Niewysłane zmiany");
      else
        setSync(navigator.onLine ? "ok" : "pending", navigator.onLine ? "Zapisano" : "Bez połączenia");
    }
  })().catch(async error => {
    if (error.status === 404) {
      await local(id, () => null);
      if (active === id) {
        $("back").click();
        await refreshHistory();
        setMessage("Kierownik usunął ten spis.");
      }
      return;
    }
    const offline = !navigator.onLine || error instanceof TypeError;
    setSync(offline ? "pending" : "error", offline ? "Czeka na połączenie" : "Błąd synchronizacji");
    if (!offline) setMessage(error.message, true);
  }).finally(() => { draining = null; });
  return draining;
}

function setMode(value) {
  mode = value;
  $("mode-auto").setAttribute("aria-pressed", String(value === "auto"));
  $("mode-manual").setAttribute("aria-pressed", String(value === "manual"));
  $("scan-button").textContent = value === "manual" ? "Wpisz ilość" : "Dodaj";
  $("scan-code").focus();
}

function openQuantity(product, location, quantity) {
  editing = { productId: product.id, location };
  $("quantity-product").textContent = product.name;
  $("quantity-label").textContent = "Łączna ilość · " + (location || "bez lokalizacji");
  $("quantity-error").textContent = "";
  $("quantity-remove").hidden = quantity === undefined;
  $("quantity").value = quantity ?? "";
  $("quantity-dialog").showModal();
  $("quantity").select();
}

async function saveQuantity(quantity) {
  if (quantityBusy) return;
  quantityBusy = true;
  try {
    await addChanges([{ ...editing, quantity }]);
    $("quantity-dialog").close();
  } finally { quantityBusy = false; }
}

async function run(action) {
  try { await action(); }
  catch (error) { setMessage(error.message, true); }
}

$("author").value = localStorage.getItem("upsert-iw-author") || "";
$("author").addEventListener("change", () => {
  localStorage.setItem("upsert-iw-author", $("author").value.trim());
  run(refreshHistory);
});
$("refresh-counts").addEventListener("click", () => run(refreshHistory));
$("open-review").addEventListener("click", () => run(() => openCount(reviewToOpen)));
$("edit-note").addEventListener("click", () => run(async () => {
  if (submitBusy || !active) return;
  $("note-text").value = optimistic(await local(active)).privateNote || "";
  $("note-dialog").showModal();
}));
$("note-cancel").addEventListener("click", () => $("note-dialog").close());
$("note-form").addEventListener("submit", event => {
  event.preventDefault();
  run(async () => {
    await addChanges([{ privateNote: $("note-text").value.trim() }]);
    $("note-dialog").close();
  });
});
$("mode-auto").addEventListener("click", () => setMode("auto"));
$("mode-manual").addEventListener("click", () => setMode("manual"));
$("quantity-cancel").addEventListener("click", () => $("quantity-dialog").close());
$("quantity-remove").addEventListener("click", () => run(() => saveQuantity(null)));
$("location-cancel").addEventListener("click", () => $("location-dialog").close());
$("quantity-dialog").addEventListener("close", () => $("scan-code").focus());
$("location-dialog").addEventListener("close", () => $("scan-code").focus());

$("start").addEventListener("submit", event => {
  event.preventDefault();
  run(async () => {
    if (!activity?.active) return;
    const name = $("author").value.trim();
    if (!name) throw new Error("Podaj imię i nazwisko.");
    $("start-button").disabled = true;
    setMessage("Pobieranie katalogu i stanu magazynu…");
    try {
      localStorage.setItem("upsert-iw-author", name);
      const view = await call("/counts", "POST", { author: name, warehouseId: Number($("warehouse").value) });
      await openCount(view.state.id, view);
      const location = $("initial-location").value.trim();
      if (location) await addChanges([{ location }]);
      $("initial-location").value = "";
      setMessage();
    } finally { $("start-button").disabled = false; }
  });
});

$("back").addEventListener("click", () => run(async () => {
  active = undefined;
  localStorage.removeItem(activeKey);
  $("count").hidden = true;
  $("home").hidden = false;
  setMessage();
  await refreshHistory();
}));

$("scan-form").addEventListener("submit", event => {
  event.preventDefault();
  const code = $("scan-code").value.trim().toUpperCase();
  $("scan-code").value = "";
  run(async () => {
    if (submitBusy || !active || !code) return;
    const matches = barcodeIndex.get(code) || [];
    if (matches.length !== 1) {
      setMessage(matches.length ? "Kod jest wspólny dla kilku towarów. Użyj SKU: " + matches.map(p => p.sku).join(", ")
        : "Nie znaleziono towaru dla kodu " + code + ".", true);
      return;
    }
    await queuedWrite.catch(() => {});
    const entry = await local(active);
    const state = optimistic(entry);
    const [product] = matches;
    if (!canEditLine(state, { productId: product.id, location: state.location })) {
      setMessage("Kierownik wskazał inne pozycje lub lokalizacje do sprawdzenia.", true);
      return;
    }
    if (mode === "manual" && $("quantity-dialog").open) return;
    setMessage();
    if (mode === "auto") {
      await addChanges([{ productId: product.id, location: state.location, increment: true }]);
    } else {
      const current = state.lines.find(line => line.productId === product.id && line.location === state.location);
      openQuantity(product, state.location, current?.quantity);
    }
  });
});

$("quantity-form").addEventListener("submit", event => {
  event.preventDefault();
  const value = $("quantity").value.trim().replace(",", ".");
  if (!/^\d{1,9}(\.\d{1,4})?$/.test(value)) {
    $("quantity-error").textContent = "Wpisz poprawną ilość, np. 12 lub 1,5.";
    return;
  }
  run(() => saveQuantity(Number(value)));
});

$("change-location").addEventListener("click", () => {
  if (submitBusy || !active) return;
  $("location").value = "";
  $("location-dialog").showModal();
  $("location").focus();
});

$("location-form").addEventListener("submit", event => {
  event.preventDefault();
  run(async () => {
    const location = $("location").value.trim();
    if (!location) {
      $("location").value = "";
      $("location").reportValidity();
      return;
    }
    await addChanges([{ location }]);
    $("location-dialog").close();
  });
});

$("submit-count").addEventListener("click", () => run(async () => {
  if (submitBusy) return;
  submitBusy = true;
  const id = active;
  try {
    $("submit-count").disabled = true;
    await queuedWrite.catch(() => {});
    const reviewId = (await local(id)).view.state.review?.id;
    await sync();
    const entry = await local(id);
    if (entry.pending.length) throw new Error("Najpierw zsynchronizuj oczekujące zmiany.");
    const view = await call("/counts/" + id + "/submit", "POST", { reviewId });
    await local(id, previous => ({ ...previous, view }));
    setMessage("Spis został przekazany kierownikowi.");
  } finally {
    submitBusy = false;
    render(await local(id));
  }
}));

function refreshCollector() {
  if (!database || !navigator.onLine) return;
  void run(async () => {
    await loadActivity();
    if (active) void sync();
    if ($("author").value.trim()) await refreshHistory();
  });
}

window.addEventListener("online", refreshCollector);
window.addEventListener("offline", () => setSync("pending", "Bez połączenia"));
setInterval(refreshCollector, 5000);

async function loadWarehouses() {
  $("retry-warehouses").disabled = true;
  try {
    const warehouses = await call("/warehouses");
    const select = $("warehouse");
    select.options.length = 1;
    for (const warehouse of warehouses) {
      const option = element("option", warehouse.symbol + " · " + warehouse.name);
      option.value = warehouse.id;
      select.append(option);
    }
    $("retry-warehouses").hidden = true;
    if (!active) {
      setSync("ok", "Połączono");
      setMessage(warehouses.length ? "" : "Upsert API nie zwróciło żadnych magazynów.");
    }
  } catch (error) {
    $("retry-warehouses").hidden = false;
    if (!active) {
      setSync("error", "Brak dostępu do magazynów");
      setMessage(error.message, true);
    }
  } finally {
    $("retry-warehouses").disabled = false;
  }
}

$("retry-warehouses").addEventListener("click", () => void loadWarehouses());

void run(async () => {
  const { demo } = await showMode();
  const source = demo ? "demo" : "nexo";
  activeKey = "upsert-iw-active-" + source;
  database = openDatabase("upsert-iw-" + source);
  await database;
  await loadActivity();
  const remembered = localStorage.getItem(activeKey) || localStorage.getItem("upsert-iw-active");
  if (remembered) {
    try { await openCount(remembered); }
    catch (error) { if (error.status !== 404) setMessage(error.message, true); }
  }
  await refreshHistory();
});
