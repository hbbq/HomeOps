# Repository instructions for coding agents

Keep changes focused on the approved issue and follow the existing project structure and conventions.

## Verification before completion

Before considering an implementation complete:

- Run `dotnet build HomeOps.sln` from the repository root.
- Fix any compilation errors introduced by the change.
- Run relevant existing tests when the affected area has tests that are quick and non-interactive.
- Do not add broad or elaborate test infrastructure solely to satisfy this verification step unless the issue requires it.

Do not start long-running services or applications only for verification. Runtime, integration, browser, Docker, simulator, or hardware checks may be left to AgentController's configured verification or manual verification unless the issue explicitly requires them.

## Subagent usage

Make small, well-scoped changes directly. Delegate substantial implementation, focused investigation, independent review, or verification when useful.

- Select `explorer` for read-only investigation, `implementer` for scoped edits, `reviewer` for independent review, and `tester` for established verification. Use the configured default for general-purpose delegation.
- Pass `agent_type` when the spawn tool supports named roles. Use a fresh context when selecting a different role, model, or reasoning effort if the tool supports it. Give the subagent the relevant context, scope, and expected result.
- Run independent tasks in parallel when useful. Agree on shared interfaces before starting dependent work and assign disjoint write scopes. Avoid duplicate work and concurrent checks that use the same build output or shared resource.
- Follow the concurrency limit in `.codex/config.toml`. Reuse or close completed agents when supported. The lead agent reviews and integrates the results and verifies the combined changes.
