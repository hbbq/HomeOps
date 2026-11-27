import { home, workspace, development } from "./widgets-left.js";
import { capacity, codex, openai } from "./widgets-ai.js";
import { agent, resident, oddmint, bq } from "./widgets-right.js";

export { tokenCount, wakaDuration } from "./widgets-ui.js";
export { wakaProjectRows } from "./widgets-left.js";
export { quotaReference, openAiProjectLabel } from "./widgets-ai.js";
export { residentHeading, serviceStatus } from "./widgets-right.js";
export const widgets = { home, workspace, development, capacity, codex, openai, agent, resident, oddmint, bq };
