import { readFile } from "node:fs/promises";
import { createServer } from "node:http";
import { pathToFileURL } from "node:url";
import { claudeSnapshot, fixtures, layouts, overviewSnapshot, previewClock, thumbnailPath } from "./fixtures.mjs";

const operations = new URL("../../src/HomeOps.Api/wwwroot/operations/", import.meta.url);
const desktop = "/operations/developer-overview";
const receiver = desktop + "/physical";
const overviewPath = "/api/operations/developer-overview";
const claudePath = "/api/operations/claude-capacity";
const compatibility = '<script src="/operations/physical-display/compat.js"></script>';
const heartbeat = '<script src="/operations/physical-display/heartbeat.js"></script>';
const policy = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
  "connect-src 'self'; frame-src 'self'; frame-ancestors 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'";
const types = { js: "text/javascript", css: "text/css", html: "text/html" };
const fixtureMenu = Object.fromEntries(Object.entries(fixtures).map(([id, fixture]) => [id, fixture.label]));

export async function createPreview(port = 0) {
  const now = previewClock();
  let selected = { layout: "c", scenario: "mid-print", changedAt: now() };
  let overviewOnline = true;

  const reports = [];
  let overviewReads = 0;
  let claudeReads = 0;

  function setFixture(layout, scenario) {
    if (layout !== "" && !Object.hasOwn(layouts, layout)) throw new Error("Unknown layout");
    if (!Object.hasOwn(fixtures, scenario)) throw new Error("Unknown scenario");
    selected = { layout, scenario, changedAt: now() };
  }

  const server = createServer((request, response) => void handle(request, response).catch(() => {
    if (!response.headersSent) response.writeHead(500).end();
    else response.destroy();
  }));

  async function handle(request, response) {
    const target = new URL(request.url, "http://localhost");
    const path = target.pathname;
    response.setHeader("Cache-Control", "no-store");
    response.setHeader("Content-Security-Policy", policy);
    response.setHeader("X-Content-Type-Options", "nosniff");
    response.setHeader("Cross-Origin-Resource-Policy", "same-origin");
    response.setHeader("Referrer-Policy", "no-referrer");
    const send = (type, body) => response.writeHead(200, {
      "Content-Type": type, "Content-Length": Buffer.byteLength(body),
    }).end(body);
    const json = body => send("application/json; charset=utf-8", JSON.stringify(body));

    if (request.method === "POST") {
      if (request.headers.origin !== `http://${request.headers.host}`) {
        response.writeHead(403).end();
        return;
      }
      if (!["/preview-state", "/render-heartbeat"].includes(path)) {
        response.writeHead(404).end();
        return;
      }
      const limit = path === "/render-heartbeat" ? 512 : 256;
      let body = "";
      for await (const chunk of request) {
        body += chunk.toString();
        if (Buffer.byteLength(body) > limit) { response.writeHead(400).end(); return; }
      }
      try {
        const payload = JSON.parse(body);
        if (path === "/render-heartbeat") {
          reports.push(payload);
          if (reports.length > 200) reports.shift();
        } else {
          setFixture(payload.layout, payload.scenario);
        }
        response.writeHead(204).end();
      } catch {
        response.writeHead(400).end();
      }
      return;
    }
    if (request.method !== "GET") { response.writeHead(405).end(); return; }

    if (path === "/preview-state") {
      json({ layouts, fixtures: fixtureMenu, layout: selected.layout, scenario: selected.scenario });
      return;
    }
    if (path === overviewPath) {
      overviewReads++;
      if (!overviewOnline) { response.writeHead(503).end(); return; }
      json(overviewSnapshot(now(), selected.layout, selected.scenario, selected.changedAt));
      return;
    }
    if (path === claudePath) {
      claudeReads++;
      json(claudeSnapshot(now()));
      return;
    }
    if (path === thumbnailPath) {
      send("image/png", await readFile(new URL("fixture-enclosure.png", import.meta.url)));
      return;
    }
    if (path === "/" || path === "/preview-controls.js") {
      const file = path === "/" ? "preview.html" : "preview-controls.js";
      send(types[file.split(".").at(-1)] + "; charset=utf-8", await readFile(new URL(file, import.meta.url)));
      return;
    }
    if (path === "/display") {
      const template = await readFile(new URL("physical-display/index.html", operations), "utf8");
      send("text/html; charset=utf-8", template.replace("__PROFILE_PATH__", receiver));
      return;
    }
    if (path === desktop || path === receiver) {
      const template = await readFile(new URL("developer-overview/index.html", operations), "utf8");
      send("text/html; charset=utf-8", path === receiver
        ? template.replace("<!-- physical display hooks -->", compatibility + "\n" + heartbeat)
        : template);
      return;
    }
    const asset = /^\/operations\/((developer-overview|overview|hybrid|physical-display)\/[a-z0-9.-]+\.(js|css))$/.exec(path);
    if (asset && !asset[1].includes("..")) {
      const content = await readFile(new URL(asset[1], operations)).catch(() => null);
      if (content) { send(types[asset[3]] + "; charset=utf-8", content); return; }
    }
    response.writeHead(404).end();
  }

  await new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(port, "127.0.0.1", resolve);
  });
  return {
    origin: "http://127.0.0.1:" + server.address().port,
    setFixture,
    setOverviewOnline(value) { overviewOnline = value; },

    get reads() { return { overview: overviewReads, claude: claudeReads }; },
    reports,
    close: () => new Promise(resolve => { server.close(resolve); server.closeAllConnections(); }),
  };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const port = Number(process.argv[2] ?? "0");
  if (!Number.isInteger(port) || port < 0 || port > 65_535) throw new Error("Invalid preview port");
  const preview = await createPreview(port);
  console.log("U1 fixture preview at " + preview.origin);
}
