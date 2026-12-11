(function () {
  const root = document.documentElement;
  root.dataset.physicalDisplay = "";
  const documentId = Array.from(crypto.getRandomValues(new Uint8Array(16)),
    byte => byte.toString(16).padStart(2, "0")).join("");
  const launchFragment = window.parent.location.hash.slice(1);
  const launchId = /^[a-f0-9]{32}$/.test(launchFragment) ? launchFragment : undefined;
  let sequence = 0;
  let previousClock;
  let sampling = false;
  let stopped = false;
  let request;

  // Scoped to Developer Overview. This is measured in the receiver's actual DOM, even
  // when its remote debugger is unavailable. No forecast text or browser identification is sent.
  function developerTopbar(board) {
    const weather = board.querySelector("[data-developer-weather]");
    if (!weather) return undefined;
    const bar = weather.closest(".status-bar");
    if (!bar) return undefined;

    const code = Number(weather.dataset.weatherCode);
    const svg = weather.querySelector("svg");
    const path = svg?.querySelector("path");
    let weatherDrawable = false;
    if (path && svg.namespaceURI === "http://www.w3.org/2000/svg") {
      try {
        const bounds = svg.getBoundingClientRect();
        const ink = path.getBBox();
        const style = window.getComputedStyle(path);
        weatherDrawable = bounds.width > 0 && bounds.height > 0 && (ink.width > 0 || ink.height > 0) &&
          style.visibility === "visible" && style.stroke !== "none" && parseFloat(style.strokeWidth) > 0;
      } catch {
        // A non-renderable SVG must not prevent the regular heartbeat from arriving.
      }
    }

    const browser = /\bChrome\/(\d{1,3})\./.exec(navigator.userAgent);
    return {
      height: Math.round(bar.getBoundingClientRect().height),
      chromiumMajor: browser ? Number(browser[1]) : null,
      weatherCode: Number.isInteger(code) && code >= 1 && code <= 27 ? code : null,
      weatherDrawable,
    };
  }

  function report() {
    const board = document.getElementById("board");
    if (stopped || sampling || request || !board || board.hidden || board.dataset.displayFeedReady !== "true") return;
    if (!board.querySelector(".clock-value")?.textContent) return;

    sampling = true;
    // The second callback runs after the browser has had an opportunity to paint the first frame.
    requestAnimationFrame(() => requestAnimationFrame(() => {
      sampling = false;
      const clock = board.querySelector(".clock-value")?.textContent;
      if (stopped || board.hidden || !clock || clock === previousClock) return;
      const advanced = previousClock !== undefined;
      previousClock = clock;
      if (!advanced) return;

      request = new AbortController();
      const timeout = setTimeout(() => request.abort(), 3_000);
      const panels = Array.from(board.querySelectorAll(".panel:not([hidden])"));
      const contextualPanels = panels.filter(panel => panel.dataset.contextualExtra === "true").length;
      const scopedQuotaPanels = panels.filter(panel => panel.dataset.scopedQuota === "true").length;
      const frame = window.frameElement;
      const bounds = frame?.getBoundingClientRect();
      const fit = bounds && bounds.width > 0 ? {
        width: window.parent.innerWidth,
        height: window.parent.innerHeight,
        pixelRatio: window.devicePixelRatio,
        scale: Math.round(bounds.width / innerWidth * 10_000) / 10_000,
      } : undefined;
      const body = JSON.stringify({
        documentId,
        launchId,
        sequence: ++sequence,
        viewportWidth: innerWidth,
        viewportHeight: innerHeight,
        documentHeight: root.scrollHeight,
        panels: panels.length,
        contextualPanels: contextualPanels || undefined,
        scopedQuotaPanels: scopedQuotaPanels || undefined,
        failedWidgets: panels.filter(panel => panel.dataset.failed === "true" || panel.querySelector("[data-failed=true]")).length,
        fit,
        developerTopbar: developerTopbar(board),
      });
      void fetch("/render-heartbeat", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        mode: "same-origin",
        // Keep the Origin header for gateway validation without sending the board path.
        referrerPolicy: "origin",
        credentials: "omit",
        cache: "no-store",
        signal: request.signal,
        body,
      }).catch(() => {}).finally(() => {
        clearTimeout(timeout);
        request = undefined;
      });
    }));
  }

  // Start checking during boot, then sample four seconds apart.
  const interval = setInterval(report, 4_000);
  setTimeout(report, 1_000);
  window.addEventListener("pagehide", event => {
    if (!event.persisted) {
      stopped = true;
      clearInterval(interval);
      request?.abort();
    }
  });
}());
