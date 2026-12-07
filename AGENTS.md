# AGENTS.md

Faqt is an F# assertion library in `src/Faqt`. `CONTRIBUTING.md` says what new assertions need, including the required tests, and `DOCUMENTATION.md` documents usage and lists every assertion.

## Commands

- Restore tools: `dotnet tool restore`
- Format check: `dotnet fantomas --check .`
- Test: `dotnet test Faqt.slnx -c Release`. CI also runs the tests with `-p:DeterministicSourcePaths=true -p:EmbedAllSources=true`, since Faqt reads subject names from the calling source code, from disk or, with mapped paths, from sources embedded in the PDB; run that too when changing how it reads them.
- Release procedure: use the repo-local `release-faqt` skill.

## Design notes

- The consumer skill `.agents/skills/faqt/SKILL.md` is packed into the NuGet package as `skills/faqt/SKILL.md`. Update it when supported APIs, user-facing behavior or usage guidance change.
- For user-relevant changes, add a concise entry in the `### Unreleased` section in `RELEASE_NOTES.md`, creating that section if it does not exist. Describe the observable effect from the user's perspective rather than internal mechanisms.
- Keep `README.md`, `DOCUMENTATION.md` and `RELEASE_NOTES.md` user-facing: behavior, migration impact and usage guidance, without implementation details or internal-only rationale. Add new assertions to the assertion list in `DOCUMENTATION.md`.
