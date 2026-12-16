import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { createServer } from "node:http";
import { access, mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { basename, dirname, join, resolve } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";

const root = fileURLToPath(new URL("../", import.meta.url));
const collectorDevice = "0123456789ab4def8123456789abcdef";
const adapterKey = "inventory-test-key";
const warehouse = { id: 7, symbol: "MAG", name: "Magazyn testowy" };
const configuration = { id: "c73e193b-4a2d-4cbd-9861-d6bf4ea55f30", symbol: "IS", isDefault: true };
const products = [
  { id: 10, sku: "TASMA", name: "Taśma", ean: "5900000000001" },
  { id: 11, sku: "KARTON", name: "Karton", ean: "5900000000002" }
];

export async function startFixture() {
  const assembly = resolve(root, "bin", "Release", "net10.0", "Upsert.Inwentaryzacja.dll");
  await access(assembly).catch(() => assert.fail("Najpierw wykonaj dotnet build -c Release."));
  const tempRoot = resolve(tmpdir());
  const dataPath = await mkdtemp(join(tempRoot, "upsert-iw-tests-"));
  const exports = [];
  let child;
  let childClosed;
  const adapter = createServer((request, response) => {
    serveAdapter(request, response, exports).catch(error => {
      response.destroy(error);
    });
  });

  async function close() {
    if (child) {
      if (child.exitCode === null && child.signalCode === null) child.kill();
      await childClosed;
    }
    if (adapter.listening)
      await new Promise((resolve, reject) => adapter.close(error => error ? reject(error) : resolve()));
    assert.equal(dirname(dataPath), tempRoot);
    assert.match(basename(dataPath), /^upsert-iw-tests-/);
    await rm(dataPath, { recursive: true, force: true });
  }

  try {
    const adapterPort = await listen(adapter);
    const [collectorPort, managerPort] = await allocatePorts();
    child = spawn("dotnet", [assembly], {
      cwd: root,
      env: {
        ...process.env,
        Inventory__DataPath: dataPath,
        Inventory__Demo: "false",
        Inventory__ApiKey: adapterKey,
        Inventory__AdapterUrl: `http://127.0.0.1:${adapterPort}/`,
        Inventory__CollectorPort: String(collectorPort),
        Inventory__ManagerPort: String(managerPort),
        Inventory__ProductPageSize: "2",
        Inventory__CountConfigurationId: configuration.id
      },
      stdio: ["ignore", "pipe", "pipe"]
    });
    childClosed = new Promise(resolve => child.once("close", resolve));
    let startupError;
    child.on("error", error => { startupError = error; });
    let log = "";
    for (const stream of [child.stdout, child.stderr])
      stream.on("data", chunk => { log = (log + chunk).slice(-6000); });
    const collector = client(collectorPort, "collector");
    const manager = client(managerPort, "manager");
    const deadline = Date.now() + 15000;
    while (Date.now() < deadline && !startupError && child.exitCode === null) {
      try {
        await collector("/activity");
        await manager("/activity");
        return { collector, manager, exports, close };
      } catch {
        await delay(80);
      }
    }
    throw new Error("Nie udało się uruchomić aplikacji testowej.\n" + (startupError ?? log));
  } catch (error) {
    await close();
    throw error;
  }
}

async function listen(server) {
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  return server.address().port;
}

async function allocatePorts() {
  const reservations = [createServer(), createServer()];
  try {
    return await Promise.all(reservations.map(listen));
  } finally {
    await Promise.all(reservations.map(server => new Promise(resolve => server.close(resolve))));
  }
}

function client(port, group) {
  return async (route, { data, expected = 200, device = collectorDevice } = {}) => {
    const response = await fetch(`http://127.0.0.1:${port}/api/${group}${route}`, {
      method: data === undefined ? "GET" : "POST",
      headers: { "Content-Type": "application/json", "X-Upsert-Request": "1", "X-Upsert-Device": device },
      body: data === undefined ? undefined : JSON.stringify(data),
      signal: AbortSignal.timeout(5000)
    });
    const body = await response.text();
    assert.equal(response.status, expected, `${group}${route}: ${body}`);
    return body ? JSON.parse(body) : undefined;
  };
}

async function serveAdapter(request, response, exports) {
  if (request.headers["x-api-key"] !== adapterKey)
    return reply(response, 401, {});
  const url = new URL(request.url, "http://localhost");
  switch (url.pathname) {
    case "/Warehouses": return reply(response, 200, [warehouse]);
    case "/Products":
      return reply(response, 200, url.searchParams.get("page") === "1" ? products : []);
    case "/Products/details":
      return reply(response, 200, {
        stocks: [{ warehouseSymbol: warehouse.symbol, availableStock: 4, reservedStock: 1 }],
        stockUnit: "szt."
      });
    case "/inventory-counts": {
      assert.equal(request.method, "POST");
      const chunks = [];
      for await (const chunk of request) chunks.push(chunk);
      const payload = JSON.parse(Buffer.concat(chunks).toString("utf8"));
      exports.push({ payload, key: request.headers["idempotency-key"] });
      if (exports.length === 1)
        return reply(response, 503, { detail: "Symulowana przerwa w komunikacji." });
      return reply(response, 201, { header: { id: 42, number: "IS 42/MAG" } });
    }
    default: return reply(response, 404, {});
  }
}

function reply(response, status, value) {
  response.writeHead(status, { "Content-Type": "application/json" });
  response.end(JSON.stringify(value));
}
