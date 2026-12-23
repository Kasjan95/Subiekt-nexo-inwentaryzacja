import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { after, before, test } from "node:test";
import { startFixture } from "./http-fixture.mjs";

let fixture;
before(async () => { fixture = await startFixture(); });
after(async () => { await fixture?.close(); });

async function createCount() {
  const { state } = await fixture.collector("/counts", { data: { author: "Anna Testowa", warehouseId: 7 } });
  return "/counts/" + state.id;
}

function change(count, data, expected = 200) {
  return fixture.collector(count + "/changes", { data: { id: randomUUID(), ...data }, expected });
}

test("kolektor czeka na rozpoczęcie, a ponowiony skan liczy się raz", async () => {
  const { collector, manager, startInventory } = fixture;
  assert.equal((await collector("/activity")).active, false);
  await collector("/counts", { data: { author: "Anna Testowa", warehouseId: 7 }, expected: 409 });
  await startInventory();
  const count = await createCount();

  const scan = { id: randomUUID(), productId: 10, location: "A-01", increment: true };
  await collector(count + "/changes", { data: scan });
  const replay = await collector(count + "/changes", { data: scan });
  assert.deepEqual(replay.state.lines, [{ productId: 10, location: "A-01", quantity: 1 }]);

  const catalog = await collector(count + "/catalog");
  assert.deepEqual(catalog.map(item => item.sku), ["KARTON", "TASMA"]);
  assert(catalog.every(item => !Object.hasOwn(item, "expected")));
  await collector(count, { device: "abcdef012345467889abcdef01234567", expected: 404 });

  await manager("/activity/end", { data: {} });
  assert.equal((await collector("/activity")).active, false);
});

test("ponowne sprawdzenie otwiera do edycji wskazaną pozycję w konkretnej lokalizacji", async () => {
  const { collector, manager, startInventory } = fixture;
  await startInventory();
  const count = await createCount();
  await change(count, { productId: 10, location: "A-01", quantity: 2 });
  await change(count, { productId: 10, location: "B-02", quantity: 2 });
  await collector(count + "/submit", { data: {} });

  const target = { productId: 10, location: "A-01" };
  await manager(count + "/return", {
    data: { reason: "Sprawdź regał A-01", kind: "recheck", targets: [target] }, expected: 204
  });
  const { state } = await collector(count);
  assert.equal(state.status, "recheck");
  assert.deepEqual(state.review.targets, [target]);
  assert.equal(state.managerNote, "Sprawdź regał A-01");
  const [notification] = await collector("/counts?author=Anna%20Testowa");
  assert.equal(notification.review.id, state.review.id);

  const reviewId = state.review.id;
  await change(count, { reviewId, productId: 10, location: "B-02", quantity: 6 }, 409);
  await change(count, { reviewId, ...target, quantity: 3 });
  const submitted = await collector(count + "/submit", { data: { reviewId } });
  assert.equal(submitted.state.status, "submitted");
  assert.deepEqual((await manager(count)).lines.map(line => line.quantity), [5]);
});

test("ponowienie wysyłki zachowuje klucz i treść, a prywatne uwagi nie trafiają do IS", async () => {
  const { collector, manager, exports, startInventory } = fixture;
  await startInventory();
  const count = await createCount();
  const id = count.split("/").at(-1);
  await change(count, { productId: 10, location: "A-01", quantity: 3 });
  await change(count, { productId: 10, location: "B-02", quantity: 2 });
  await change(count, { privateNote: "Wiadomość tylko dla kierownika." });
  await collector(count + "/submit", { data: {} });
  assert.equal((await manager(count)).state.privateNote, "Wiadomość tylko dla kierownika.");

  const [failed] = await manager("/exports", { data: { ids: [id] } });
  assert(failed.error);
  const [sent] = await manager("/exports", { data: { ids: [id] } });
  assert.equal(sent.number, "IS 42/MAG");
  assert.equal(exports.length, 2);
  assert.equal(exports[0].key, id.replaceAll("-", ""));
  assert.deepEqual(exports[0], exports[1]);
  const payload = exports[1].payload;
  assert.deepEqual(payload.positions, [{ itemId: 10, quantity: 5 }]);
  assert.match(payload.notes, /A-01, B-02/);
  assert(!JSON.stringify(payload).includes("Wiadomość tylko dla kierownika."));
});

test("magazynierzy otwierają spisy ze wspólnego snapshotu, bez odpytywania Upsert API", async () => {
  const { collector, manager, erp, startInventory } = fixture;
  await manager("/activity/end", { data: {} });
  erp.requests.length = 0;
  const snapshot = await startInventory();
  assert.equal(snapshot.error, null);
  assert.equal(snapshot.products, 2);
  assert.equal(erp.requests.filter(path => path === "/Products/details").length, 2);

  erp.requests.length = 0;
  assert.deepEqual((await collector("/warehouses")).map(item => item.symbol), ["MAG"]);
  const counts = await Promise.all(Array.from({ length: 10 }, createCount));
  for (const count of counts) assert.equal((await collector(count + "/catalog")).length, 2);
  assert.deepEqual(erp.requests, []);
  await collector("/counts", { data: { author: "Anna Testowa", warehouseId: 99 }, expected: 404 });
});

test("kierownik aktualizuje stany bez zamykania inwentaryzacji", async () => {
  const { collector, manager, erp, snapshotReady, startInventory } = fixture;
  await startInventory();
  const activity = await manager("/activity");
  const before = await createCount();
  await change(before, { productId: 10, quantity: 5 });

  erp.stock = 9;
  erp.products.push({ id: 12, sku: "FOLIA", name: "Folia", ean: "5900000000003" });
  erp.detailsDelay = 150;
  await manager("/snapshot/refresh", { data: {}, expected: 202 });
  await manager("/snapshot/refresh", { data: {}, expected: 409 });
  const during = await createCount();
  assert.equal((await collector(during + "/catalog")).length, 2);
  assert.equal((await snapshotReady()).error, null);
  erp.detailsDelay = 0;

  assert.deepEqual(await manager("/activity"), activity);
  const after = await createCount();
  assert.equal((await collector(after + "/catalog")).length, 3);
  await change(after, { productId: 10, quantity: 5 });
  assert.equal((await manager(after)).lines[0].expected, 10);
  assert.equal((await manager(before)).lines[0].expected, 5);
});

test("nieudane pobranie zostawia poprzednie stany i nie rozpoczyna nowej inwentaryzacji", async () => {
  const { collector, manager, erp, snapshotReady, startInventory } = fixture;
  await startInventory();
  const { takenAt } = await manager("/snapshot");
  erp.failDetails = true;
  await manager("/snapshot/refresh", { data: {}, expected: 202 });
  const failed = await snapshotReady();
  assert(failed.error);
  assert.equal(failed.takenAt, takenAt);
  await createCount();

  await manager("/activity/end", { data: {} });
  assert((await startInventory()).error);
  assert.equal((await collector("/activity")).active, false);
  erp.failDetails = false;
  assert.equal((await startInventory()).error, null);
  assert.equal((await collector("/activity")).active, true);
});

test("zakończenie inwentaryzacji przerywa trwającą aktualizację", async () => {
  const { manager, erp, snapshotReady, startInventory } = fixture;
  await startInventory();
  erp.detailsDelay = 500;
  await manager("/snapshot/refresh", { data: {}, expected: 202 });
  await manager("/activity/end", { data: {} });
  assert((await snapshotReady()).error);
  erp.detailsDelay = 0;
  assert.equal((await manager("/activity")).active, false);
});
