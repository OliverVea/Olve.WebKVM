# CLAUDE.md

Olve.WebKVM: a spec-first .NET API service, from the `olve-api` template.

See [CONTRIBUTING.md](CONTRIBUTING.md) for the layout, build, configuration, contract, tests and deploy.
The design is in [docs/design/](docs/design/): [architecture.md](docs/design/architecture.md) (tech
decisions), [roadmap.md](docs/design/roadmap.md) (what's next), [cli.md](docs/design/cli.md) (the `wkvm` CLI).

## How to work here

- **Ask more, assume less.** Ask before deciding design, scope or cost for the owner, one decision at a
  time with a recommendation first. A short "sure" answers only the question it replies to; a correction
  changes that one thing. Mechanical work inside agreed scope just gets done.
- **Record only what the owner stated or agreed** in `docs/design/`. Proposals stay in chat until agreed.
  Record each decision right away and commit it. A new answer that contradicts a row replaces that row.
- **The contract holds only what's built**; a contract change is approved first (see Publishing). UI work
  starts with a mock the owner approves: load the `ovea-ui-mocks` skill.
- **Never make a check pass by changing what it checks against**: test expectations, recorded fixtures,
  the contract's existing responses. If one is wrong, say so and ask.
- **After three failed attempts at the same problem, stop** and report what was tried.
- **Secrets stay out of the transcript**: never print a credential file, a Kubernetes Secret (`-o yaml`,
  `describe`) or a secret value. List keys, compare values by sha256, pipe values straight into the
  consumer (`pl secret set … --from-file`).
- **Commits:** one commit per change. Fix-ups, review answers and the docs for a change are squashed into
  it before pushing; pushed history is never rewritten.
- **Docs describe the current state**: no history, no "no longer"; the history is the commit messages.
- **Comments are rare**: one short line for a non-obvious why or a gotcha, nothing that restates the code.
- **Steering stays current:** a change to how an agent works here updates this file, `docs/STANDARDS.md`
  or the skill it touches in the same commit.
- **Template parity is a report:** `tools/template-parity.ts` lists what the template has that this repo
  lacks. Adopting, declining or marking a feature n/a in `.template.json` is the owner's call.
- Follow [`docs/STANDARDS.md`](docs/STANDARDS.md) (MUST/SHOULD rules for API behaviour, code and tests).

## Publishing

- Agents land their own changes without review. When GitHub requires a PR on `main` (it does here), open
  one, wait for `tools/check.sh --full` to pass, then merge it yourself (squash); otherwise push to `main`.
- **A spec change needs the owner's approval of the spec alone** before the code behind it is built: show the `src/spec/` diff in the session, or open a PR that holds only that diff. Nothing else rides along with it.

## Commands

```bash
dotnet build                                            # Build (compiles src/spec/ first; needs bun)
dotnet test                                             # Unit + API tests (API tests in-process)
dotnet run --project src/backend/Olve.WebKVM      # Run on localhost:5000
cd src/frontend && bun run dev                          # The SPA on Vite, proxying /api to localhost:5000
cd src/spec && bun run build                            # The contract alone → artifacts/
tools/check.sh [--full|--fix|--changed]                 # What the pipeline checks; --fix formats first
tools/api-image.sh [--native]                           # API tests against the Docker image, or the AOT binary (the AOT check)
tools/screenshots.sh [--docker]                         # The SPA's screenshots, every layout and theme → artifacts/screenshots/
tools/firmware-test.sh                                  # The firmware's host tests (firmware/protocol)
tools/firmware-build.sh <out-dir>                       # The firmware image and its -next twin (needs ESP-IDF)
cd src/cli && bun run src/main.ts <command>             # wkvm from source; bun test for its unit tests
tools/cli-scenarios.sh <url>                            # wkvm's scenarios, installed from <url> (WKVM_TOKEN)
```

A `PreToolUse` hook runs `tools/check.sh --hook` before every `git push`: the checks for what changed
against the upstream branch, blocking the push on a failure.

## Deploy

`.pipelines/pipeline.ts` on Olve.Pipelines (pipeline "Olve.WebKVM"): every push to `main` builds the firmware and
the image that ships it,
runs `tools/check.sh --full`, the API tests against the AOT binary and the firmware's host tests, deploys beta, runs the API
tests there, then deploys prod and smoke-tests it read-only. A UI change: look at its screenshots before pushing
(CONTRIBUTING.md "Screenshots"). A pull request gets the same checks (`ci`), deploying nothing. The chart is ClusterIP-only; routes are registered in `Olve.Homelab`. Load the
`ovea-olve-pipelines` skill before changing `.pipelines/` or running any `pl` command. Start `pl wait` in the
background and keep working; when reporting a push, name the run that carries it and its state.

## Conventions

- .NET 11 Native AOT, C# with file-scoped namespaces, nullable, warnings as errors.
- Package versions only in `Directory.Packages.props`.
- Inclusive vocabulary in code, docs and names: allowlist/denylist, `main` as the default branch,
  primary/replica.
- Local config via `dotnet user-secrets`, not appsettings files.
- The API is the TypeSpec contract in `src/spec/`: the build compiles it into `artifacts/` (gitignored: the
  C# surface, the OpenAPI document, the Hey API client). Nothing generated is committed. An API change is a
  change to the contract and the `[OperationHandler]` class behind the operation.
- Olve.Results everywhere; expected failures are declared contract responses, never exceptions.
- API tests are raw HTTP behaviour tests that pass against any target (`ApiTarget`); no C# client.
- Telemetry needs no credentials: JSON logs on stdout reach OpenObserve through the node collector. OTLP
  export is plain OTLP (endpoint, protocol, headers from a Secret), off by default.

## References

- [Olve.* packages](https://olivervea.github.io/Olve.Utilities/): Olve.Results, Olve.Validation, Olve.TypeSpec
  (the generated API surface; skill `olve-typespec`), Olve.Utilities, Olve.Results.TUnit
- [Olve.Pipelines](https://github.com/OliverVea/Olve.Pipelines): the deploy model for `.pipelines/` (skill
  `ovea-olve-pipelines`, instance `pipelines-private.ovea.pro`)
- [Olve.Homelab](https://github.com/OliverVea/Olve.Homelab): the edge chart that owns every Ingress
- [TUnit](https://tunit.dev/docs/intro) (`await Assert.That(...)`, not xUnit/NUnit),
  [Rocks](https://github.com/JasonBock/Rocks) (source-generated mocks)
- [TypeSpec](https://typespec.io), [Hey API](https://heyapi.dev), [bun](https://bun.sh)
