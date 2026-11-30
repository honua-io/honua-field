const assert = require("node:assert/strict");
const { join } = require("node:path");
const { chromium } = require("playwright");

const origin = "https://today.test";
const assets = {
  "/": ["index.html", "text/html"],
  "/today.css": ["today.css", "text/css"],
  "/today.js": ["today.js", "text/javascript"],
};
const viewports = [
  { width: 390, height: 844 },
  { width: 1024, height: 768 },
];

async function withPrototype(browser, viewport, run) {
  const page = await browser.newPage({ viewport });
  const errors = [];
  page.on("pageerror", error => errors.push(error));
  try {
    // Serve the prototype files at a stable origin so reloads exercise real browser storage.
    await page.route(origin + "/**", async route => {
      const asset = assets[new URL(route.request().url()).pathname];
      if (!asset) return route.fulfill({ status: 404 });
      const [file, contentType] = asset;
      await route.fulfill({ path: join(__dirname, file), contentType });
    });
    await page.goto(origin);
    await run(page);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
    assert.deepEqual(errors, []);
  } finally {
    await page.close();
  }
}

function readSession(page) {
  return page.evaluate(() => JSON.parse(localStorage.getItem("honua-field-today-practice-v1")));
}

async function checkRequest(browser, viewport, contract) {
  await withPrototype(browser, viewport, async page => {
    const byId = id => page.locator("#" + id);
    const controls = page.getByText("Prototype controls", { exact: true });
    const assertEvidence = async () => {
      assert.equal(await byId("request-title").inputValue(), "Repair hydrant cap");
      assert.equal(await byId("notes").inputValue(), "Synthetic note");
      assert.match(await byId("attachment").textContent(), /HY-104-request-sample.jpg/);
      assert.match(await byId("asset").textContent(), /HY-104 · 18 Oak Street/);
      assert.equal(await byId("evidence-status").isVisible(), contract === "title-only");
    };
    const readReceipts = async () => (await readSession(page)).receipts;

    if (viewport.width > 400) await byId("map-view").click();
    await page.locator('button[data-stop="HY-104"]:visible').click();
    await byId("request").click();
    await controls.click();
    await byId("request-contract").selectOption(contract);
    await byId("notes").fill("Synthetic note");
    await byId("photo").click();
    assert.equal(await byId("queue").isDisabled(), true);
    await byId("request-title").fill("Repair hydrant cap");

    await page.reload();
    await assertEvidence();
    assert.deepEqual(await readReceipts(), {});
    await byId("queue").click();
    await controls.click();
    await byId("response").selectOption("lost");
    await byId("retry").click();
    assert.match(await byId("record-status").textContent(), /Awaiting receipt/);
    const receiptsBeforeReload = await readReceipts();
    const receiptValues = Object.values(receiptsBeforeReload);
    assert.equal(receiptValues.length, 1);
    const [receipt] = receiptValues;
    assert.match(receipt, /^R-[0-9A-F]{8}$/);

    await page.reload();
    assert.match(await byId("record-status").textContent(), /Awaiting receipt/);
    await assertEvidence();
    await controls.click();
    await byId("request-contract").selectOption(contract === "title-only" ? "full" : "title-only");
    await byId("retry").click();
    const expectedStatus = contract === "title-only"
      ? "Request accepted · asset location used · receipt " + receipt
      : "Synced · receipt " + receipt;
    assert.equal(await byId("record-status").textContent(), expectedStatus);
    await assertEvidence();

    await page.reload();
    assert.equal(await byId("record-status").textContent(), expectedStatus);
    await assertEvidence();
    await controls.click();
    await byId("retry").click();
    assert.equal(await byId("record-status").textContent(), expectedStatus);
    assert.deepEqual(await readReceipts(), receiptsBeforeReload);
  });
  console.log("Passed", contract, "request at", viewport.width + "×" + viewport.height);
}

async function checkInspections(browser, viewport) {
  await withPrototype(browser, viewport, async page => {
    const byId = id => page.locator("#" + id);
    const controls = page.getByText("Prototype controls", { exact: true });
    const selectStop = id => page.locator(`button[data-stop="${id}"]:visible`).click();
    const status = () => byId("record-status").textContent();

    assert.equal(await byId("network").textContent(), "Working offline");
    const stops = await byId("list").getByRole("button").allTextContents();
    assert.equal(stops.length, 2);
    assert.match(stops[0], /1\. Oak Street hydrant.*High priority · Due 09:30/);
    assert.match(stops[1], /2\. Park Road gate valve.*Routine · Due 13:00/);
    await byId("map-view").click();
    await page.getByRole("button", { name: "Stop 1, Oak Street hydrant" }).click();
    assert.equal(await byId("asset").textContent(), "HY-104 · 18 Oak Street");
    assert.match(await byId("history").textContent(), /Cap seal replaced/);
    assert.equal(await byId("form-title").textContent(), "Asset inspection v7");
    await byId("notes").fill("Synthetic cap inspection");
    await byId("photo").click();
    await page.reload();
    assert.match(await status(), /Draft · saved on this device/);
    assert.equal(await byId("notes").inputValue(), "Synthetic cap inspection");
    assert.match(await byId("attachment").textContent(), /HY-104-inspect-sample.jpg/);
    await byId("queue").click();
    assert.match(await status(), /Queued · saved on this device/);
    const firstCommand = (await readSession(page)).records["HY-104/inspect"].command;
    assert.match(firstCommand, /^[0-9a-f]{32}$/);

    await controls.click();
    await byId("response").selectOption("lost");
    await byId("retry").click();
    assert.match(await status(), /Awaiting receipt/);
    const firstReceipt = (await readSession(page)).receipts[firstCommand];
    assert.match(firstReceipt, /^R-[0-9A-F]{8}$/);
    await page.reload();
    assert.match(await status(), /Awaiting receipt/);
    await controls.click();
    await byId("retry").click();
    assert.equal(await status(), "Synced · receipt " + firstReceipt);
    assert.deepEqual((await readSession(page)).receipts, { [firstCommand]: firstReceipt });

    await byId("offline").click();
    await selectStop("GV-218");
    await byId("notes").fill("Synthetic valve inspection");
    await byId("photo").click();
    await byId("queue").click();
    await byId("response").selectOption("reassigned");
    await byId("retry").click();
    await page.reload();
    assert.equal(await status(), "Reassigned · evidence kept for review");
    assert.equal(await byId("notes").inputValue(), "Synthetic valve inspection");
    assert.equal(await byId("notes").getAttribute("readonly"), "");
    assert.match(await byId("attachment").textContent(), /GV-218-inspect-sample.jpg/);
    assert.equal(await byId("queue").isVisible(), false);
    assert.deepEqual((await readSession(page)).receipts, { [firstCommand]: firstReceipt });

    await controls.click();
    await byId("offline").click();
    await byId("request").click();
    await byId("request-title").fill("Inspect valve seal");
    await byId("notes").fill("Separate synthetic request");
    await byId("photo").click();
    await byId("queue").click();
    await byId("retry").click();
    const session = await readSession(page);
    const request = session.records["GV-218/request"];
    assert.equal(request.status, "accepted");
    assert.equal(await status(), "Synced · receipt " + session.receipts[request.command]);
    assert.deepEqual(Object.keys(session.receipts).sort(), [firstCommand, request.command].sort());
    await byId("inspect").click();
    assert.equal(await status(), "Reassigned · evidence kept for review");
    assert.equal(await byId("notes").inputValue(), "Synthetic valve inspection");
    await selectStop("HY-104");
    assert.equal(await status(), "Synced · receipt " + firstReceipt);
    assert.equal(await byId("notes").inputValue(), "Synthetic cap inspection");
  });
  console.log("Passed inspection replay and reassignment at", viewport.width + "×" + viewport.height);
}

async function main() {
  const browser = await chromium.launch({ executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE });
  try {
    for (const viewport of viewports) {
      await checkInspections(browser, viewport);
      for (const contract of ["title-only", "full"]) {
        await checkRequest(browser, viewport, contract);
      }
    }
  } finally {
    await browser.close();
  }
}

main().catch(error => {
  console.error(error);
  process.exitCode = 1;
});
