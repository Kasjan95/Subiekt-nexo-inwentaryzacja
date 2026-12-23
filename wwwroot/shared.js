export const byId = id => document.getElementById(id);
export const number = new Intl.NumberFormat("pl-PL", { maximumFractionDigits: 4 });
export const time = new Intl.DateTimeFormat("pl-PL", { dateStyle: "short", timeStyle: "short" });
export const statusLabel = {
  draft: "Roboczy", returned: "Do poprawy", recheck: "Do ponownego sprawdzenia", submitted: "Do zatwierdzenia",
  sending: "Wysyłanie", failed: "Brak potwierdzenia", sent: "Zapisany w Subiekcie"
};

export async function api(path, { method = "GET", data, device } = {}) {
  const headers = {};
  if (device) headers["X-Upsert-Device"] = device;
  if (method !== "GET") {
    headers["X-Upsert-Request"] = "1";
    headers["Content-Type"] = "application/json";
  }
  const response = await fetch(path, { method, headers, body: data === undefined ? undefined : JSON.stringify(data) });
  if (!response.ok) {
    const problem = await response.json().catch(() => null);
    const error = new Error(problem?.detail || `Błąd połączenia (${response.status}).`);
    error.status = response.status;
    throw error;
  }
  return [202, 204].includes(response.status) ? null : response.json();
}

export function setMessage(text = "", error = false) {
  const notice = byId("message");
  notice.textContent = text;
  notice.dataset.error = String(error);
  notice.hidden = !text;
}

export function element(tag, text = "", className = "") {
  const result = document.createElement(tag);
  result.textContent = text;
  if (className) result.className = className;
  return result;
}

export async function showMode() {
  const info = await api("/api/info");
  byId("demo").hidden = !info.demo;
  return info;
}
