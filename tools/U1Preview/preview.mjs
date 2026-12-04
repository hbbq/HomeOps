import { readFile } from "node:fs/promises";
import { createServer } from "node:http";
import { pathToFileURL } from "node:url";
import { claudeSnapshot, fixtures, layouts, overviewSnapshot, previewClock, thumbnailPath } from "./fixtures.mjs";
import { prototypeFixtures, prototypeProgressSource } from "./progress-prototype.mjs";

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

export async function createPreview(port = 0, { prototype = false } = {}) {
  const availableFixtures = prototype ? prototypeFixtures : fixtures;
  const menu = Object.fromEntries(Object.entries(availableFixtures).map(([id, fixture]) => [id, fixture.label]));
  const now = previewClock();
  let selected = { layout: "c", scenario: prototype ? "model" : "mid-print", changedAt: now() };
  const snapshotTime = () => prototype
    ? Date.parse("2026-12-04T11:43:13Z") + availableFixtures[selected.scenario].elapsed * 1000 : now();
  function retimeCapacity(source) {
    if (!prototype) return source;
    const copy = structuredClone(source);
    const offset = snapshotTime() - Date.parse(copy.data.history.at(-1).timestamp);
    for (const window of copy.data.windows) window.resetsAt = new Date(Date.parse(window.resetsAt) + offset).toISOString();
    for (const item of copy.data.history) {
      item.timestamp = new Date(Date.parse(item.timestamp) + offset).toISOString();
      item.resetsAt = new Date(Date.parse(item.resetsAt) + offset).toISOString();
    }
    return copy;
  }
  let overviewOnline = true;

  const reports = [];
  let overviewReads = 0;
  let claudeReads = 0;

  function setFixture(layout, scenario) {
    if (layout !== "" && !Object.hasOwn(layouts, layout)) throw new Error("Unknown layout");
    if (!Object.hasOwn(availableFixtures, scenario)) throw new Error("Unknown scenario");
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
      json({ layouts, fixtures: menu, layout: selected.layout, scenario: selected.scenario });
      return;
    }
    if (path === overviewPath) {
      overviewReads++;
      if (!overviewOnline) { response.writeHead(503).end(); return; }
      const fixture = availableFixtures[selected.scenario];
      const snapshotNow = snapshotTime();
      const snapshot = overviewSnapshot(snapshotNow, selected.layout, selected.scenario, prototype ? snapshotNow : selected.changedAt, fixture);
      snapshot.codexCapacity = retimeCapacity(snapshot.codexCapacity);
      json(snapshot);
      return;
    }
    if (path === claudePath) {
      claudeReads++;
      const snapshot = claudeSnapshot(snapshotTime());
      snapshot.source = retimeCapacity(snapshot.source);
      json(snapshot);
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
      let content = await readFile(new URL(asset[1], operations)).catch(() => null);
      if (content && prototype && asset[1] === "developer-overview/contextual.js") {
        content = content.toString().replace('const dual = layout === "c";', "const dual = false;")
          .replace("detail.replaceChildren(renderProgress(progress(content), content.state));",
          "detail.replaceChildren(...prototypeProgress(content, stale));") + "\n" + prototypeProgressSource;
      }
      if (content && prototype && asset[1] === "developer-overview/contextual.css") {
        content = content.toString() + await readFile(new URL("progress-prototype.css", import.meta.url), "utf8");
      }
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
