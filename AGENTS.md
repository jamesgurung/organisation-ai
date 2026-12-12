# AGENTS

- Make the smallest change that fully solves the task. Reuse existing code and patterns, avoid unrelated edits, and add dependencies only when necessary.
- Never access `secrets.json` or inspect live app-setting values.

## Code style

- Follow [.editorconfig](.editorconfig) and the project's nullable reference settings.
- In C#, prefer early returns and readable LINQ queries. Inline small single-use helpers when that makes the code clearer.
- In JavaScript and TypeScript, use semicolons, omit trailing commas, and prefer `const` unless reassignment requires `let`.

## Validation

- For behaviour changes and bug fixes, add or update regression tests where coverage is missing. Use the lightest fixture that exercises the change with synthetic data and providers.
- Follow the [test guide](tests/README.md). Run affected tests in Release during development, including for UI changes. Run the full Release suite in CI and when reviewing changes to behaviour, tests or the build pipeline.
- Report passed and failed test counts.
- Start every code review with the `dotnet format style` and `dotnet format analyzers` checks at `info` severity and fix any diagnostics.

## Project conventions

- Validate model-cost and spend changes in Release. Debug sets model costs to zero.
