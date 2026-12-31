// Prova facoltativa con Playwright e Chromium. Usa le due finestre reali
// dell'operatore e del Builder, con risposte FIN e API del popup simulate.
const assert = require("node:assert/strict");
const { chromium } = require("playwright");
const { readFileSync } = require("node:fs");
const path = require("node:path");
const ext = path.join(__dirname, "../../Chrome/FinLabels");
const catalog = readFileSync(path.join(__dirname, "../FinCache/catalog.js"), "utf8");

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.ABT_TEST_BROWSER });
  try {
    const context = await browser.newContext({ viewport: {width:292, height:430} });
    const errors = [];
    context.on("page", page => page.on("pageerror", e => errors.push(e.message)));
    await context.route("**/*", route => {
      const url = new URL(route.request().url());
      if (url.hostname === "popup.invalid" && /^\/(popup\.(html|js|css)|cache\.js|icon-32.png)$/.test(url.pathname))
        return route.fulfill({ path:path.join(ext, url.pathname.slice(1)) });
      if (url.hostname === "pxg3.invalid") return route.fulfill({contentType:"text/html",
        body:'<button onclick="window.open(\'/graphicsBuilder/desigo/\')">Edit</button><input id="draft">'});
      return route.abort();
    });
    const home = await context.newPage();
    await home.goto("https://pxg3.invalid/om/");
    const popup = await context.newPage();
    let target = home;
    await popup.exposeFunction("activeUrl", () => target.url());
    await popup.exposeFunction("executeOnActiveTab", source => target.evaluate("(" + source + ")()"));
    await popup.addInitScript(() => {
      window.chrome.storage = {local:{get:async () => ({enabled:false})}};
      window.chrome.tabs = {query:async () => [{id:1,url:await window.activeUrl()}]};
      window.chrome.scripting = {executeScript:async ({func}) => [{result:await window.executeOnActiveTab(func.toString())}]};
    });
    await popup.goto("https://popup.invalid/popup.html");
    assert.ok(await popup.locator("fieldset input").first().isDisabled());
    assert.deepEqual(errors,[]);
    const clear = async (tab,expected) => {
      target = tab;
      await popup.click("#clear-fin");
      await popup.waitForSelector("#cache-status[data-result=" + expected + "]");
      assert.ok(await popup.locator("#clear-fin").isEnabled());
      assert.equal(await popup.evaluate(() => document.documentElement.scrollWidth),292);
    };
    async function edit(expected) {
      const tab = home.waitForEvent("popup");
      await home.click("button");
      const builder = await tab;
      await builder.evaluate(() => {
        window.e = {};
        window.finstack = {projectName:"desigo",evalAll(queries, success) {
          window.request = queries[0];
          const response = {result:queries.map(name => ({ toObj:() => [{id:name}] }))};
          return success ? success(response) : Promise.resolve(response);
        }};
      });
      await builder.addScriptTag({ content:catalog + '\n(["finBuilderComponents()","finBuilderModels()"], () => { window.done = true; }, () => {})' });
      await builder.waitForFunction(() => window.done);
      await home.waitForFunction(() => document.__abtFinComponents_v1?.key);
      assert.equal(await builder.evaluate(() => window.request),expected);
      return builder;
    }
    await clear(home,"empty");
    await (await edit("finBuilderComponents()")).close();
    const current = await edit("finBuilderModels()");
    await current.fill("#draft","ABC");
    await clear(current,"cleared");
    await clear(current,"empty");
    assert.equal(await current.inputValue("#draft"),"ABC");
    await (await edit("finBuilderComponents()")).close();
    await clear(home,"cleared");
    assert.equal(await home.evaluate(() => "__abtFinComponents_v1" in document),false);
    assert.equal(await current.inputValue("#draft"),"ABC");
    if (process.env.FIN_POPUP_PREVIEW) await popup.locator("body").screenshot({path:process.env.FIN_POPUP_PREVIEW});
    assert.deepEqual(errors,[]);
    console.log("OK Chrome, popup, Edit, riuso, doppio clic, rilettura e bozza conservata.");
  } finally { await browser.close(); }
})().catch(err => {console.error(err); process.exitCode = 1;});
