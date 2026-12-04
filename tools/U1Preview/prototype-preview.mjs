import { createPreview } from "./preview.mjs";

const preview = await createPreview(Number(process.argv[2] ?? 0), { prototype: true });
console.log("Offline U1 progress design fixtures: " + preview.origin);
