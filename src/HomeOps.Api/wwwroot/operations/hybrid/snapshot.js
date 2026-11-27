const intervalMs = 10_000;
const timeoutMs = 8_000;

export function createSnapshotFeed(onChange, request = fetch, url = "/api/operations") {
  let state = { snapshot: null, connected: null, offsetMs: 0 };
  let timer;
  let abort;
  let disposed = false;

  function context() {
    return { snapshot: state.snapshot, connected: state.connected, now: Date.now() + state.offsetMs };
  }

  async function poll() {
    if (disposed || abort) return;
    clearTimeout(timer);
    abort = new AbortController();
    const limit = setTimeout(() => abort.abort(), timeoutMs);
    try {
      const response = await request(url, { cache: "no-store", signal: abort.signal });
      if (!response.ok) throw new Error("Snapshot was unavailable");
      const snapshot = await response.json();
      const serverTime = Date.parse(snapshot?.serverTime);
      if (!Number.isFinite(serverTime) || !snapshot?.sources || typeof snapshot.sources !== "object" ||
          Array.isArray(snapshot.sources) || !Array.isArray(snapshot.activity)) {
        throw new Error("Invalid Operations snapshot");
      }
      state = { snapshot, connected: true, offsetMs: serverTime - Date.now() };
    } catch {
      state = { ...state, connected: false };
    } finally {
      clearTimeout(limit);
      abort = undefined;
    }
    if (disposed) return;
    onChange(context());
    timer = setTimeout(poll, intervalMs);
  }

  return {
    context,
    start: poll,
    stop() {
      disposed = true;
      clearTimeout(timer);
      abort?.abort();
    }
  };
}
